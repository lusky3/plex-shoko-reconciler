using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>Constant-time shared-secret check for the webhook and trigger routes.</summary>
public static class TokenGuard
{
    /// <summary>Query parameter that carries the secret. Plex webhooks can only send it this way.</summary>
    public const string QueryName = "token";

    /// <summary>Header that carries the secret. Preferred where the caller can set headers: it stays out of URL logs.</summary>
    public const string HeaderName = "X-Pxar-Token";

    /// <summary>
    /// True when <paramref name="provided"/> equals <paramref name="expected"/>. Both sides are hashed first so the
    /// comparison always runs over equal-length buffers: neither content nor length leaks through timing. An
    /// <paramref name="expected"/> that is empty or only whitespace (no secret configured) never matches.
    /// </summary>
    public static bool Matches(string? expected, string? provided)
    {
        if (!IsSet(expected) || provided is null)
            return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Whether <paramref name="secret"/> is a configured secret; blanks are what a cleared field leaves behind.</summary>
    public static bool IsSet([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? secret) => !string.IsNullOrWhiteSpace(secret);

    /// <summary>
    /// True when the request carries <paramref name="expected"/> as <c>?token=</c> or as the <c>X-Pxar-Token</c> header.
    /// A place that repeats the value is refused, and when both places are used both must match, so a wrong value
    /// can never ride along with a right one.
    /// </summary>
    public static bool Matches(string? expected, HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = request.Query[QueryName];
        var header = request.Headers[HeaderName];
        if (query.Count > 1 || header.Count > 1 || query.Count + header.Count == 0)
            return false;
        // Check every supplied place without short-circuiting.
        var queryOk = query.Count == 0 | Matches(expected, query.Count == 0 ? null : query[0]);
        var headerOk = header.Count == 0 | Matches(expected, header.Count == 0 ? null : header[0]);
        return queryOk & headerOk;
    }
}
