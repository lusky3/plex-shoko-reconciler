using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// When the positions saved in Shoko changed, as far as the plugin saw it (<c>specs/resume-position.md</c>, W-2):
/// Shoko's own time also moves without a change of the position. For each user and file it keeps the last position that
/// counted as a change. Held in memory only, for at most <see cref="MaxEntries"/> files. Safe to use from any thread.
/// </summary>
public sealed class SeenShokoPositions
{
    public const int MaxEntries = 500;

    /// <param name="ChangedAt">Null when the position was not seen to change: a first sight or a save by the plugin.</param>
    /// <param name="Order">Higher for a later observation.</param>
    private sealed record Entry(long PositionMs, DateTimeOffset? ChangedAt, long Order);

    private readonly Lock _gate = new();
    private readonly Dictionary<(int UserId, int VideoId), Entry> _entries = [];
    private long _order;

    /// <summary>Takes in a save that Shoko reported. True when the owner's position may need copying.</summary>
    /// <param name="own">Whether the plugin itself saved it.</param>
    public bool Observe(int userId, int videoId, long positionMs, DateTimeOffset at, bool own)
    {
        var key = (userId, videoId);
        lock (_gate)
        {
            var order = ++_order;
            if (!_entries.TryGetValue(key, out var kept))
            {
                if (_entries.Count >= MaxEntries)
                    _entries.Remove(_entries.MinBy(e => e.Value.Order).Key);
                _entries[key] = new Entry(positionMs, null, order);
                // Without a position there is nothing to copy, so an import of watch data queues nothing.
                return !own && PositionPlanner.OrNone(positionMs) > 0;
            }
            if (own)
            {
                _entries[key] = new Entry(positionMs, null, order);
                return false;
            }
            // Compared with the last change and not with the last save, so that small steps add up.
            if (PositionPlanner.Same(kept.PositionMs, positionMs))
            {
                _entries[key] = kept with { Order = order };
                return false;
            }
            _entries[key] = new Entry(positionMs, at, order);
            return true;
        }
    }

    /// <summary>When the file's position became this one, or null when the plugin did not see that.</summary>
    public DateTimeOffset? ChangedAt(int userId, int videoId, long positionMs)
    {
        lock (_gate)
        {
            return _entries.TryGetValue((userId, videoId), out var kept) && PositionPlanner.Same(kept.PositionMs, positionMs)
                ? kept.ChangedAt
                : null;
        }
    }
}
