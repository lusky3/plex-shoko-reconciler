using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Plex;

/// <summary>Connection details read from configuration at call time. <see cref="ToString"/> omits <see cref="Token"/>.</summary>
public sealed record PlexConnection(string BaseUrl, string Token, string ClientIdentifier = "")
{
    public override string ToString() =>
        $"PlexConnection {{ BaseUrl = {BaseUrl}, ClientIdentifier = {ClientIdentifier} }}";
}

/// <summary>
/// Plex Media Server HTTP client: library sections, paged episode and film watch state, accounts, play history per account, scrobble writes and resume positions.
/// Error messages name the backend, method, and host-less path, never the token or raw response payload.
/// </summary>
public sealed partial class PlexClient : IPlexClient
{
    public const string HttpClientName = "PlexReconciler.Plex";
    public const string DefaultClientIdentifier = "Shoko.Plugin.PlexReconciler";
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(25);

    /// <summary>
    /// The most the registered client buffers of one response: 64 MiB. A page of <see cref="DefaultPageSize"/>
    /// episodes is far smaller; a larger body fails the request instead of filling memory.
    /// </summary>
    public const long MaxResponseBytes = 64L * 1024 * 1024;

    public const int DefaultPageSize = 500;
    public const int DefaultMaxPages = 1000;
    public const int OwnerAccountId = 1;

    private readonly Func<HttpClient> _httpFactory;
    private readonly Func<PlexConnection> _connection;
    private readonly TimeSpan _readTimeout;
    private readonly TimeSpan _writeTimeout;
    private readonly int _pageSize;
    private readonly int _maxPages;

