using System.Net;
using System.Text;
using System.Web;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PlexPositionTests
{
    private const string Token = "SECRETTOKEN";

    private sealed class Handler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Token)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.TryGetValues("X-Plex-Token", out var values) ? values.Single() : null;
            Requests.Add((request.Method, request.RequestUri!, token));
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static PlexClient Client(Handler handler) => new(
        new HttpClient(handler), () => new PlexConnection("http://plex:32400", Token), null, null,
        PlexClient.DefaultPageSize, PlexClient.DefaultMaxPages);

    private static string Container(string members) => "{\"MediaContainer\": {" + members + "}}";

    private static string Metadata(params string[] entries) => Container($"\"Metadata\": [{string.Join(',', entries)}]");

    [Theory]
    [InlineData(""", "viewOffset": 600000, "duration": 1440000""", 600000, 1440000)]
    [InlineData(""", "viewOffset": "600000", "duration": "1440000" """, 600000, 1440000)]
    [InlineData(""", "viewOffset": "x", "duration": "x" """, null, 0)]
    [InlineData(""", "viewOffset": -5, "duration": -5""", null, 0)]
    [InlineData(""", "viewOffset": 1.5, "duration": {}""", null, 0)]
    [InlineData(""", "viewOffset": null, "duration": "\ud800" """, 0, 0)]
    [InlineData(""", "viewOffset": "\ud800" """, null, 0)]
    [InlineData(""", "viewOffset": 2147483647, "duration": 2147483647""", 2147483647, 2147483647)]
    [InlineData(""", "viewOffset": 2147483648, "duration": 2147483648""", null, 0)]
    [InlineData(""", "viewOffset": 9223372036854775807, "duration": "9223372036854775807" """, null, 0)]
    [InlineData("", 0, 0)]
    public async Task AListingReadsPositionAndLength(string members, int? offset, long duration)
    {
        var client = Client(new Handler(Metadata($$"""{"ratingKey": "55"{{members}}}""")));

        var episode = Assert.Single(await client.ListEpisodesAsync(4, TestContext.Current.CancellationToken));
        var film = Assert.Single(await client.ListFilmsAsync(4, TestContext.Current.CancellationToken));

        Assert.Equal(((long?)offset, duration), (episode.ViewOffsetMs, episode.DurationMs));
        Assert.Equal(((long?)offset, duration), (film.ViewOffsetMs, film.DurationMs));
    }

    [Theory]
    [InlineData("movie", true)]
    [InlineData("episode", false)]
    public async Task OneItemIsReadWithoutAListing(string type, bool film)
    {
        var handler = new Handler(Metadata(
            $$"""{"ratingKey": "55", "type": "{{type}}", "librarySectionID": 4, "viewOffset": 600000, "duration": 1440000}"""));

        var item = await Client(handler).GetItemAsync("55", TestContext.Current.CancellationToken);

        Assert.NotNull(item);
        Assert.Equal(("55", 4, film), (item.RatingKey, item.Section, item.IsFilm));
        Assert.Equal((600000L, 1440000L), (item.ViewOffsetMs, item.DurationMs));
        var request = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Get, "/library/metadata/55"), (request.Method, request.Uri.AbsolutePath));
        Assert.Equal("?includeMarkers=1", request.Uri.Query);
    }

    // 0 stands for a start that is not known: every position is past it.
    [Theory]
    [InlineData("", null)]
    [InlineData(""", "Marker": null""", null)]
    [InlineData(""", "Marker": []""", null)]
    [InlineData(""", "Marker": [{"type": "credits", "startTimeOffset": 1200000}]""", 1200000L)]
    [InlineData(""", "Marker": [{"type": "credits", "startTimeOffset": "1200000"}]""", 1200000L)]
    [InlineData(""", "Marker": [{"type": "credits", "startTimeOffset": 1300000}, {"type": "credits", "startTimeOffset": 1200000}]""", 1200000L)]
    [InlineData(""", "Marker": [{"type": "intro", "startTimeOffset": 1000}, {"type": "credits", "startTimeOffset": 1200000}]""", 1200000L)]
    [InlineData(""", "Marker": [{"type": "intro", "startTimeOffset": "x"}]""", null)]
    [InlineData(""", "Marker": [{"type": "commercial"}]""", null)]
    [InlineData(""", "Marker": [{"type": "credits"}]""", 0L)]
    [InlineData(""", "Marker": [{"type": "credits", "startTimeOffset": "x"}]""", 0L)]
    [InlineData(""", "Marker": [{"type": "credits", "startTimeOffset": -5}]""", 0L)]
    [InlineData(""", "Marker": [{"type": "credits", "startTimeOffset": 1200000}, {"type": "credits"}]""", 0L)]
    [InlineData(""", "Marker": [{"startTimeOffset": 1200000}]""", 0L)]
    [InlineData(""", "Marker": [{"type": 5, "startTimeOffset": 1200000}]""", 0L)]
    [InlineData(""", "Marker": [{"type": "\ud800", "startTimeOffset": 1200000}]""", 0L)]
    [InlineData(""", "Marker": [5]""", 0L)]
    [InlineData(""", "Marker": {"type": "credits"}""", 0L)]
    public async Task TheFirstCreditsMarkerIsRead(string members, long? expected)
    {
        var handler = new Handler(Metadata($$"""{"ratingKey": "55", "librarySectionID": 4, "viewOffset": 600000{{members}}}"""));

        var item = await Client(handler).GetItemAsync("55", TestContext.Current.CancellationToken);

        Assert.Equal((600000L, expected), (item!.ViewOffsetMs, item.FirstCreditsMs));
    }

    [Fact]
    public async Task TheSectionOfOneItemMayBeNamedByTheContainer()
    {
        var handler = new Handler(Container("\"librarySectionID\": 4, \"Metadata\": [{\"ratingKey\": \"55\"}]"));

        var item = await Client(handler).GetItemAsync("55", TestContext.Current.CancellationToken);

        Assert.Equal(4, item?.Section);
    }

    [Theory]
    [InlineData("""{"MediaContainer": {"size": 0}}""", HttpStatusCode.OK)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "56", "librarySectionID": 4}]}}""", HttpStatusCode.OK)]
    [InlineData("", HttpStatusCode.NotFound)]
    public async Task AnItemThatPlexDoesNotHaveIsNull(string body, HttpStatusCode status) =>
        Assert.Null(await Client(new Handler(body, status)).GetItemAsync("55", TestContext.Current.CancellationToken));

    [Fact]
    public async Task AnyOtherFailureToReadOneItemIsAPlexException()
    {
        var client = Client(new Handler("", HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<PlexException>(() => client.GetItemAsync("55", TestContext.Current.CancellationToken));

        Assert.Equal(500, ex.StatusCode);
    }

    [Theory]
    [InlineData("""{"MediaContainer": {"size": 0}}""", false)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "55", "accountID": 7}]}}""", true)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "56", "accountID": 7}]}}""", null)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "55", "accountID": 8}]}}""", null)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"accountID": 7}]}}""", null)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "55"}]}}""", null)]
    [InlineData("""{"MediaContainer": {"Metadata": ["x"]}}""", null)]
    public async Task HasPlayOfCountsOnlyARowOfTheItemAndTheAccount(string body, bool? expected)
    {
        var handler = new Handler(body);
        var read = () => Client(handler).HasPlayOfAsync("55", 7, TestContext.Current.CancellationToken);

        if (expected is { } played)
            Assert.Equal(played, await read());
        else
            await Assert.ThrowsAsync<PlexException>(read);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/status/sessions/history/all", request.Uri.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.Uri.Query);
        Assert.Equal(("7", "55"), (query["accountID"], query["metadataItemID"]));
    }

    [Theory]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "55", "Player": {"state": "playing"}}]}}""", true)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "9"}, {"ratingKey": 55, "Player": {"state": "paused"}}]}}""", true)]
    [InlineData("""{"MediaContainer": {"Metadata": [{"ratingKey": "56", "Player": {"state": "playing"}}]}}""", false)]
    [InlineData("""{"MediaContainer": {"size": 0}}""", false)]
    public async Task ASessionOfTheItemCountsAsPlaying(string body, bool playing)
    {
        var handler = new Handler(body);

        Assert.Equal(playing, await Client(handler).IsPlayingAsync("55", TestContext.Current.CancellationToken));
        Assert.Equal("/status/sessions", Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    [Theory]
    [InlineData("90", 90)]
    [InlineData("\"85\"", 85)]
    [InlineData("1", 1)]
    [InlineData("100", 100)]
    [InlineData("0", null)]
    [InlineData("101", null)]
    [InlineData("\"x\"", null)]
    [InlineData("true", null)]
    [InlineData(null, null)]
    public async Task ThePlayedThresholdIsReadFromTheServer(string? value, int? expected)
    {
        var setting = value is null ? "" : $$""", {"id": "LibraryVideoPlayedThreshold", "value": {{value}}}""";
        var handler = new Handler(Container($$""" "Setting": [{"id": "Other", "value": 5}{{setting}}] """));

        Assert.Equal(expected, await Client(handler).GetPlayedThresholdAsync(TestContext.Current.CancellationToken));
        Assert.Equal("/:/prefs", Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task SavingAPositionPostsAStoppedTimeline()
    {
        var handler = new Handler("");

        await Client(handler).SavePositionAsync("55", 720000, 1440000, TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, "/:/timeline", Token), (request.Method, request.Uri.AbsolutePath, request.Token));
        var query = HttpUtility.ParseQueryString(request.Uri.Query);
        Assert.Equal(
            ["ratingKey=55", "key=/library/metadata/55", "identifier=com.plexapp.plugins.library", "state=stopped",
                "time=720000", "duration=1440000"],
            query.AllKeys.Select(k => $"{k}={query[k]}"));
    }

    [Fact]
    public async Task AFailedPositionSaveNamesItsMethod()
    {
        var client = Client(new Handler("", HttpStatusCode.BadRequest));

        var ex = await Assert.ThrowsAsync<PlexException>(() =>
            client.SavePositionAsync("55", 720000, 1440000, TestContext.Current.CancellationToken));

        Assert.Equal("Plex POST /:/timeline returned HTTP 400", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1/../2")]
    [InlineData("123456789012345678901")]
    public async Task AKeyThatIsNotANumberIsRefused(string key)
    {
        var handler = new Handler("");
        var client = Client(handler);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetItemAsync(key, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.HasPlayOfAsync(key, 1, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.IsPlayingAsync(key, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SavePositionAsync(key, 1, 2, ct));
        Assert.Empty(handler.Requests);
    }
}
