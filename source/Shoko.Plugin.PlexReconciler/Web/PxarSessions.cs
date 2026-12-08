using System.Buffers.Text;
using System.Security.Cryptography;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The admin sessions behind the <c>pxar_session</c> cookie. Shoko authenticates by API key only, and a browser sends
/// no key when it loads the plugin page into an iframe, so an admin who proved the key once (see
/// <see cref="PxarSessionEndpoints"/>) holds one of these instead. Sessions live in memory: a restart ends them all and
/// the bootstrap page signs in again by itself.
/// </summary>
public sealed class PxarSessions(TimeProvider time)
{
    /// <summary>A session unused this long is forgotten.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(60);

    /// <summary>The longest a session lives, however busy.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    /// <summary>Sessions kept at once; past it the oldest go first.</summary>
    public const int MaxSessions = 64;

    private const int TokenBytes = 32;

    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    private sealed class Session(DateTimeOffset created)
    {
        public DateTimeOffset Created { get; } = created;
        public DateTimeOffset LastUsed { get; set; } = created;
    }

    /// <summary>Starts a session and returns its token: 256 random bits, URL-safe.</summary>
    public string Create()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Purge(now);
            while (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.MinBy(s => s.Value.Created).Key;
                _sessions.Remove(oldest);
            }
            _sessions[token] = new Session(now);
        }
        return token;
    }

    /// <summary>True for a live session, which this use keeps alive; an expired one is forgotten.</summary>
    public bool IsValid(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(token, out var session))
                return false;
            var now = time.GetUtcNow();
            if (Expired(session, now))
            {
                _sessions.Remove(token);
                return false;
            }
            session.LastUsed = now;
            return true;
        }
    }

    private void Purge(DateTimeOffset now)
    {
        foreach (var token in _sessions.Where(s => Expired(s.Value, now)).Select(s => s.Key).ToList())
            _sessions.Remove(token);
    }

    private static bool Expired(Session session, DateTimeOffset now) =>
        now - session.LastUsed >= IdleTimeout || now - session.Created >= MaxAge;
}
