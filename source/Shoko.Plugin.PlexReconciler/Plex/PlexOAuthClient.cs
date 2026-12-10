using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Shoko.Plugin.PlexReconciler.Plex;

/// <summary>
/// plex.tv client for the PIN link flow and server discovery. Error messages name only the method and path, never a
/// token or a response body.
/// </summary>
public sealed class PlexOAuthClient : IPlexOAuthClient
{
    public const string Product = "Shoko Plex Reconciler";
    public static readonly Uri BaseAddress = new("https://plex.tv/");
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The most the registered client buffers of one plex.tv response: 4 MiB.</summary>
    public const long MaxResponseBytes = 4L * 1024 * 1024;

    private readonly HttpClient _http;

    public PlexOAuthClient(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    /// <summary>The page the user opens to approve a PIN.</summary>
    public static string BuildAuthUrl(string clientId, string code) =>
        $"https://app.plex.tv/auth#?clientID={Uri.EscapeDataString(clientId)}&code={Uri.EscapeDataString(code)}"
        + $"&context%5Bdevice%5D%5Bproduct%5D={Uri.EscapeDataString(Product)}";

    public async Task<PlexPin> StartPinAsync(string clientId, CancellationToken ct = default)
    {
        using var doc = await SendAsync(HttpMethod.Post, "api/v2/pins?strong=true", clientId, null, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var pinId)
            || !root.TryGetProperty("code", out var codeEl) || codeEl.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(codeEl.GetString()))
            throw new PlexException("plex.tv POST api/v2/pins returned an unexpected payload");
        var code = codeEl.GetString()!;
        return new PlexPin(pinId, code, BuildAuthUrl(clientId, code))
        {
            ExpiresAt = ExpiresAt(root),
            ExpiresIn = ExpiresIn(root),
        };
    }

    private static DateTimeOffset? ExpiresAt(JsonElement pin) =>
        pin.TryGetProperty("expiresAt", out var at) && at.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
            ? when
            : null;

    private static TimeSpan? ExpiresIn(JsonElement pin) =>
        pin.TryGetProperty("expiresIn", out var seconds) && seconds.ValueKind == JsonValueKind.Number
        && seconds.TryGetInt32(out var value) && value > 0
            ? TimeSpan.FromSeconds(value)
            : null;

    public async Task<string?> PollPinAsync(long pinId, string clientId, CancellationToken ct = default)
    {
        // plex.tv answers 404 for a PIN that has expired, which is not the same as plex.tv being down.
        using var doc = await SendAsync(
            HttpMethod.Get, $"api/v2/pins/{pinId.ToString(CultureInfo.InvariantCulture)}", clientId, null, ct,
            notFound: message => new PlexPinExpiredException(message))
            .ConfigureAwait(false);
        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("authToken", out var token)
            && token.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(token.GetString()))
            return token.GetString();
        return null;
    }

    public async Task<IReadOnlyList<PlexServer>> GetResourcesAsync(
        string token, string clientId, CancellationToken ct = default)
    {
        using var doc = await SendAsync(
            HttpMethod.Get, "api/v2/resources?includeHttps=1&includeRelay=1", clientId, token, ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new PlexException("plex.tv GET api/v2/resources returned an unexpected payload");
        var servers = new List<PlexServer>();
        foreach (var resource in doc.RootElement.EnumerateArray())
        {
            if (resource.ValueKind != JsonValueKind.Object || !ProvidesServer(resource) || !IsOwned(resource))
                continue;
            var connections = new List<PlexServerConnection>();
            if (resource.TryGetProperty("connections", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in list.EnumerateArray())
                {
                    if (c.ValueKind == JsonValueKind.Object
                        && c.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String
                        && !string.IsNullOrEmpty(uri.GetString()))
                    {
                        var local = c.TryGetProperty("local", out var l) && l.ValueKind == JsonValueKind.True;
                        connections.Add(new PlexServerConnection(uri.GetString()!, local));
                    }
                }
            }
            var name = resource.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() ?? "" : "";
            servers.Add(new PlexServer(name, connections));
        }
        return servers;
    }

    private static bool ProvidesServer(JsonElement resource) =>
        resource.TryGetProperty("provides", out var p) && p.ValueKind == JsonValueKind.String
        && (p.GetString() ?? "").Split(',', StringSplitOptions.TrimEntries).Contains("server", StringComparer.Ordinal);

    /// <summary>
    /// The account token is sent to the server the admin picks, so only servers the account owns are offered: a
    /// server shared by another user would receive a token that is valid for the whole account.
    /// </summary>
    private static bool IsOwned(JsonElement resource) =>
        resource.TryGetProperty("owned", out var owned) && owned.ValueKind == JsonValueKind.True;

    public async Task SignOutAsync(string token, string clientId, CancellationToken ct = default)
    {
        // Without a token the request would carry no X-Plex-Token header at all: there is nothing to sign out.
        if (string.IsNullOrWhiteSpace(token))
            throw new PlexException("plex.tv DELETE api/v2/users/signout failed: no token to sign out");
        // Any 2xx is success and the body is not read: the call is not in Plex's published API description, so
        // nothing about the answer is relied on. A 401 means plex.tv does not accept the token, which is the goal.
        await SendAsync(
            HttpMethod.Delete, "api/v2/users/signout", clientId, token, ct,
            read: static (_, _) => Task.FromResult(true),
            alsoAccepted: HttpStatusCode.Unauthorized).ConfigureAwait(false);
    }

    private Task<JsonDocument> SendAsync(
        HttpMethod method, string path, string clientId, string? token, CancellationToken ct,
        Func<string, PlexException>? notFound = null) =>
        SendAsync(
            method, path, clientId, token, ct,
            read: static async (response, ct) =>
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            },
            notFound);

    /// <summary>
    /// Sends one request and hands the response to <paramref name="read"/> when its status is a success or
    /// <paramref name="alsoAccepted"/>. Every other outcome is a <see cref="PlexException"/>.
    /// </summary>
    private async Task<T> SendAsync<T>(
        HttpMethod method, string path, string clientId, string? token, CancellationToken ct,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read,
        Func<string, PlexException>? notFound = null, HttpStatusCode? alsoAccepted = null)
    {
        var label =$"plex.tv {method.Method} {path.Split('?')[0]}";
        // Stored values may carry a space or a line break around them: only what is inside the value is checked.
        clientId = clientId.Trim();
        token = token?.Trim();
        if (!PlexHeaders.IsPrintableAscii(clientId) || (token is not null && !PlexHeaders.IsPrintableAscii(token)))
            throw new PlexException($"{label} failed: invalid client identifier or token");
        // The registered client already points at plex.tv; one built by hand may have no base address.
        using var request = new HttpRequestMessage(method, new Uri(_http.BaseAddress ?? BaseAddress, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-Plex-Product", Product);
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", clientId);
        if (!string.IsNullOrEmpty(token))
            request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode && response.StatusCode != alsoAccepted)
            {
                var status = (int)response.StatusCode;
                var message = $"{label} failed with HTTP {status.ToString(CultureInfo.InvariantCulture)}";
                throw response.StatusCode == HttpStatusCode.NotFound && notFound is not null
                    ? notFound(message)
                    : new PlexException(message, kind: PlexException.KindOf(status), statusCode: status);
            }
            return await read(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new PlexException($"{label} failed ({ex.GetType().Name})", ex, PlexFailureKind.NoAnswer);
        }
        catch (JsonException ex)
        {
            throw new PlexException($"{label} returned invalid JSON", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PlexException($"{label} timed out", ex, PlexFailureKind.NoAnswer);
        }
    }
}
