using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>A plex.tv PIN this server started and is waiting on.</summary>
/// <param name="CreatedAt">When the PIN was started.</param>
/// <param name="ExpiresAt">When it stops being pending: plex.tv's expiry, at most <see cref="PlexLinkService.PinLifetime"/> away.</param>
public sealed record PendingPlexLink(long PinId, string Code, string AuthUrl, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>What <see cref="PlexLinkService.CompleteAsync"/> found.</summary>
public enum PlexLinkState
{
    /// <summary>The PIN is the pending one and the user has not approved it yet.</summary>
    Pending,

    /// <summary>The PIN was approved and its token is stored.</summary>
    Linked,

    /// <summary>The PIN is not the one this server is waiting on (never started here, replaced or unlinked).</summary>
    UnknownPin,

    /// <summary>The PIN was the pending one and ran out of time, here or on plex.tv. A new one has to be started.</summary>
    Expired,
}

/// <summary>What happened at plex.tv to a token that was removed here.</summary>
public enum PlexSignOut
{
    /// <summary>No token was stored, so there was nothing to sign out.</summary>
    NothingStored,

    /// <summary>plex.tv signed the token out, or already refused it.</summary>
    SignedOut,

    /// <summary>plex.tv could not be asked or refused: the token may still work until its device is removed by hand.</summary>
    Failed,
}

/// <summary>
/// The Plex account link (SPEC section 6): one pending PIN at a time, kept on the server. Only that PIN can be
/// completed, so a caller cannot make the server store the token of a PIN somebody else created and approved.
/// A token the link no longer wants is also signed out at plex.tv, after the local change and without failing it.
/// A singleton shared by the JSON routes and the admin pages; safe to call from any thread.
/// </summary>
public sealed class PlexLinkService(
    IReconcileSettings settings, IPlexOAuthClient oauth, TimeProvider clock, ILogger<PlexLinkService>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>How long a started PIN stays pending here: long enough for an admin to approve it on plex.tv.</summary>
    public static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private PendingPlexLink? _pending;

    /// <summary>The client identifier <see cref="_pending"/> was started with: plex.tv ties the PIN to it.</summary>
    private string _pendingClientId = "";
    private long? _linkedPinId;
    private long? _expiredPinId;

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
        if (_pending is { } pending && clock.GetUtcNow() > pending.ExpiresAt)
            Expire(pending.PinId);
        return _pending;
    }

    /// <summary>Call with <see cref="_gate"/> held.</summary>
    private void Expire(long pinId)
    {
        _pending = null;
        _expiredPinId = pinId;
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
        var clientId = EnsureClientIdentifier();
        var pin = await oauth.StartPinAsync(clientId, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var pending = new PendingPlexLink(pin.PinId, pin.Code, pin.AuthUrl, now, Deadline(pin, now));
        lock (_gate)
        {
            _pending = pending;
            _pendingClientId = clientId;
            _linkedPinId = null;
            _expiredPinId = null;
        }
        return pending;
    }

    /// <summary>
    /// The earlier of plex.tv's expiry and <see cref="PinLifetime"/> from now. plex.tv's duration is used when it
    /// gave one: its absolute time is read against this machine's clock, which may be wrong, so it only counts when
    /// there is no duration.
    /// </summary>
    private static DateTimeOffset Deadline(PlexPin pin, DateTimeOffset now)
    {
        var cap = now + PinLifetime;
        var fromPlex = pin.ExpiresIn is { } span ? now + span : pin.ExpiresAt;
        return fromPlex is { } at && at < cap ? at : cap;
    }

    /// <summary>
    /// Asks plex.tv whether the pending PIN was approved and, if so, stores its token and clears the PIN. When a
    /// different token was stored, the saved server address is cleared with it. A
    /// <paramref name="pinId"/> other than the pending one is refused without calling plex.tv. Asking again for the
    /// PIN that was just linked reports <see cref="PlexLinkState.Linked"/>. A pending PIN that ran out of time, here
    /// or on plex.tv, is forgotten and reports <see cref="PlexLinkState.Expired"/>.
    /// </summary>
    /// <exception cref="PlexException">plex.tv could not be reached; the PIN stays pending.</exception>
    public async Task<PlexLinkState> CompleteAsync(long pinId, CancellationToken ct = default)
    {
        string clientId;
        lock (_gate)
        {
            if (_linkedPinId == pinId)
                return PlexLinkState.Linked;
            if (Live()?.PinId != pinId)
                return _expiredPinId == pinId ? PlexLinkState.Expired : PlexLinkState.UnknownPin;
            // Not the stored identifier: it may have changed since the PIN was started.
            clientId = _pendingClientId;
        }

        string? token;
        try
        {
            token = await oauth.PollPinAsync(pinId, clientId, ct).ConfigureAwait(false);
        }
        catch (PlexPinExpiredException)
        {
            lock (_gate)
            {
                if (_pending?.PinId != pinId)
                    return PlexLinkState.UnknownPin;
                Expire(pinId);
                return PlexLinkState.Expired;
            }
        }
        if (string.IsNullOrEmpty(token))
            return PlexLinkState.Pending;

        // The token this completion leaves without a use, if any. It is signed out after the lock is released.
        string unwanted;
        PlexLinkState state;
        lock (_gate)
        {
            if (_linkedPinId == pinId)
                return PlexLinkState.Linked;
            if (_pending?.PinId != pinId)
            {
                // The link was restarted or removed while plex.tv answered: that token is no longer wanted. It is
                // a working account token all the same, so it is signed out, unless it is the one in use: a second
                // completion of a PIN that was linked just before a new link was started carries the stored token.
                unwanted = string.Equals(settings.Current.PlexToken, token, StringComparison.Ordinal) ? "" : token;
                state = PlexLinkState.UnknownPin;
            }
            else
            {
                var replaced = "";
                settings.Update(c =>
                {
                    // The saved address belongs to the account that was linked before: another account's token must
                    // not be sent to it. A first link keeps an address typed in the settings.
                    if (!string.IsNullOrEmpty(c.PlexToken) && !string.Equals(c.PlexToken, token, StringComparison.Ordinal))
                    {
                        replaced = c.PlexToken;
                        c.PlexUrl = "";
                    }
                    c.PlexToken = token;
                });
                _pending = null;
                _linkedPinId = pinId;
                unwanted = replaced;
                state = PlexLinkState.Linked;
            }
        }
        await SignOutAsync(unwanted, clientId).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// Signs a token that was just removed here out at plex.tv, so a copy of it stops working. Best effort: it never
    /// throws, and a failure is logged by its type alone, because the text of a failure may quote the request. Call
    /// it without <see cref="_gate"/> held: it waits for plex.tv. The caller's cancellation is not passed on. The
    /// local change is already saved, and a browser that went away must not leave the token working; the plex.tv
    /// client's own timeout ends the wait.
    /// </summary>
    private async Task<PlexSignOut> SignOutAsync(string token, string clientId)
    {
        if (string.IsNullOrWhiteSpace(token))
            return PlexSignOut.NothingStored;
        try
        {
            await oauth.SignOutAsync(token, clientId, CancellationToken.None).ConfigureAwait(false);
            return PlexSignOut.SignedOut;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "The removed Plex token could not be signed out at plex.tv ({Type}). Remove the \"{Product}\" device in the Plex account's authorised devices.",
                ex.GetType().Name, PlexOAuthClient.Product);
            return PlexSignOut.Failed;
        }
    }

    /// <summary>
    /// What <see cref="CompleteAsync"/> would find for <paramref name="pinId"/> without asking plex.tv and without
    /// storing anything: an approval that has not been completed yet still reads as <see cref="PlexLinkState.Pending"/>.
    /// </summary>
    public PlexLinkState Peek(long pinId)
    {
        lock (_gate)
        {
            if (_linkedPinId == pinId)
                return PlexLinkState.Linked;
            if (Live()?.PinId == pinId)
                return PlexLinkState.Pending;
            return _expiredPinId == pinId ? PlexLinkState.Expired : PlexLinkState.UnknownPin;
        }
    }

    /// <summary>
    /// Removes the stored Plex token and the server address that belongs to it, and forgets any pending PIN. The
    /// library choices are kept. The removed token is then signed out at plex.tv; the result says how that went, and
    /// the unlink stands either way.
    /// </summary>
    /// <exception cref="Exception">The settings could not be saved: nothing has changed and plex.tv was not called.</exception>
    public async Task<PlexSignOut> UnlinkAsync()
    {
        var removed = "";
        var clientId = "";
        lock (_gate)
        {
            // Save first: if the save throws, nothing has changed, the pending PIN included.
            settings.Update(c =>
            {
                removed = c.PlexToken;
                clientId = c.PlexClientIdentifier;
                c.PlexToken = "";
                c.PlexUrl = "";
            });
            _pending = null;
            _linkedPinId = null;
            _expiredPinId = null;
        }
        return await SignOutAsync(removed, clientId).ConfigureAwait(false);
    }
}
