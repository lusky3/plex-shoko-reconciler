using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// A loopback HTTP server that answers every request with a 302 to its own <see cref="TargetPath"/>, and that path
/// with an empty 200. <see cref="RequestHeads"/> shows whether a client followed the redirect and which headers it
/// sent along.
/// </summary>
internal sealed class RedirectingServer : IAsyncDisposable
{
    public const string TargetPath = "/redirect-target";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public RedirectingServer()
    {
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _loop = ServeAsync();
    }

    public string BaseUrl { get; }

    /// <summary>Request line and headers of every request received, in order.</summary>
    public ConcurrentQueue<string> RequestHeads { get; } = new();

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var stream = connection.GetStream();
                var head = await ReadHeadAsync(stream, _stop.Token);
                RequestHeads.Enqueue(head);
                var response = head.Contains($" {TargetPath} ", StringComparison.Ordinal)
                    ? "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"
                    : $"HTTP/1.1 302 Found\r\nLocation: {BaseUrl}{TargetPath}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped by DisposeAsync
        }
    }

    private static async Task<string> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var head = new StringBuilder();
        var buffer = new byte[1024];
        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
                break;
            head.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        return head.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _listener.Stop();
        _stop.Dispose();
    }
}

/// <summary>
/// A response body of <paramref name="length"/> zero bytes that is written in small pieces, so no test holds it in
/// memory itself. With <paramref name="declareLength"/> it announces its length like a <c>Content-Length</c> header;
/// without, it is only found to be too long while it is read.
/// </summary>
internal sealed class ZeroContent(long length, bool declareLength) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        var chunk = new byte[64 * 1024];
        for (var left = length; left > 0; left -= chunk.Length)
            await stream.WriteAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, left)));
    }

    protected override bool TryComputeLength(out long computed)
    {
        computed = declareLength ? length : 0;
        return declareLength;
    }
}

public sealed class PlexClientTests
{
    private const string BaseUrl = "http://plex:32400";
    private const string Token = "SECRETTOKEN";
    private const string ClientId = "test-client-id-1234";

    private static readonly PlexConnection DefaultConnection = new(BaseUrl, Token, ClientId);

