using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Plex;

/// <summary>
/// The requests for resume positions, apart from <see cref="IPlexClient"/> because only position sync makes them.
/// A rating key must be 1 to 20 digits, else <see cref="ArgumentException"/>. A failed request is a
/// <see cref="PlexException"/>.
/// </summary>
public interface IPlexPositions
{
    /// <summary>One item as the listings give it, and with its credits marker; <c>null</c> when Plex does not have it.</summary>
    Task<PlexItem?> GetItemAsync(string ratingKey, CancellationToken ct = default);

    /// <summary>Whether the account's history holds a play of the item.</summary>
    /// <exception cref="PlexException">Also when Plex answers with another play, so that nothing is known.</exception>
    Task<bool> HasPlayOfAsync(string ratingKey, long accountId, CancellationToken ct = default);

    /// <summary>Whether anyone has the item open in a player right now, paused or not.</summary>
    Task<bool> IsPlayingAsync(string ratingKey, CancellationToken ct = default);

    /// <summary>
    /// The percentage at which the server counts a video as played; <c>null</c> when the server does not give one
    /// from 1 to 100.
    /// </summary>
    Task<int?> GetPlayedThresholdAsync(CancellationToken ct = default);

    /// <summary>Sets the owner's resume position, as a player that stopped there would.</summary>
    Task SavePositionAsync(string ratingKey, long positionMs, long durationMs, CancellationToken ct = default);
}
