using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>A plex.tv PIN this server started and is waiting on.</summary>
/// <param name="CreatedAt">When the PIN was started.</param>
public sealed record PendingPlexLink(long PinId, string Code, string AuthUrl, DateTimeOffset CreatedAt);

/// <summary>What <see cref="PlexLinkService.CompleteAsync"/> found.</summary>
public enum PlexLinkState
{
    /// <summary>The PIN is the pending one and the user has not approved it yet.</summary>
    Pending,

    /// <summary>The PIN was approved and its token is stored.</summary>
    Linked,

    /// <summary>The PIN is not the one this server is waiting on (never started here, replaced, expired or unlinked).</summary>
    UnknownPin,
}

/// <summary>
/// The Plex account link (SPEC section 6): one pending PIN at a time, kept on the server. Only that PIN can be
/// completed, so a caller cannot make the server store the token of a PIN somebody else created and approved.
/// A singleton shared by the JSON routes and the admin pages; safe to call from any thread.
/// </summary>
public sealed class PlexLinkService(IReconcileSettings settings, IPlexOAuthClient oauth, TimeProvider clock)
{
    /// <summary>How long a started PIN stays pending here: long enough for an admin to approve it on plex.tv.</summary>
    public static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private PendingPlexLink? _pending;
    private long? _linkedPinId;

    /// <summary>True when a Plex token is stored.</summary>
    public bool IsLinked => !string.IsNullOrEmpty(settings.Current.PlexToken);

    /// <summary>The PIN waiting for approval, or <c>null</c> when there is none or it has expired.</summary>
    public PendingPlexLink? Pending
    {
        get
        {
            lock (_gate)
                return Live();
        }
    }

    /// <summary>Call with <see cref="_gate"/> held.</summary>
    private PendingPlexLink? Live()
    {
        if (_pending is { } pending && clock.GetUtcNow() - pending.CreatedAt > PinLifetime)
            _pending = null;
        return _pending;
    }

    /// <summary>The stored client identifier; a missing one is generated and saved first.</summary>
    public string EnsureClientIdentifier()
    {
        if (string.IsNullOrWhiteSpace(settings.Current.PlexClientIdentifier))
            settings.Update(c =>
            {
                if (string.IsNullOrWhiteSpace(c.PlexClientIdentifier))
                    c.PlexClientIdentifier = Guid.NewGuid().ToString("D");
            });
        return settings.Current.PlexClientIdentifier;
    }

    /// <summary>Starts a PIN on plex.tv and makes it the pending one, replacing any earlier PIN.</summary>
    /// <exception cref="PlexException">plex.tv could not be reached; the earlier pending PIN is kept.</exception>
    public async Task<PendingPlexLink> StartAsync(CancellationToken ct = default)
    {
        var pin = await oauth.StartPinAsync(EnsureClientIdentifier(), ct).ConfigureAwait(false);
        var pending = new PendingPlexLink(pin.PinId, pin.Code, pin.AuthUrl, clock.GetUtcNow());
        lock (_gate)
        {
            _pending = pending;
            _linkedPinId = null;
        }
        return pending;
    }

    /// <summary>
    /// Asks plex.tv whether the pending PIN was approved and, if so, stores its token and clears the PIN. A
    /// <paramref name="pinId"/> other than the pending one is refused without calling plex.tv. Asking again for the
    /// PIN that was just linked reports <see cref="PlexLinkState.Linked"/>.
    /// </summary>
    /// <exception cref="PlexException">plex.tv could not be reached; the PIN stays pending.</exception>
    public async Task<PlexLinkState> CompleteAsync(long pinId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_linkedPinId == pinId)
                return PlexLinkState.Linked;
            if (Live()?.PinId != pinId)
                return PlexLinkState.UnknownPin;
        }

        var token = await oauth.PollPinAsync(pinId, settings.Current.PlexClientIdentifier, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token))
            return PlexLinkState.Pending;

        lock (_gate)
        {
            if (_linkedPinId == pinId)
                return PlexLinkState.Linked;
            // The link was restarted or removed while plex.tv answered: that token is no longer wanted.
            if (_pending?.PinId != pinId)
                return PlexLinkState.UnknownPin;
            settings.Update(c => c.PlexToken = token);
            _pending = null;
            _linkedPinId = pinId;
            return PlexLinkState.Linked;
        }
    }

    /// <summary>Removes the stored Plex token and forgets any pending PIN.</summary>
    public void Unlink()
    {
        lock (_gate)
        {
            _pending = null;
            _linkedPinId = null;
            settings.Update(c => c.PlexToken = "");
        }
    }
}