    private static PlexClient MakeClient(
        FakeHttpMessageHandler handler,
        Func<PlexConnection>? connection = null,
        TimeSpan? readTimeout = null,
        TimeSpan? writeTimeout = null,
        int pageSize = PlexClient.DefaultPageSize,
        int maxPages = PlexClient.DefaultMaxPages)
    {
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return new PlexClient(http, connection ?? (() => DefaultConnection), readTimeout, writeTimeout, pageSize, maxPages);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage JsonResponse(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
        JsonResponse(JsonSerializer.Serialize(payload), status);

    private static HttpResponseMessage HistPage(object rows) =>
        JsonResponse(new { MediaContainer = new { Metadata = rows } });

    private static string? Header(CapturedRequest request, string name) =>
        request.Headers.TryGetValue(name, out var values) ? values.FirstOrDefault() : null;

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        IReadOnlyDictionary<string, string[]> Headers);

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public List<CapturedRequest> Requests { get; } = [];

        public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
            _responder = responder;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((req, _) => Task.FromResult(responder(req)))
        {
        }

        public FakeHttpMessageHandler(params HttpResponseMessage[] responses)
        {
            var queue = new Queue<HttpResponseMessage>(responses);
            _responder = (_, _) =>
            {
                if (queue.Count == 0)
                    throw new InvalidOperationException("No more queued fake responses.");
                return Task.FromResult(queue.Dequeue());
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(
                h => h.Key,
                h => h.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase);
            Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, headers));
            return _responder(request, cancellationToken);
        }
    }

    [Fact]
    public async Task GetSectionsParsesDirectoriesAndSendsHeaders()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""
            {
              "MediaContainer": {
                "size": 2,
                "Directory": [
                  { "key": "4", "title": "Anime", "type": "show" },
                  { "key": 5, "title": "Anime Movies", "type": "movie" }
                ]
              }
            }
            """));

        var sections = await MakeClient(handler).GetSectionsAsync(TestContext.Current.CancellationToken);

        Assert.Equal([new PlexSection(4, "Anime", "show"), new PlexSection(5, "Anime Movies", "movie")], sections);
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/library/sections", req.Uri.AbsolutePath);
        Assert.Equal(Token, Header(req, "X-Plex-Token"));
        Assert.Equal(ClientId, Header(req, "X-Plex-Client-Identifier"));
        Assert.Equal("application/json", Header(req, "Accept"));
        Assert.DoesNotContain(Token, req.Uri.ToString());
    }

    [Fact]
    public async Task GetSectionsReturnsEmptyWhenDirectoryMissing()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""{"MediaContainer": {"size": 0}}"""));

        var sections = await MakeClient(handler).GetSectionsAsync(TestContext.Current.CancellationToken);

        Assert.Empty(sections);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("""{"MediaContainer": "oops"}""")]
    [InlineData("""{"MediaContainer": {"Directory": {"key": "1", "title": "A", "type": "show"}}}""")]
    [InlineData("""{"MediaContainer": {"Directory": ["x"]}}""")]
    [InlineData("""{"MediaContainer": {"Directory": [{"title": "A", "type": "show"}]}}""")]
    [InlineData("""{"MediaContainer": {"Directory": [{"key": "abc", "title": "A", "type": "show"}]}}""")]
    [InlineData("""{"MediaContainer": {"Directory": [{"key": "1", "type": "show"}]}}""")]
    [InlineData("""{"MediaContainer": {"Directory": [{"key": "1", "title": "A"}]}}""")]
    [InlineData("""{"MediaContainer": {"Directory": [{"key": "1", "title": 42, "type": "show"}]}}""")]
    public async Task GetSectionsMalformedBodyRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Contains("unexpected body", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Fact]
    public async Task GetViewCountsAsksForTheNamedItemsInOneRequest()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""
            {
              "MediaContainer": {
                "size": 3,
                "Metadata": [
                  { "ratingKey": "100", "viewCount": 2 },
                  { "ratingKey": 101 },
                  { "ratingKey": "102", "viewCount": "" }
                ]
              }
            }
            """));

        var counts = await MakeClient(handler).GetViewCountsAsync(["100", "101", "102", "100", "999"], TestContext.Current.CancellationToken);

        Assert.Equal(3, counts.Count);
        Assert.Equal(2, counts["100"]);
        Assert.Equal(0, counts["101"]);
        Assert.Equal(0, counts["102"]);
        Assert.False(counts.ContainsKey("999")); // Plex did not return it
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/library/metadata/100,101,102,999", req.Uri.AbsolutePath);
        Assert.Equal(Token, Header(req, "X-Plex-Token"));
        Assert.DoesNotContain(Token, req.Uri.ToString());
    }

    [Fact]
    public async Task GetViewCountsSplitsManyKeysIntoRequestsOfAtMostFifty()
    {
        var handler = new FakeHttpMessageHandler(_ => JsonResponse("""{"MediaContainer": {"size": 0}}"""));
        var keys = Enumerable.Range(1, 120).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();

        var counts = await MakeClient(handler).GetViewCountsAsync(keys, TestContext.Current.CancellationToken);

        Assert.Empty(counts);
        Assert.Equal([50, 50, 20], handler.Requests.Select(r => r.Uri.AbsolutePath["/library/metadata/".Length..].Split(',').Length));
        Assert.Equal(PlexClient.MaxKeysPerViewCountRequest, 50);
    }

    [Fact]
    public async Task GetViewCountsWithNoKeysSendsNothing()
    {
        var handler = new FakeHttpMessageHandler();

        Assert.Empty(await MakeClient(handler).GetViewCountsAsync([], TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12a")]
    [InlineData("1/../2")]
    [InlineData("1,2")]
    [InlineData("123456789012345678901")]
    public async Task GetViewCountsRefusesAKeyThatIsNotDigitsBeforeAnyRequest(string key)
    {
        var handler = new FakeHttpMessageHandler();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            MakeClient(handler).GetViewCountsAsync(["100", key], TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"MediaContainer": {"Metadata": {"ratingKey": "1"}}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": ["x"]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"viewCount": 1}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "viewCount": "abc"}]}}""")]
    public async Task GetViewCountsMalformedBodyRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetViewCountsAsync(["1"], TestContext.Current.CancellationToken));

        Assert.Contains("unexpected body", ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Fact]
    public async Task GetViewCountsReportsNotFoundAsAPlexException()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("{}", HttpStatusCode.NotFound));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetViewCountsAsync(["1"], TestContext.Current.CancellationToken));

        Assert.Equal(404, ex.StatusCode);
    }

    [Fact]
    public async Task ListEpisodesParsesPartsAndUnwatched()
    {
        const string payload = """
            {
              "MediaContainer": {
                "size": 3,
                "totalSize": 3,
                "Metadata": [
                  {
                    "ratingKey": "100",
                    "viewCount": 2,
                    "lastViewedAt": 1682971200,
                    "Media": [
                      { "Part": [{ "file": "/plex/a/e1.mkv" }, { "id": 9 }] },
                      { "Part": [{ "file": "/plex/a/e1b.mkv" }] }
                    ]
                  },
                  { "ratingKey": "101", "Media": [{ "Part": [{ "file": "/plex/a/e2.mkv" }] }] },
                  { "ratingKey": "102" }
                ]
              }
            }
            """;
        var handler = new FakeHttpMessageHandler(JsonResponse(payload));

        var items = await MakeClient(handler).ListEpisodesAsync(4, TestContext.Current.CancellationToken);

        Assert.Equal(["100", "101", "102"], items.Select(i => i.RatingKey));
        Assert.Equal(["/plex/a/e1.mkv", "/plex/a/e1b.mkv"], items[0].Paths);
        Assert.Equal(2, items[0].ViewCount);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1682971200), items[0].LastViewedAt);
        Assert.Equal(TimeSpan.Zero, items[0].LastViewedAt!.Value.Offset);
        Assert.Equal(0, items[1].ViewCount);
        Assert.Null(items[1].LastViewedAt);
        Assert.Empty(items[2].Paths);
        Assert.Equal(4, items[0].Section);
        Assert.All(items, i => Assert.False(i.IsFilm));

        var req = Assert.Single(handler.Requests);
        var query = HttpUtility.ParseQueryString(req.Uri.Query);
        Assert.Equal("/library/sections/4/all", req.Uri.AbsolutePath);
        Assert.Equal("4", query["type"]);
        Assert.Equal(Token, Header(req, "X-Plex-Token"));
        Assert.Equal(ClientId, Header(req, "X-Plex-Client-Identifier"));
        Assert.Equal("application/json", Header(req, "Accept"));
        Assert.Equal("0", Header(req, "X-Plex-Container-Start"));
        Assert.Equal("500", Header(req, "X-Plex-Container-Size"));
        Assert.DoesNotContain(Token, req.Uri.ToString());
    }

    [Fact]
    public async Task ListFilmsAsyncAsksForFilmsAndReadsThem()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""
            {
              "MediaContainer": {
                "size": 1,
                "totalSize": 1,
                "Metadata": [
                  { "ratingKey": "100", "title": "Akira", "year": 1988, "viewCount": 2, "lastViewedAt": 1682971200,
                    "Media": [{ "Part": [{ "file": "/plex/m/akira.mkv" }] }] }
                ]
              }
            }
            """));

        var film = Assert.Single(await MakeClient(handler).ListFilmsAsync(7, TestContext.Current.CancellationToken));

        var req = Assert.Single(handler.Requests);
        var query = HttpUtility.ParseQueryString(req.Uri.Query);
        Assert.Equal("/library/sections/7/all", req.Uri.AbsolutePath);
        Assert.Equal("1", query["type"]);
        Assert.Equal("100", film.RatingKey);
        Assert.True(film.IsFilm);
        Assert.Equal("Akira (1988)", film.Title);
        Assert.Equal(["/plex/m/akira.mkv"], film.Paths);
        Assert.Equal(2, film.ViewCount);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1682971200), film.LastViewedAt);
        Assert.Equal(7, film.Section);
    }

    [Theory]
    [InlineData("Akira", 1988, "Akira (1988)")]
    [InlineData("Akira", null, "Akira")]
    [InlineData("Akira", 0, "Akira")]
    [InlineData("  ", 1988, null)]
    [InlineData(null, null, null)]
    [InlineData(" Akira ", 1988, "Akira (1988)")]
    public void FilmTitleLeavesOutWhatIsMissing(string? title, int? year, string? expected) =>
        Assert.Equal(expected, PlexItem.FilmTitle(title, year));

    [Fact]
    public async Task AFilmWithAnUnusableYearOrTitleIsStillRead()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""
            {
              "MediaContainer": {
                "Metadata": [
                  { "ratingKey": "1", "title": "Akira", "year": "x" },
                  { "ratingKey": "2", "title": 5, "year": 1988 }
                ]
              }
            }
            """));

        var films = await MakeClient(handler).ListFilmsAsync(7, TestContext.Current.CancellationToken);

        Assert.Equal(["1", "2"], films.Select(f => f.RatingKey));
        Assert.Equal(["Akira", null], films.Select(f => f.Title));
    }

    [Fact]
    public async Task ListEpisodesBuildsADisplayTitleFromTheEpisodeMetadata()
    {
        const string payload = """
            {
              "MediaContainer": {
                "Metadata": [
                  { "ratingKey": "1", "grandparentTitle": "Show", "parentIndex": 1, "index": 5, "title": "Pilot" },
                  { "ratingKey": "2" },
                  { "ratingKey": "3", "grandparentTitle": "Show", "parentIndex": "2", "index": "12" },
                  { "ratingKey": "4", "grandparentTitle": 5, "parentIndex": [1], "index": true, "title": { "a": 1 } },
                  { "ratingKey": "5", "title": "Only a title" },
                  { "ratingKey": "6", "grandparentTitle": "Show", "index": 5 },
                  { "ratingKey": "7", "grandparentTitle": "  ", "parentIndex": 3.5, "index": -1, "title": " Padded " },
                  { "ratingKey": "8", "grandparentTitle": null, "parentIndex": 0, "index": 123456789012, "title": "=HYPERLINK(1)" },
                  { "ratingKey": "9", "grandparentTitle": "Show", "parentIndex": 10, "index": 100, "title": "" }
                ]
              }
            }
            """;
        var handler = new FakeHttpMessageHandler(JsonResponse(payload));

        var items = await MakeClient(handler).ListEpisodesAsync(4, TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "Show S01E05 Pilot",
                null,
                "Show S02E12",
                null,
                "Only a title",
                "Show E05",
                "Padded",
                "S00 =HYPERLINK(1)",
                "Show S10E100",
            ],
            items.Select(i => i.Title));
    }

    [Fact]
    public async Task ListEpisodesPaginates()
    {
        static HttpResponseMessage Page(int start, int n) => JsonResponse(new
        {
            MediaContainer = new
            {
                size = n,
                totalSize = 501,
                Metadata = Enumerable.Range(start, n).Select(i => new { ratingKey = i.ToString() }).ToArray(),
            },
        });

        var handler = new FakeHttpMessageHandler(Page(0, 500), Page(500, 1));

        var items = await MakeClient(handler).ListEpisodesAsync(5, TestContext.Current.CancellationToken);

        Assert.Equal(501, items.Count);
        Assert.Equal(["0", "500"], handler.Requests.Select(r => Header(r, "X-Plex-Container-Start")));
    }

    [Fact]
    public async Task ListEpisodesStopsWhenStartReachesTotalSize()
    {
        var page = JsonResponse(new
        {
            MediaContainer = new
            {
                size = 2,
                totalSize = 2,
                Metadata = new[] { new { ratingKey = "1" }, new { ratingKey = "2" } },
            },
        });
        var handler = new FakeHttpMessageHandler(page);

        var items = await MakeClient(handler, pageSize: 2).ListEpisodesAsync(5, TestContext.Current.CancellationToken);

        Assert.Equal(2, items.Count);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ListEpisodesKeepsPagingWhenTheServerCapsPagesBelowTheRequestedSize()
    {
        const int serverCap = 2;
        const int total = 5;
        var handler = new FakeHttpMessageHandler(req =>
        {
            var start = int.Parse(req.Headers.GetValues("X-Plex-Container-Start").Single());
            var count = Math.Min(serverCap, total - start);
            return JsonResponse(new
            {
                MediaContainer = new
                {
                    size = count,
                    totalSize = total,
                    Metadata = Enumerable.Range(start, count).Select(i => new { ratingKey = i.ToString() }).ToArray(),
                },
            });
        });

        var items = await MakeClient(handler).ListEpisodesAsync(5, TestContext.Current.CancellationToken);

        Assert.Equal(["0", "1", "2", "3", "4"], items.Select(i => i.RatingKey));
        Assert.Equal(["0", "2", "4"], handler.Requests.Select(r => Header(r, "X-Plex-Container-Start")));
    }

    [Fact]
    public async Task ListEpisodesStopsOnShortPageWithoutTotal()
    {
        var page = JsonResponse(new
        {
            MediaContainer = new { Metadata = new[] { new { ratingKey = "1" }, new { ratingKey = "2" } } },
        });
        var handler = new FakeHttpMessageHandler(page);

        var items = await MakeClient(handler).ListEpisodesAsync(5, TestContext.Current.CancellationToken);

        Assert.Equal(2, items.Count);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ListEpisodesStopsOnEmptyPageEvenWhenTotalSizeSaysMoreRemain()
    {
        var first = JsonResponse(new
        {
            MediaContainer = new { totalSize = 5, Metadata = new[] { new { ratingKey = "1" }, new { ratingKey = "2" } } },
        });
        var handler = new FakeHttpMessageHandler(first, JsonResponse("""{"MediaContainer": {"totalSize": 5}}"""));

        var items = await MakeClient(handler).ListEpisodesAsync(5, TestContext.Current.CancellationToken);

        Assert.Equal(2, items.Count);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ListEpisodesStopsOnEmptyPageWithoutTotal()
    {
        var full = JsonResponse(new
        {
            MediaContainer = new
            {
                Metadata = Enumerable.Range(0, 500).Select(i => new { ratingKey = i.ToString() }).ToArray(),
            },
        });
        var handler = new FakeHttpMessageHandler(full, JsonResponse("""{"MediaContainer": {}}"""));

        var items = await MakeClient(handler).ListEpisodesAsync(5, TestContext.Current.CancellationToken);

        Assert.Equal(500, items.Count);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ListEpisodesRaisesWhenServerIgnoresOffset()
    {
        var payload = JsonSerializer.Serialize(new
        {
            MediaContainer = new
            {
                Metadata = Enumerable.Range(0, 500).Select(i => new { ratingKey = i.ToString() }).ToArray(),
            },
        });
        var handler = new FakeHttpMessageHandler(_ => JsonResponse(payload));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).ListEpisodesAsync(5, TestContext.Current.CancellationToken));

        Assert.Contains("pagination", ex.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ListEpisodesHardPageCap()
    {
        var pageIndex = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var offset = pageIndex++ * 500;
            return JsonResponse(new
            {
                MediaContainer = new
                {
                    Metadata = Enumerable.Range(offset, 500).Select(i => new { ratingKey = i.ToString() }).ToArray(),
                },
            });
        });

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler, maxPages: 3).ListEpisodesAsync(5, TestContext.Current.CancellationToken));

        Assert.Contains("pagination", ex.Message);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task AccountHistoryAsksForThatAccountAndSection()
    {
        var handler = new FakeHttpMessageHandler(HistPage(new object[]
        {
            new { ratingKey = "100", viewedAt = 2000, accountID = 20 },
            new { ratingKey = "101", viewedAt = 1500, accountID = 20 },
            new { ratingKey = "100", viewedAt = 1000, accountID = 20 },
        }));

        var hist = await MakeClient(handler).GetAccountHistoryAsync(4, 20, TestContext.Current.CancellationToken);

        Assert.Equal(["100", "101"], hist.Keys.Order());
        Assert.Equal([DateTimeOffset.FromUnixTimeSeconds(1000), DateTimeOffset.FromUnixTimeSeconds(2000)], hist["100"]);
        Assert.Equal([DateTimeOffset.FromUnixTimeSeconds(1500)], hist["101"]);
        var req = Assert.Single(handler.Requests);
        Assert.Equal("/status/sessions/history/all", req.Uri.AbsolutePath);
        var query = HttpUtility.ParseQueryString(req.Uri.Query);
        Assert.Equal("4", query["librarySectionID"]);
        Assert.Equal("20", query["accountID"]);
    }

    [Fact]
    public async Task AHistoryRowOfAnotherAccountFailsTheRead()
    {
        var other = new FakeHttpMessageHandler(HistPage(new object[] { new { ratingKey = "100", viewedAt = 1000, accountID = 1 } }));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(other).GetAccountHistoryAsync(4, 20, TestContext.Current.CancellationToken));

        Assert.Contains("/status/sessions/history/all", ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Theory]
    [InlineData("""{"ratingKey":"100","viewedAt":1000}""")]
    [InlineData("""{"viewedAt":1000}""")]
    [InlineData("""{"ratingKey":"100","viewedAt":1000,"accountID":null}""")]
    [InlineData("""{"ratingKey":"100","viewedAt":1000,"accountID":"abc"}""")]
    [InlineData("""{"ratingKey":"100","viewedAt":1000,"accountID":""}""")]
    [InlineData("""{"ratingKey":"100","viewedAt":1000,"accountID":20.5}""")]
    [InlineData("""{"ratingKey":"100","viewedAt":1000,"accountID":{"name":"partner"}}""")]
    [InlineData("""{"ratingKey":"100","viewedAt":1000,"accountID":"partner\uD800"}""")]
    public async Task AHistoryRowWithoutAReadableAccountFailsTheRead(string row)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(
            "{\"MediaContainer\":{\"Metadata\":[{\"ratingKey\":\"99\",\"viewedAt\":900,\"accountID\":20}," + row + "]}}"));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetAccountHistoryAsync(4, 20, TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /status/sessions/history/all returned a play without a readable account id", ex.Message);
        Assert.DoesNotContain("partner", ex.ToString());
    }

    [Theory]
    [InlineData("20", true)]
    [InlineData("1", false)]
    public async Task AnAccountIdGivenAsTextIsCompared(string id, bool accepted)
    {
        var handler = new FakeHttpMessageHandler(HistPage(new object[] { new { ratingKey = "100", viewedAt = 1000, accountID = id } }));
        var read = MakeClient(handler).GetAccountHistoryAsync(4, 20, TestContext.Current.CancellationToken);

        if (accepted)
        {
            Assert.Single((await read)["100"]);
            return;
        }
        var ex = await Assert.ThrowsAsync<PlexException>(() => read);
        Assert.Equal("Plex GET /status/sessions/history/all returned a play of another account", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"accountID\":null")]
    [InlineData(",\"accountID\":\"abc\"")]
    public async Task OwnerHistoryAcceptsARowWithoutAReadableAccount(string account)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(
            "{\"MediaContainer\":{\"Metadata\":[{\"ratingKey\":\"100\",\"viewedAt\":1000" + account + "}]}}"));

        Assert.Single((await MakeClient(handler).GetHistoryAsync(4, TestContext.Current.CancellationToken))["100"]);
    }

    [Fact]
    public async Task OwnerHistoryDoesNotCheckTheRowsAccount()
    {
        var handler = new FakeHttpMessageHandler(HistPage(new object[] { new { ratingKey = "100", viewedAt = 1000, accountID = 20 } }));

        var hist = await MakeClient(handler).GetHistoryAsync(4, TestContext.Current.CancellationToken);

        Assert.Single(hist["100"]);
        Assert.Equal("?librarySectionID=4&accountID=1", Assert.Single(handler.Requests).Uri.Query);
    }

    [Fact]
    public async Task AccountsAreListedWithTheirIdsAndNames()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(
            """{"MediaContainer":{"Account":[{"id":1,"name":"owner"},{"id":20,"name":"partner"},{"id":31,"name":""}]}}"""));

        var accounts = await MakeClient(handler).GetAccountsAsync(TestContext.Current.CancellationToken);

        Assert.Equal([new PlexAccount(1, "owner"), new PlexAccount(20, "partner"), new PlexAccount(31, "")], accounts);
        Assert.Equal("/accounts", Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    [Theory]
    [InlineData("""{"MediaContainer":{"Account":[{"id":20}]}}""", 1)]
    [InlineData("""{"MediaContainer":{}}""", 0)]
    public async Task AccountsAcceptAMissingNameAndAMissingList(string body, int count)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var accounts = await MakeClient(handler).GetAccountsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(count, accounts.Count);
        Assert.All(accounts, a => Assert.Equal("", a.Name));
    }

    [Theory]
    [InlineData("""{"MediaContainer":{"Account":[{"id":20,"name":"partner\uD800"}]}}""")]
    [InlineData("""{"MediaContainer":{"Account":[{"id":20,"name":"partner","\uD800 a long name":1}]}}""")]
    [InlineData("""{"MediaContainer":{"Account":[{"\uD800 a long name":1,"name":"partner"}]}}""")]
    public async Task AnAccountWithTextThatIsNotValidRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetAccountsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /accounts returned an unexpected body (InvalidOperationException)", ex.Message);
        Assert.DoesNotContain("partner", ex.ToString());
    }

    [Fact]
    public async Task TheRefusalOfAnotherAccountsPlayKeepsItsOwnMessage()
    {
        var handler = new FakeHttpMessageHandler(HistPage(new object[] { new { ratingKey = "100", viewedAt = 1000, accountID = 1 } }));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetAccountHistoryAsync(4, 20, TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /status/sessions/history/all returned a play of another account", ex.Message);
    }

    [Theory]
    [InlineData("""{"MediaContainer":{"Account":[{"name":"partner"}]}}""")]
    [InlineData("""{"MediaContainer":{"Account":[{"id":"abc","name":"partner"}]}}""")]
    public async Task AnAccountWithoutANumericIdRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetAccountsAsync(TestContext.Current.CancellationToken));

        Assert.Contains("unexpected body", ex.Message);
        Assert.DoesNotContain("partner", ex.ToString());
    }

    [Theory]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"100","viewedAt":1000,"accountID":20}]}}""", true)]
    [InlineData("""{"MediaContainer":{"size":0}}""", false)]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"100","viewedAt":1000,"accountID":"20"}]}}""", true)]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"100","viewedAt":1000,"accountID":1}]}}""", false)]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"100","viewedAt":1000,"accountID":"abc"}]}}""", false)]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"100","viewedAt":1000,"accountID":null}]}}""", false)]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"100","viewedAt":1000}]}}""", false)]
    [InlineData("""{"MediaContainer":{"Metadata":["100"]}}""", false)]
    public async Task HasPlaysAsksForOneRow(string body, bool expected)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        Assert.Equal(expected, await MakeClient(handler).HasPlaysAsync(20, TestContext.Current.CancellationToken));

        var req = Assert.Single(handler.Requests);
        Assert.Equal("/status/sessions/history/all", req.Uri.AbsolutePath);
        Assert.Equal("?accountID=20", req.Uri.Query);
        Assert.Equal("1", Header(req, "X-Plex-Container-Size"));
    }

    [Fact]
    public async Task HistoryGroupsByRatingKeyAndSortsUtc()
    {
        const string payload = """
            {
              "MediaContainer": {
                "size": 4,
                "Metadata": [
                  { "ratingKey": "100", "viewedAt": 1682971300, "accountID": 1 },
                  { "ratingKey": "100", "viewedAt": 1682971200, "accountID": 1 },
                  { "ratingKey": "101", "viewedAt": 1682980000, "accountID": 1 },
                  { "viewedAt": 1682980001, "accountID": 1 }
                ]
              }
            }
            """;
        var handler = new FakeHttpMessageHandler(JsonResponse(payload));

        var hist = await MakeClient(handler).GetHistoryAsync(4, TestContext.Current.CancellationToken);

        Assert.Equal(2, hist.Count);
        Assert.Equal(
            [DateTimeOffset.FromUnixTimeSeconds(1682971200), DateTimeOffset.FromUnixTimeSeconds(1682971300)],
            hist["100"]);
        Assert.Equal([DateTimeOffset.FromUnixTimeSeconds(1682980000)], hist["101"]);
        Assert.All(hist.Values.SelectMany(v => v), ts => Assert.Equal(TimeSpan.Zero, ts.Offset));

        var req = Assert.Single(handler.Requests);
        var query = HttpUtility.ParseQueryString(req.Uri.Query);
        Assert.Equal("/status/sessions/history/all", req.Uri.AbsolutePath);
        Assert.Equal("4", query["librarySectionID"]);
        Assert.Equal("1", query["accountID"]);
        Assert.Equal(Token, Header(req, "X-Plex-Token"));
        Assert.Equal(ClientId, Header(req, "X-Plex-Client-Identifier"));
    }

    [Fact]
    public async Task HistoryPagesSharingFirstRatingKeyDoNotStall()
    {
        var p1 = new[]
        {
            new { historyKey = "/h/1", ratingKey = "7", viewedAt = 100 },
            new { historyKey = "/h/2", ratingKey = "8", viewedAt = 101 },
        };
        var p2 = new[]
        {
            new { historyKey = "/h/3", ratingKey = "7", viewedAt = 200 },
            new { historyKey = "/h/4", ratingKey = "9", viewedAt = 201 },
        };
        var handler = new FakeHttpMessageHandler(HistPage(p1), HistPage(p2), HistPage(Array.Empty<object>()));

        var hist = await MakeClient(handler, pageSize: 2).GetHistoryAsync(4, TestContext.Current.CancellationToken);

        Assert.Equal(
            [DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(200)],
            hist["7"]);
    }

    [Fact]
    public async Task HistoryPagesWithoutHistoryKeyCompareRatingKeyAndViewedAt()
    {
        var handler = new FakeHttpMessageHandler(
            HistPage(new[] { new { ratingKey = "7", viewedAt = 100 } }),
            HistPage(new[] { new { ratingKey = "7", viewedAt = 200 } }),
            HistPage(Array.Empty<object>()));

        var hist = await MakeClient(handler, pageSize: 1).GetHistoryAsync(4, TestContext.Current.CancellationToken);

        Assert.Equal(
            [DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(200)],
            hist["7"]);
    }

    [Fact]
    public async Task IdenticalConsecutiveHistoryPagesRaise()
    {
        var pagePayload = JsonSerializer.Serialize(new
        {
            MediaContainer = new
            {
                Metadata = new[]
                {
                    new { historyKey = "/h/1", ratingKey = "7", viewedAt = 100 },
                    new { historyKey = "/h/2", ratingKey = "8", viewedAt = 1 },
                },
            },
        });
        var handler = new FakeHttpMessageHandler(_ => JsonResponse(pagePayload));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler, pageSize: 2).GetHistoryAsync(4, TestContext.Current.CancellationToken));

        Assert.Contains("pagination", ex.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task HistoryEntriesWithoutRatingKeyDoNotTriggerStall()
    {
        var handler = new FakeHttpMessageHandler(
            HistPage(new[] { new { historyKey = "/h/1", viewedAt = 100 } }),
            HistPage(new[] { new { historyKey = "/h/2", viewedAt = 200 } }),
            HistPage(new[] { new { historyKey = "/h/3", ratingKey = "5", viewedAt = 300 } }),
            HistPage(Array.Empty<object>()));

        var hist = await MakeClient(handler, pageSize: 1).GetHistoryAsync(4, TestContext.Current.CancellationToken);

        Assert.Single(hist);
        Assert.Equal([DateTimeOffset.FromUnixTimeSeconds(300)], hist["5"]);
    }

    [Fact]
    public async Task ListEpisodesHandlesZeroLastViewedAtAndFractionalEpoch()
    {
        const string payload = """
            {
              "MediaContainer": {
                "Metadata": [
                  { "ratingKey": "1", "lastViewedAt": 0 },
                  { "ratingKey": "2", "lastViewedAt": 1682971200.5 }
                ]
              }
            }
            """;
        var handler = new FakeHttpMessageHandler(JsonResponse(payload));

        var items = await MakeClient(handler).ListEpisodesAsync(4, TestContext.Current.CancellationToken);

        Assert.Null(items[0].LastViewedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1682971200).AddMilliseconds(500), items[1].LastViewedAt);
        Assert.Equal(TimeSpan.Zero, items[1].LastViewedAt!.Value.Offset);
    }

    [Fact]
    public async Task EmptyClientIdentifierFallsBackToDefaultHeader()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""{"MediaContainer": {"Directory": []}}"""));

        await MakeClient(handler, () => new PlexConnection(BaseUrl, Token, "")).GetSectionsAsync(TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.False(string.IsNullOrWhiteSpace(Header(req, "X-Plex-Client-Identifier")));
    }

    [Fact]
    public async Task GetSectionsNon2xxRaisesPlexException()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.Forbidden));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /library/sections returned HTTP 403", ex.Message);
        Assert.Equal((PlexFailureKind.Other, 403), (ex.Kind, ex.StatusCode));
        Assert.DoesNotContain(Token, ex.Message);
    }

    [Theory]
    [InlineData("""{"MediaContainer": {"Metadata": {"ratingKey": "1"}}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"viewCount": 1}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": ["x"]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "Media": "bad"}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "Media": [{"Part": "bad"}]}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "lastViewedAt": "yesterday"}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "lastViewedAt": true}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "viewCount": "two"}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "lastViewedAt": 999999999999999999999}]}}""")]
    [InlineData("""{"MediaContainer": "oops"}""")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("{invalid json")]
    public async Task ListEpisodesMalformedBodyRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).ListEpisodesAsync(4, TestContext.Current.CancellationToken));

        Assert.Contains("unexpected body", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Theory]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "viewedAt": "soon"}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "viewedAt": true}]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": ["x"]}}""")]
    [InlineData("""{"MediaContainer": {"Metadata": {"ratingKey": "1"}}}""")]
    [InlineData("not-json")]
    public async Task HistoryMalformedBodyRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetHistoryAsync(4, TestContext.Current.CancellationToken));

        Assert.Contains("unexpected body", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Theory]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"private\uD800"}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"1","\uD800 a long name":"private"}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"\uD800 a long name":"private"}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"1"}],"totalSize":"private\uD800"}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"1"}],"\uD800 a long name":"private"}}""")]
    public async Task AnEpisodeListWithTextThatIsNotValidRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).ListEpisodesAsync(4, TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /library/sections/4/all returned an unexpected body (InvalidOperationException)", ex.Message);
        Assert.DoesNotContain("private", ex.ToString());
    }

    [Theory]
    [InlineData("""{"MediaContainer":{"Metadata":[{"historyKey":"private\uD800","ratingKey":"1","viewedAt":1000}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"private\uD800","viewedAt":1000}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"1","viewedAt":"private\uD800"}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"historyKey":"/h/1","ratingKey":"1","viewedAt":1000,"\uD800 a long name":"private"}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"1","viewedAt":1000}],"totalSize":"private\uD800"}}""")]
    public async Task AHistoryWithTextThatIsNotValidRaisesPlexException(string body)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse(body));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetHistoryAsync(4, TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /status/sessions/history/all returned an unexpected body (InvalidOperationException)", ex.Message);
        Assert.DoesNotContain("private", ex.ToString());
    }

    [Fact]
    public async Task MarkPlayedSendsScrobbleQueryAndHeaders()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));

        await MakeClient(handler).MarkPlayedAsync("100", TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        var query = HttpUtility.ParseQueryString(req.Uri.Query);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/:/scrobble", req.Uri.AbsolutePath);
        Assert.Equal("100", query["key"]);
        Assert.Equal("com.plexapp.plugins.library", query["identifier"]);
        Assert.Equal(Token, Header(req, "X-Plex-Token"));
        Assert.Equal(ClientId, Header(req, "X-Plex-Client-Identifier"));
        Assert.Equal("application/json", Header(req, "Accept"));
        Assert.DoesNotContain(Token, req.Uri.ToString());
    }

    [Fact]
    public async Task MarkPlayedNon2xxRaisesPlexException()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).MarkPlayedAsync("1", TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /:/scrobble returned HTTP 401", ex.Message);
        Assert.Equal((PlexFailureKind.TokenRejected, 401), (ex.Kind, ex.StatusCode));
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Fact]
    public async Task MarkPlayedRejectsBlankRatingKey()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            MakeClient(handler).MarkPlayedAsync(" ", TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TokenNeverInExceptionMessageOnHttpError()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).ListEpisodesAsync(4, TestContext.Current.CancellationToken));

        Assert.Contains("500", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Fact]
    public async Task TransportErrorHidesDetails()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("boom " + Token)));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).MarkPlayedAsync("1", TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /:/scrobble failed: HttpRequestException", ex.Message);
        Assert.Equal((PlexFailureKind.NoAnswer, (int?)null), (ex.Kind, ex.StatusCode));
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    [Fact]
    public async Task ConnectionReadDynamicallyAtCallTime()
    {
        var current = new PlexConnection("http://plex-a:32400/", "TOKEN_A", "client-a");
        var handler = new FakeHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK),
            new HttpResponseMessage(HttpStatusCode.OK));

        var client = MakeClient(handler, () => current);
        await client.MarkPlayedAsync("10", TestContext.Current.CancellationToken);

        current = new PlexConnection("http://plex-b:32400///", "TOKEN_B", "client-b");
        await client.MarkPlayedAsync("20", TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("plex-a", handler.Requests[0].Uri.Host);
        Assert.Equal("/:/scrobble", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("TOKEN_A", Header(handler.Requests[0], "X-Plex-Token"));
        Assert.Equal("client-a", Header(handler.Requests[0], "X-Plex-Client-Identifier"));

        Assert.Equal("plex-b", handler.Requests[1].Uri.Host);
        Assert.Equal("/:/scrobble", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal("TOKEN_B", Header(handler.Requests[1], "X-Plex-Token"));
        Assert.Equal("client-b", Header(handler.Requests[1], "X-Plex-Client-Identifier"));
    }

    [Theory]
    [InlineData("", "TOKEN")]
    [InlineData("not-a-url", "TOKEN")]
    [InlineData("http://plex:32400", "")]
    public async Task MissingOrInvalidConnectionRaisesPlexException(string url, string token)
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = MakeClient(handler, () => new PlexConnection(url, token, ClientId));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            client.GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
        if (!string.IsNullOrEmpty(token))
        {
            Assert.DoesNotContain(token, ex.Message);
            Assert.DoesNotContain(token, ex.ToString());
        }
    }

    // Header values are added without validation, so anything but printable ASCII is refused here.
    [Theory]
    [InlineData("tok en")]
    [InlineData("to ken")]
    [InlineData("tok\ten")]
    [InlineData("tokén")]
    [InlineData("token\u007f")]
    [InlineData("tok\u0000en")]
    [InlineData("tok\ren")]
    public async Task ATokenWithACharacterOutsidePrintableAsciiIsRefusedBeforeAnyRequest(string token)
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = MakeClient(handler, () => new PlexConnection(BaseUrl, token, ClientId));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            client.GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /library/sections failed: missing or invalid Plex token", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("client id")]
    [InlineData("cliënt")]
    [InlineData("client\u007f")]
    [InlineData("client\u0001id")]
    public async Task AClientIdentifierWithACharacterOutsidePrintableAsciiIsRefusedBeforeAnyRequest(string clientId)
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = MakeClient(handler, () => new PlexConnection(BaseUrl, Token, clientId));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            client.GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /library/sections failed: invalid Plex client identifier", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EveryPrintableAsciiCharacterIsAllowedInTheTokenAndTheClientIdentifier()
    {
        var printable = string.Concat(Enumerable.Range(0x21, 0x7E - 0x21 + 1).Select(c => (char)c));
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = MakeClient(handler, () => new PlexConnection(BaseUrl, printable, printable));

        await client.MarkPlayedAsync("5", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(printable, Header(request, "X-Plex-Token"));
        Assert.Equal(printable, Header(request, "X-Plex-Client-Identifier"));
    }

    // The request path and query are appended to the base URL, so a query or fragment there would swallow them, and
    // user info would send credentials nobody asked to store.
    [Theory]
    [InlineData("http://plex:32400?x=1")]
    [InlineData("http://plex:32400/?X-Plex-Token=other")]
    [InlineData("http://plex:32400?")]
    [InlineData("http://plex:32400#part")]
    [InlineData("http://plex:32400/#")]
    [InlineData("http://user:password@plex:32400")]
    [InlineData("http://user@plex:32400")]
    [InlineData("http://@plex:32400")]
    public async Task ABaseUrlWithAQueryAFragmentOrUserInfoIsRefusedBeforeAnyRequest(string url)
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = MakeClient(handler, () => new PlexConnection(url, Token, ClientId));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            client.GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /library/sections failed: invalid Plex URL", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ABaseUrlWithAPathIsStillUsed()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var client = MakeClient(handler, () => new PlexConnection("https://example.test/plex@home/", Token, ClientId));

        await client.MarkPlayedAsync("5", TestContext.Current.CancellationToken);

        Assert.Equal("https://example.test/plex@home/:/scrobble", Assert.Single(handler.Requests).Uri.GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public void PlexConnectionToStringRedactsToken()
    {
        var text = DefaultConnection.ToString();
        Assert.DoesNotContain(Token, text);
        Assert.Contains(BaseUrl, text);
    }

    [Fact]
    public async Task ReadTimeoutSurfacesAsPlexException()
    {
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return JsonResponse("""{"MediaContainer": {}}""");
        });

        var client = MakeClient(handler, readTimeout: TimeSpan.FromMilliseconds(50), writeTimeout: TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            client.ListEpisodesAsync(4, TestContext.Current.CancellationToken));

        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Token, ex.Message);
    }

    [Fact]
    public async Task WriteTimeoutIsEnforcedSeparatelyFromReadTimeout()
    {
        var writeTimeout = TimeSpan.FromMilliseconds(50);
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/library/sections")
            {
                // Longer than the write timeout: the read below only succeeds if that timeout is not applied to it.
                await Task.Delay(writeTimeout * 4, ct);
                return JsonResponse("""{"MediaContainer": {"Directory": []}}""");
            }

            // The write never answers, so only its timeout can end it.
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var client = MakeClient(handler, readTimeout: TimeSpan.FromMinutes(5), writeTimeout: writeTimeout);

        var sections = await client.GetSectionsAsync(TestContext.Current.CancellationToken);
        Assert.Empty(sections);

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            client.MarkPlayedAsync("100", TestContext.Current.CancellationToken));
        Assert.Equal("Plex GET /:/scrobble timed out", ex.Message);
        Assert.Equal(PlexFailureKind.NoAnswer, ex.Kind);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task MalformedBodyKeepsTheParserExceptionAsInner()
    {
        var handler = new FakeHttpMessageHandler(
            JsonResponse("""{"MediaContainer": {"Metadata": [{"ratingKey": "1", "viewCount": "two"}]}}"""),
            JsonResponse("{invalid json"));
        var client = MakeClient(handler);

        var shape = await Assert.ThrowsAsync<PlexException>(() =>
            client.ListEpisodesAsync(4, TestContext.Current.CancellationToken));
        var syntax = await Assert.ThrowsAsync<PlexException>(() =>
            client.ListEpisodesAsync(4, TestContext.Current.CancellationToken));

        Assert.IsType<FormatException>(shape.InnerException);
        Assert.IsAssignableFrom<JsonException>(syntax.InnerException);
    }

    [Fact]
    public async Task CallerCancellationSurfacesAsOperationCanceledException()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var cts = new CancellationTokenSource();
        var client = MakeClient(handler, readTimeout: TimeSpan.FromSeconds(5), writeTimeout: TimeSpan.FromSeconds(5));

        var readTask = client.GetSectionsAsync(cts.Token);
        await started.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask);
    }

    [Fact]
    public async Task CallerCancellationOnWriteSurfacesAsOperationCanceledException()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var cts = new CancellationTokenSource();
        var client = MakeClient(handler, readTimeout: TimeSpan.FromSeconds(5), writeTimeout: TimeSpan.FromSeconds(5));

        var writeTask = client.MarkPlayedAsync("100", cts.Token);
        await started.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writeTask);
    }

    [Fact]
    public async Task PreCancelledTokenSurfacesAsOperationCanceledException()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MakeClient(handler).MarkPlayedAsync("100", cts.Token));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently, 301)]
    [InlineData(HttpStatusCode.Found, 302)]
    [InlineData(HttpStatusCode.TemporaryRedirect, 307)]
    public async Task RedirectResponsesRaisePlexExceptionWithTheStatus(HttpStatusCode status, int code)
    {
        var redirect = new HttpResponseMessage(status);
        redirect.Headers.Location = new Uri("http://elsewhere.example/library/sections");
        var handler = new FakeHttpMessageHandler(redirect);

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            MakeClient(handler).GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            $"Plex GET /library/sections returned HTTP {code}: the Plex URL redirects to another address, and the Plex token is "
            + "not sent along a redirect. Set the Plex URL to the server's final address.",
            ex.Message);
        Assert.DoesNotContain("elsewhere.example", ex.ToString());
        Assert.Equal((PlexFailureKind.Redirect, code), (ex.Kind, ex.StatusCode));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RegisteredClientDoesNotFollowRedirectsSoTheTokenStaysWithTheConfiguredServer()
    {
        await using var server = new RedirectingServer();
        var services = new ServiceCollection();
        services.AddPlexClient(_ => new PlexConnection(server.BaseUrl, Token, ClientId));
        await using var provider = services.BuildServiceProvider();
        var plex = provider.GetRequiredService<IPlexClient>();

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            plex.GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.StartsWith("Plex GET /library/sections returned HTTP 302: the Plex URL redirects", ex.Message);
        Assert.Equal(PlexFailureKind.Redirect, ex.Kind);
        var head = Assert.Single(server.RequestHeads);
        Assert.StartsWith("GET /library/sections ", head);
    }

    [Fact]
    public async Task AddPlexClientRegistersNamedHttpClientWithInfiniteTimeoutAndIPlexClient()
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""
            {"MediaContainer": {"Directory": [{"key": "2", "title": "Anime", "type": "show"}]}}
            """));

        var services = new ServiceCollection();
        services.AddPlexClient(_ => DefaultConnection)
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var namedClient = factory.CreateClient(PlexClient.HttpClientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, namedClient.Timeout);

        var plex = provider.GetRequiredService<IPlexClient>();
        var sections = await plex.GetSectionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal([new PlexSection(2, "Anime", "show")], sections);
    }

    [Fact]
    public void TheRegisteredClientBuffersAtMost64MiBOfAResponse()
    {
        var services = new ServiceCollection();
        services.AddPlexClient(_ => DefaultConnection);
        using var provider = services.BuildServiceProvider();

        var namedClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(PlexClient.HttpClientName);

        Assert.Equal(64L * 1024 * 1024, PlexClient.MaxResponseBytes);
        Assert.Equal(PlexClient.MaxResponseBytes, namedClient.MaxResponseContentBufferSize);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResponseBodyOverTheCapFailsAsAPlexException(bool declaredLength)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ZeroContent(PlexClient.MaxResponseBytes + 1, declaredLength),
        });
        var services = new ServiceCollection();
        services.AddPlexClient(_ => DefaultConnection)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var plex = provider.GetRequiredService<IPlexClient>();

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            plex.GetSectionsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Plex GET /library/sections failed: HttpRequestException", ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AddPlexClientParameterlessOverloadUsesRegisteredConnectionFunc()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));

        var services = new ServiceCollection();
        services.AddSingleton<Func<PlexConnection>>(() => DefaultConnection);
        services.AddPlexClient()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        var plex = provider.GetRequiredService<IPlexClient>();
        await plex.MarkPlayedAsync("42", TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.Equal("/:/scrobble", req.Uri.AbsolutePath);
    }

    [Fact]
    public async Task HttpClientFactoryConstructorUsesNamedClient()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(f => f.CreateClient(PlexClient.HttpClientName)).Returns(http);

        var client = new PlexClient(factory.Object, () => DefaultConnection);
        await client.MarkPlayedAsync("77", TestContext.Current.CancellationToken);

        factory.Verify(f => f.CreateClient(PlexClient.HttpClientName), Times.Once);
        Assert.Single(handler.Requests);
    }

    // A token pasted into the settings with a space or a line break around it worked before the printable-ASCII
    // rule and must keep working: only what is inside the value is checked.
    [Theory]
    [InlineData(" tok-en_1 ")]
    [InlineData("tok-en_1\n")]
    [InlineData("\ttok-en_1")]
    public async Task WhitespaceAroundATokenIsTrimmedNotRefused(string token)
    {
        var handler = new FakeHttpMessageHandler(JsonResponse("""{"MediaContainer": {"size": 0}}"""));
        var client = MakeClient(handler, () => new PlexConnection(BaseUrl, token, ClientId));

        await client.GetSectionsAsync(TestContext.Current.CancellationToken);

        Assert.Equal("tok-en_1", Header(Assert.Single(handler.Requests), "X-Plex-Token"));
    }
}
