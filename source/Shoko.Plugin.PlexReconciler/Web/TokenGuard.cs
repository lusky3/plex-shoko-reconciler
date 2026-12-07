using System.Security.Cryptography;
using System.Text;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>Constant-time shared-secret comparison for the <c>?token=</c> checks.</summary>
public static class TokenGuard
{
    /// <summary>
    /// True when <paramref name="provided"/> equals <paramref name="expected"/>. Both sides are hashed first so the
    /// comparison always runs over equal-length buffers: neither content nor length leaks through timing. An empty
    /// <paramref name="expected"/> (no secret configured) never matches.
    /// </summary>
    public static bool Matches(string? expected, string? provided)
    {
        if (string.IsNullOrEmpty(expected) || provided is null)
            return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