    public PlexClient(
        IHttpClientFactory httpClientFactory,
        Func<PlexConnection> connection,
        TimeSpan? readTimeout = null,
        TimeSpan? writeTimeout = null)
        : this(
            () => (httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory))).CreateClient(HttpClientName),
            connection,
            readTimeout,
            writeTimeout,
            DefaultPageSize,
            DefaultMaxPages)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
    }

    internal PlexClient(
        HttpClient http,
        Func<PlexConnection> connection,
        TimeSpan? readTimeout,
        TimeSpan? writeTimeout,
        int pageSize,
        int maxPages)
        : this(
            () => http ?? throw new ArgumentNullException(nameof(http)),
            connection,
            readTimeout,
            writeTimeout,
            pageSize,
            maxPages)
    {
        ArgumentNullException.ThrowIfNull(http);
    }

    private PlexClient(
        Func<HttpClient> httpFactory,
        Func<PlexConnection> connection,
        TimeSpan? readTimeout,
        TimeSpan? writeTimeout,
        int pageSize,
        int maxPages)
    {
        _httpFactory = httpFactory ?? throw new ArgumentNullException(nameof(httpFactory));
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _readTimeout = readTimeout ?? DefaultReadTimeout;
        _writeTimeout = writeTimeout ?? DefaultWriteTimeout;

        if (_readTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(readTimeout), "Read timeout must be positive.");
        if (_writeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(writeTimeout), "Write timeout must be positive.");
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be at least 1.");
        if (maxPages < 1)
            throw new ArgumentOutOfRangeException(nameof(maxPages), "Max pages must be at least 1.");

        _pageSize = pageSize;
        _maxPages = maxPages;
    }

    public async Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct = default)
    {
        const string path = "/library/sections";
        using var doc = await SendAsync(HttpMethod.Get, path, query: null, extraHeaders: null, _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
        try
        {
            var container = GetMediaContainer(doc.RootElement);
            if (!container.TryGetProperty("Directory", out var directory) || directory.ValueKind == JsonValueKind.Null)
                return [];
            if (directory.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Directory is not an array");

            var sections = new List<PlexSection>();
            foreach (var entry in directory.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Directory entry is not an object");
                if (!entry.TryGetProperty("key", out var keyEl) || keyEl.ValueKind == JsonValueKind.Null)
                    throw new InvalidDataException("Missing section key");
                if (!entry.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Missing section title");
                if (!entry.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Missing section type");

                sections.Add(new PlexSection(
                    ParseInt32(keyEl),
                    titleEl.GetString()!,
                    typeEl.GetString()!));
            }

            return sections;
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(path, ex);
        }
    }

    public Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct = default) =>
        ListItemsAsync(section, "type=4", ParseEpisode, ct);

    public Task<IReadOnlyList<PlexItem>> ListFilmsAsync(int section, CancellationToken ct = default) =>
        ListItemsAsync(section, "type=1", ParseFilm, ct);

    private async Task<IReadOnlyList<PlexItem>> ListItemsAsync(
        int section, string query, Func<JsonElement, int, PlexItem> parse, CancellationToken ct)
    {
        var path = $"/library/sections/{section.ToString(CultureInfo.InvariantCulture)}/all";
        var raw = await PagedAsync(path, query, ItemSignature, ct).ConfigureAwait(false);
        try
        {
            var items = new List<PlexItem>(raw.Count);
            foreach (var entry in raw)
                items.Add(parse(entry, section));
            return items;
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(path, ex);
        }
    }

    /// <summary>Most rating keys one <see cref="GetViewCountsAsync"/> request names, which keeps its address short.</summary>
    public const int MaxKeysPerViewCountRequest = 50;

    private const int MaxRatingKeyDigits = 20;

    private static bool IsRatingKey(string? key) =>
        key is { Length: > 0 and <= MaxRatingKeyDigits } && key.All(char.IsAsciiDigit);

    public async Task<IReadOnlyDictionary<string, int>> GetViewCountsAsync(IReadOnlyCollection<string> ratingKeys, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ratingKeys);
        var keys = ratingKeys.Distinct(StringComparer.Ordinal).ToList();
        // The keys become part of the request path, so nothing but digits may reach it.
        if (!keys.TrueForAll(IsRatingKey))
            throw new ArgumentException("A rating key must be 1 to 20 digits.", nameof(ratingKeys));

        const string basePath = "/library/metadata";
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var chunk in keys.Chunk(MaxKeysPerViewCountRequest))
        {
            var path = $"{basePath}/{string.Join(',', chunk)}";
            using var doc = await SendAsync(HttpMethod.Get, path, query: null, extraHeaders: null, _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
            try
            {
                var container = GetMediaContainer(doc.RootElement);
                if (!container.TryGetProperty("Metadata", out var metadata) || metadata.ValueKind == JsonValueKind.Null)
                    continue;
                if (metadata.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Metadata is not an array");
                foreach (var entry in metadata.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Metadata entry is not an object");
                    if (!entry.TryGetProperty("ratingKey", out var rkEl) || rkEl.ValueKind == JsonValueKind.Null)
                        throw new InvalidDataException("Missing ratingKey");
                    counts[ParseScalarString(rkEl)] = ParseViewCount(entry);
                }
            }
            catch (Exception ex) when (IsMalformedBody(ex))
            {
                throw BadBody(basePath, ex);
            }
        }
        return counts;
    }

    private const string HistoryPath = "/status/sessions/history/all";

    public async Task<IReadOnlyList<PlexAccount>> GetAccountsAsync(CancellationToken ct = default)
    {
        const string path = "/accounts";
        using var doc = await SendAsync(HttpMethod.Get, path, query: null, extraHeaders: null, _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
        try
        {
            var container = GetMediaContainer(doc.RootElement);
            if (!container.TryGetProperty("Account", out var list) || list.ValueKind == JsonValueKind.Null)
                return [];
            if (list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Account is not an array");

            var accounts = new List<PlexAccount>();
            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Account entry is not an object");
                if (!entry.TryGetProperty("id", out var idEl))
                    throw new InvalidDataException("Missing account id");
                accounts.Add(new PlexAccount(ParseInt64(idEl), OptionalText(entry, "name") ?? string.Empty));
            }

            return accounts;
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(path, ex);
        }
    }

    public async Task<bool> HasPlaysAsync(long accountId, CancellationToken ct = default)
    {
        var query = $"accountID={accountId.ToString(CultureInfo.InvariantCulture)}";
        using var doc = await SendAsync(HttpMethod.Get, HistoryPath, query, PagingHeaders(0, 1), _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
        // A row of another account, or of none, would also fail this account's history read, so it does not count.
        return ParsePage(HistoryPath, doc).Items.Exists(play => AccountOf(play) == accountId);
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct = default) =>
        ReadHistoryAsync(section, OwnerAccountId, checkAccount: false, ct);

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetAccountHistoryAsync(
        int section, long accountId, CancellationToken ct = default) =>
        ReadHistoryAsync(section, accountId, checkAccount: true, ct);

    /// <param name="checkAccount">Fail the read on a row that does not name the account asked for.</param>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> ReadHistoryAsync(
        int section, long accountId, bool checkAccount, CancellationToken ct)
    {
        const string path = HistoryPath;
        var query = $"librarySectionID={section.ToString(CultureInfo.InvariantCulture)}&accountID={accountId.ToString(CultureInfo.InvariantCulture)}";
        var raw = await PagedAsync(path, query, HistorySignature, ct).ConfigureAwait(false);
        var grouped = new Dictionary<string, List<DateTimeOffset>>(StringComparer.Ordinal);
        try
        {
            foreach (var entry in raw)
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("History entry is not an object");

                if (checkAccount && AccountOf(entry) is var account && account != accountId)
                {
                    throw new PlexException(account is null
                        ? $"Plex GET {path} returned a play without a readable account id"
                        : $"Plex GET {path} returned a play of another account");
                }

                if (!entry.TryGetProperty("ratingKey", out var rkEl) || rkEl.ValueKind == JsonValueKind.Null)
                    continue;
                if (!entry.TryGetProperty("viewedAt", out var viewedEl) || viewedEl.ValueKind == JsonValueKind.Null)
                    continue;

                var rk = ParseScalarString(rkEl);
                var ts = ParseEpochUtc(viewedEl);
                if (!grouped.TryGetValue(rk, out var plays))
                {
                    plays = [];
                    grouped[rk] = plays;
                }
                plays.Add(ts);
            }
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(path, ex);
        }

        var result = new Dictionary<string, IReadOnlyList<DateTimeOffset>>(grouped.Count, StringComparer.Ordinal);
        foreach (var (rk, plays) in grouped)
        {
            plays.Sort();
            result[rk] = plays;
        }
        return result;
    }

    public async Task MarkPlayedAsync(string ratingKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ratingKey);
        const string path = "/:/scrobble";
        var query = $"identifier=com.plexapp.plugins.library&key={Uri.EscapeDataString(ratingKey)}";
        await SendAsync(HttpMethod.Get, path, query, extraHeaders: null, _writeTimeout, IgnoreBodyAsync, ct).ConfigureAwait(false);
    }

    private async Task<List<JsonElement>> PagedAsync(
        string path,
        string query,
        Func<JsonElement, string?> signature,
        CancellationToken ct)
    {
        var output = new List<JsonElement>();
        var start = 0;
        string?[]? previous = null;

        for (var page = 0; page < _maxPages; page++)
        {
            using var doc = await SendAsync(HttpMethod.Get, path, query, PagingHeaders(start, _pageSize), _readTimeout, ReadJsonAsync, ct).ConfigureAwait(false);
            var (items, total) = ParsePage(path, doc);
            if (items.Count == 0)
                return output;

            var pageSig = new string?[items.Count];
            try
            {
                for (var i = 0; i < items.Count; i++)
                    pageSig[i] = items[i].ValueKind == JsonValueKind.Object ? signature(items[i]) : null;
            }
            catch (Exception ex) when (IsMalformedBody(ex))
            {
                throw BadBody(path, ex);
            }

            if (previous is not null && pageSig.AsSpan().SequenceEqual(previous))
                throw new PlexException($"Plex GET {path} pagination did not advance");

            previous = pageSig;
            output.AddRange(items);
            start += items.Count;

            // A server may cap pages below the requested size, so a short page ends paging only when the server
            // gave no totalSize to count against.
            var done = total is { } totalSize ? start >= totalSize : items.Count < _pageSize;
            if (done)
                return output;
        }

        throw new PlexException($"Plex GET {path} pagination exceeded {_maxPages.ToString(CultureInfo.InvariantCulture)} pages");
    }

    private static KeyValuePair<string, string>[] PagingHeaders(int start, int size) =>
    [
        new("X-Plex-Container-Start", start.ToString(CultureInfo.InvariantCulture)),
        new("X-Plex-Container-Size", size.ToString(CultureInfo.InvariantCulture)),
    ];

    /// <summary>
    /// Sends one request and reads its result with <paramref name="read"/>. This is the only place a request is
    /// sent. One timeout covers the whole exchange: the send, the wait for the response and the work of
    /// <paramref name="read"/>, which gets a token that is cancelled when the timeout passes or the caller cancels.
    /// A timeout is reported as a <see cref="PlexException"/>; a cancellation by the caller is not caught here.
    /// The response is disposed before this method returns, so <paramref name="read"/> must return a result that
    /// does not need it any more.
    /// </summary>
    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        string? query,
        IEnumerable<KeyValuePair<string, string>>? extraHeaders,
        TimeSpan timeout,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        exchangeCts.CancelAfter(timeout);

        using var request = BuildRequest(method, path, query, extraHeaders);
        var http = _httpFactory();
        try
        {
            HttpResponseMessage sent;
            try
            {
                // ResponseContentRead buffers the whole body inside this call, which is what applies the client's
                // MaxResponseContentBufferSize cap.
                sent = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, exchangeCts.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw TransportFailure(method, path, ex);
            }

            using var response = sent;
            ThrowIfNotSuccess(method, path, response);
            try
            {
                return await read(response, exchangeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                // Not reached while the body is buffered by the send above. Kept so that a body read from the
                // network would report a broken connection the same way.
                throw TransportFailure(method, path, ex);
            }
            catch (JsonException ex)
            {
                throw BadBody(path, ex);
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PlexException($"Plex {method} {path} timed out", ex, PlexFailureKind.NoAnswer);
        }
    }

    /// <summary>Reads the response body as a JSON document. The caller disposes the document.</summary>
    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>For a request whose answer is its status alone: the body is not looked at.</summary>
    private static Task<bool> IgnoreBodyAsync(HttpResponseMessage response, CancellationToken ct) => Task.FromResult(true);

    /// <summary>Throws the <see cref="PlexException"/> for a response whose status is not a success.</summary>
    private static void ThrowIfNotSuccess(HttpMethod method, string path, HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;

        var statusCode = (int)response.StatusCode;
        var kind = PlexException.KindOf(statusCode);
        var message = $"Plex {method} {path} returned HTTP {statusCode.ToString(CultureInfo.InvariantCulture)}";
        // The Location value is left out: it is another host's address and may carry a query.
        if (kind == PlexFailureKind.Redirect)
            message += ": the Plex URL redirects to another address, and the Plex token is not sent along a redirect. "
                + "Set the Plex URL to the server's final address.";
        throw new PlexException(message, kind: kind, statusCode: statusCode);
    }

    /// <summary>The request for <paramref name="path"/> against the connection configured right now.</summary>
    private HttpRequestMessage BuildRequest(
        HttpMethod method,
        string path,
        string? query,
        IEnumerable<KeyValuePair<string, string>>? extraHeaders)
    {
        var conn = _connection() ?? throw new PlexException($"Plex {method} {path} failed: missing connection");
        var baseUrl = (conn.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
            throw new PlexException($"Plex {method} {path} failed: missing Plex URL");

        var fullUrl = string.IsNullOrEmpty(query) ? $"{baseUrl}{path}" : $"{baseUrl}{path}?{query}";
        if (!IsBareBaseUrl(baseUrl) ||
            !Uri.TryCreate(fullUrl, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            throw new PlexException($"Plex {method} {path} failed: invalid Plex URL");
        }

        // A pasted token often carries a space or a line break around it: only what is inside the value is checked.
        var token = conn.Token?.Trim();
        if (string.IsNullOrEmpty(token) || !PlexHeaders.IsPrintableAscii(token))
            throw new PlexException($"Plex {method} {path} failed: missing or invalid Plex token");

        var clientId = string.IsNullOrWhiteSpace(conn.ClientIdentifier)
            ? DefaultClientIdentifier
            : conn.ClientIdentifier.Trim();
        if (!PlexHeaders.IsPrintableAscii(clientId))
            throw new PlexException($"Plex {method} {path} failed: invalid Plex client identifier");

        var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", clientId);
        if (extraHeaders is not null)
        {
            foreach (var (name, value) in extraHeaders)
                request.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    /// <summary>
    /// True when the base URL is only a scheme, host, port and path. The request path and query are appended to it,
    /// so a query or fragment of its own would swallow them, and user info would send credentials with every
    /// request. The text is checked as well as the parsed address, so an empty <c>?</c>, <c>#</c> or <c>@</c> is
    /// refused too.
    /// </summary>
    private static bool IsBareBaseUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0
            || baseUrl.Contains('?') || baseUrl.Contains('#'))
            return false;
        var schemeEnd = baseUrl.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return false;
        var hostStart = schemeEnd + 3;
        var pathStart = baseUrl.IndexOfAny(['/', '\\'], hostStart);
        var at = baseUrl.IndexOf('@', hostStart);
        return at < 0 || (pathStart >= 0 && at > pathStart);
    }

    private static (List<JsonElement> Items, int? Total) ParsePage(string path, JsonDocument doc)
    {
        try
        {
            var container = GetMediaContainer(doc.RootElement);
            var items = new List<JsonElement>();
            if (container.TryGetProperty("Metadata", out var metadata) && metadata.ValueKind != JsonValueKind.Null)
            {
                if (metadata.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Metadata is not an array");
                foreach (var item in metadata.EnumerateArray())
                    items.Add(item.Clone());
            }

            int? total = null;
            if (container.TryGetProperty("totalSize", out var totalEl) && totalEl.ValueKind != JsonValueKind.Null)
                total = ParseInt32(totalEl);

            return (items, total);
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw BadBody(path, ex);
        }
    }

    private static JsonElement GetMediaContainer(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Root JSON is not an object");
        if (!root.TryGetProperty("MediaContainer", out var container) || container.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("MediaContainer is not an object");
        return container;
    }

    private static PlexItem ParseEpisode(JsonElement m, int section) => ParseItem(m, section) with { Title = ParseDisplayTitle(m) };

    private static PlexItem ParseFilm(JsonElement m, int section) =>
        ParseItem(m, section) with
        {
            IsFilm = true,
            Title = PlexItem.FilmTitle(OptionalText(m, "title"), OptionalIndex(m, "year")),
        };

    /// <summary>What episodes and films have in common: everything but the title.</summary>
    private static PlexItem ParseItem(JsonElement m, int section)
    {
        if (m.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Item entry is not an object");
        if (!m.TryGetProperty("ratingKey", out var rkEl) || rkEl.ValueKind == JsonValueKind.Null)
            throw new InvalidDataException("Missing ratingKey");

        return new PlexItem(ParseScalarString(rkEl), section, ParsePartPaths(m), ParseViewCount(m), ParseLastViewedAt(m))
        {
            ViewOffsetMs = OptionalMilliseconds(m, "viewOffset"),
            DurationMs = OptionalMilliseconds(m, "duration") ?? 0,
        };
    }

    /// <summary>The title is only shown in reports, so nothing in it fails the item: an unusable part is left out.</summary>
    private static string? ParseDisplayTitle(JsonElement episode) =>
        PlexItem.DisplayTitle(
            OptionalText(episode, "grandparentTitle"),
            OptionalIndex(episode, "parentIndex"),
            OptionalIndex(episode, "index"),
            OptionalText(episode, "title"));

    private static string? OptionalText(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    /// <summary>A season or episode number or a year, sent as a number or as digits in a string; anything else is null.</summary>
    private static int? OptionalIndex(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var el))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt32(out var n) && n >= 0 => n,
            JsonValueKind.String when int.TryParse(el.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
    }

    /// <summary>
    /// A position or a length: 0 when it is missing, <c>null</c> when it can't be read, is negative or is longer than any
    /// video (almost 25 days). Only position sync uses them, so nothing in them fails the item.
    /// </summary>
    private static long? OptionalMilliseconds(JsonElement entry, string name)
    {
        try
        {
            if (!entry.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
                return 0;
            return ParseInt64(el) is >= 0 and <= int.MaxValue and var value ? value : null;
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            return null;
        }
    }

    /// <summary>The file path of every part of every media version of an item.</summary>
    private static List<string> ParsePartPaths(JsonElement item)
    {
        var paths = new List<string>();
        if (!item.TryGetProperty("Media", out var mediaList) || mediaList.ValueKind == JsonValueKind.Null)
            return paths;
        if (mediaList.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Media is not an array");

        foreach (var media in mediaList.EnumerateArray())
        {
            if (media.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Media entry is not an object");
            if (!media.TryGetProperty("Part", out var partList) || partList.ValueKind == JsonValueKind.Null)
                continue;
            if (partList.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Part is not an array");

            foreach (var part in partList.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Part entry is not an object");
                if (!part.TryGetProperty("file", out var fileEl) || fileEl.ValueKind == JsonValueKind.Null)
                    continue;
                if (fileEl.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Part file is not a string");
                var file = fileEl.GetString();
                if (!string.IsNullOrEmpty(file))
                    paths.Add(file);
            }
        }

        return paths;
    }

    /// <summary>Plex leaves <c>viewCount</c> out, or sends an empty string, for an unwatched item: both are 0.</summary>
    private static int ParseViewCount(JsonElement item)
    {
        if (!item.TryGetProperty("viewCount", out var vcEl) || vcEl.ValueKind == JsonValueKind.Null)
            return 0;
        if (vcEl.ValueKind == JsonValueKind.String && vcEl.GetString() is "")
            return 0;
        return ParseInt32(vcEl);
    }

    /// <summary>A missing or zero <c>lastViewedAt</c> means the item was never played.</summary>
    private static DateTimeOffset? ParseLastViewedAt(JsonElement item)
    {
        if (!item.TryGetProperty("lastViewedAt", out var lvEl) || lvEl.ValueKind == JsonValueKind.Null)
            return null;
        return IsZeroNumber(lvEl) ? null : ParseEpochUtc(lvEl);
    }

    private static string? ItemSignature(JsonElement m) =>
        m.TryGetProperty("ratingKey", out var rk) && rk.ValueKind != JsonValueKind.Null
            ? TokenSignature(rk)
            : null;

    private static string? HistorySignature(JsonElement m)
    {
        if (m.TryGetProperty("historyKey", out var hk) && hk.ValueKind != JsonValueKind.Null)
            return "hk:" + TokenSignature(hk);

        var rk = m.TryGetProperty("ratingKey", out var rkEl) && rkEl.ValueKind != JsonValueKind.Null
            ? TokenSignature(rkEl)
            : string.Empty;
        var va = m.TryGetProperty("viewedAt", out var vaEl) && vaEl.ValueKind != JsonValueKind.Null
            ? TokenSignature(vaEl)
            : string.Empty;
        return $"pair:{rk}\0{va}";
    }

    /// <summary>The account a history row names; <c>null</c> when it names none or the id cannot be read.</summary>
    private static long? AccountOf(JsonElement play)
    {
        try
        {
            return play.ValueKind == JsonValueKind.Object && play.TryGetProperty("accountID", out var id) ? ParseInt64(id) : null;
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            return null;
        }
    }

    private static string TokenSignature(JsonElement el) =>
        el.ValueKind == JsonValueKind.String ? "s:" + el.GetString() : "r:" + el.GetRawText();

    private static string ParseScalarString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString()!,
        JsonValueKind.Number => el.GetRawText(),
        _ => throw new InvalidDataException("Expected string or number"),
    };

    private static int ParseInt32(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number when el.TryGetInt32(out var n) => n,
        JsonValueKind.String when int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => throw new FormatException("Value is not a valid 32-bit integer"),
    };

    private static long ParseInt64(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number when el.TryGetInt64(out var n) => n,
        JsonValueKind.String when long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => throw new FormatException("Value is not a valid 64-bit integer"),
    };

    private static bool IsZeroNumber(JsonElement el) =>
        el.ValueKind == JsonValueKind.Number &&
        ((el.TryGetInt64(out var i) && i == 0) || (el.TryGetDouble(out var d) && d == 0.0));

    private static DateTimeOffset ParseEpochUtc(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Number)
            throw new InvalidDataException("Timestamp is not a number");

        if (el.TryGetInt64(out var seconds))
            return DateTimeOffset.FromUnixTimeSeconds(seconds);

        if (el.TryGetDouble(out var fractional) && double.IsFinite(fractional))
        {
            var ticks = checked((long)Math.Round(fractional * TimeSpan.TicksPerSecond));
            return new DateTimeOffset(checked(DateTimeOffset.UnixEpoch.Ticks + ticks), TimeSpan.Zero);
        }

        throw new InvalidDataException("Timestamp is not a finite number");
    }

    /// <summary>
    /// What the parsers throw for a body that is JSON but not the shape Plex documents. An
    /// <see cref="InvalidOperationException"/> is a string or name that is not valid text (an unpaired surrogate).
    /// </summary>
    private static bool IsMalformedBody(Exception ex) =>
        ex is InvalidDataException or FormatException or OverflowException or ArgumentOutOfRangeException
            or InvalidOperationException;

    private static PlexException BadBody(string path, Exception ex) =>
        new($"Plex GET {path} returned an unexpected body ({ex.GetType().Name})", ex);

    // The transport exception is not attached: its message is written by the HTTP stack and may quote request
    // details, and PlexException.ToString() must stay free of them.
    private static PlexException TransportFailure(HttpMethod method, string path, Exception ex) =>
        new($"Plex {method} {path} failed: {ex.GetType().Name}", kind: PlexFailureKind.NoAnswer);
}
