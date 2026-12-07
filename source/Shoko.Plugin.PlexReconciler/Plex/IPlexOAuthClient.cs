namespace Shoko.Plugin.PlexReconciler.Plex;

/// <summary>A started plex.tv PIN: the user opens <paramref name="AuthUrl"/> and approves <paramref name="Code"/>.</summary>
public sealed record PlexPin(long PinId, string Code, string AuthUrl);

/// <summary>One address a Plex server answers on.</summary>
public sealed record PlexServerConnection(string Uri, bool Local);

/// <summary>A Plex Media Server the linked account can reach.</summary>
public sealed record PlexServer(string Name, IReadOnlyList<PlexServerConnection> Connections);

/// <summary>plex.tv account linking (the PIN flow of SPEC section 6).</summary>
public interface IPlexOAuthClient
{
    Task<PlexPin> StartPinAsync(string clientId, CancellationToken ct = default);

    /// <summary>The auth token once the user approved the PIN; <c>null</c> while it is still pending.</summary>
    Task<string?> PollPinAsync(long pinId, string clientId, CancellationToken ct = default);

    /// <summary>The Plex Media Servers the account owns. Servers shared by other accounts are left out.</summary>
    Task<IReadOnlyList<PlexServer>> GetResourcesAsync(string token, string clientId, CancellationToken ct = default);
}
