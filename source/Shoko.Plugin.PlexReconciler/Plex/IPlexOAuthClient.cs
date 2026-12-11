namespace Shoko.Plugin.PlexReconciler.Plex;

/// <summary>A started plex.tv PIN: the user opens <paramref name="AuthUrl"/> and approves <paramref name="Code"/>.</summary>
public sealed record PlexPin(long PinId, string Code, string AuthUrl)
{
    /// <summary>When plex.tv says the PIN stops working; <c>null</c> when it did not say.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>How long plex.tv said the PIN works, counted from when it was started; <c>null</c> when it did not say.</summary>
    public TimeSpan? ExpiresIn { get; init; }
}

/// <summary>plex.tv no longer knows the PIN: it expired or was never approved in time. A new PIN is needed.</summary>
public sealed class PlexPinExpiredException(string message, Exception? inner = null)
    : PlexException(message, inner, statusCode: 404);

/// <summary>One address a Plex server answers on.</summary>
public sealed record PlexServerConnection(string Uri, bool Local)
{
    /// <summary>
    /// True when the address is plain <c>http</c>: the Plex token sent to it is not encrypted. Read from the scheme
    /// of <see cref="Uri"/>, so it cannot disagree with the address.
    /// </summary>
    public bool PlainHttp =>
        System.Uri.TryCreate(Uri, UriKind.Absolute, out var parsed) && parsed.Scheme == System.Uri.UriSchemeHttp;

    /// <summary>
    /// False for a plain <c>http</c> address outside the local network: the admin pages do not offer it and do not
    /// save it. It can still be typed into Shoko's settings.
    /// </summary>
    public bool CanBePicked => Local || !PlainHttp;
}

/// <summary>A Plex Media Server the linked account can reach.</summary>
public sealed record PlexServer(string Name, IReadOnlyList<PlexServerConnection> Connections);

/// <summary>plex.tv account linking (the PIN flow of SPEC section 6).</summary>
public interface IPlexOAuthClient
{
    Task<PlexPin> StartPinAsync(string clientId, CancellationToken ct = default);

    /// <summary>The auth token once the user approved the PIN; <c>null</c> while it is still pending.</summary>
    /// <exception cref="PlexPinExpiredException">plex.tv no longer knows the PIN.</exception>
    Task<string?> PollPinAsync(long pinId, string clientId, CancellationToken ct = default);

    /// <summary>The Plex Media Servers the account owns. Servers shared by other accounts are left out.</summary>
    Task<IReadOnlyList<PlexServer>> GetResourcesAsync(string token, string clientId, CancellationToken ct = default);

    /// <summary>
    /// Signs <paramref name="token"/> out at plex.tv, so it stops working everywhere. A token plex.tv already
    /// refuses counts as signed out. The token travels in a header, never in the address.
    /// </summary>
    /// <exception cref="PlexException">plex.tv could not be reached or refused the call; the token may still work.</exception>
    Task SignOutAsync(string token, string clientId, CancellationToken ct = default);
}
