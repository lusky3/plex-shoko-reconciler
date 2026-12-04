using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Plex;

public sealed record PlexSection(int Key, string Title, string Type);

public sealed class PlexException(string message, Exception? inner = null) : Exception(message, inner);

public interface IPlexClient
{
    Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct = default);

    Task MarkPlayedAsync(string ratingKey, CancellationToken ct = default);
}
