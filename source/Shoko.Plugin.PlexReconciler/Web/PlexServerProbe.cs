using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>Checks that a Plex server answers at an address before that address is saved.</summary>
public interface IPlexServerProbe
{
    /// <summary>Asks the server at <paramref name="baseUrl"/> for its libraries with the stored token.</summary>
    /// <exception cref="PlexException">The server did not answer, or did not accept the request.</exception>
    Task ProbeAsync(string baseUrl, CancellationToken ct = default);
}

/// <summary>
/// The probe over <see cref="PlexClient"/>: the same HTTP client, headers and error handling a run uses, pointed at
/// the candidate address instead of the saved one.
/// </summary>
public sealed class PlexServerProbe(IHttpClientFactory http, IReconcileSettings settings) : IPlexServerProbe
{
    /// <summary>Shorter than a run's read timeout: the admin is waiting on the page.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task ProbeAsync(string baseUrl, CancellationToken ct = default)
    {
        var config = settings.Current;
        var connection = new PlexConnection(baseUrl, config.PlexToken, config.PlexClientIdentifier);
        var client = new PlexClient(http, () => connection, readTimeout: Timeout);
        await client.GetSectionsAsync(ct).ConfigureAwait(false);
    }
}
