namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>Lookups over the AniDB MyList snapshot (Shoko's MyList cache).</summary>
public sealed class MyListIndex
{
    private readonly HashSet<int> _watchedFids = [];
    private readonly HashSet<int> _watchedEids = [];
    private readonly HashSet<int> _undatedEids = [];
    private readonly HashSet<int> _allFids = [];
    private readonly Dictionary<int, List<DateTimeOffset>> _views = [];
    private readonly Dictionary<int, HashSet<int>> _fidEids = [];
    private readonly Dictionary<int, MyListFileState> _fileStates = [];
    private readonly HashSet<ulong> _mylistIds = [];

    public MyListIndex(IEnumerable<MyListSnapshotEntry> entries)
    {
        foreach (var entry in entries)
        {
            RowCount++;
            if (entry.MylistId is { } mylistId and not 0)
                _mylistIds.Add(mylistId);
            if (entry.Fid is { } fid and not 0)
            {
                _allFids.Add(fid);
                _fileStates[fid] = MergeState(_fileStates.GetValueOrDefault(fid), entry);
                if (entry.Eid is { } linked)
                    GetOrAdd(_fidEids, fid).Add(linked);
            }
            if (!entry.IsViewed && entry.ViewedAt is null)
                continue;
            if (entry.Fid is { } watchedFid and not 0)
                _watchedFids.Add(watchedFid);
            if (entry.Eid is { } eid)
            {
                _watchedEids.Add(eid);
                if (entry.ViewedAt is { } viewedAt)
                    GetOrAdd(_views, eid).Add(viewedAt);
                else
                    _undatedEids.Add(eid);
            }
        }
    }

    /// <summary>How many MyList rows the index was built from.</summary>
    public int RowCount { get; }

    /// <summary>How many distinct MyList ids those rows had (rows without an id are not counted).</summary>
    public int MylistIdCount => _mylistIds.Count;

    private static TValue GetOrAdd<TValue>(Dictionary<int, TValue> map, int key) where TValue : new()
    {
        if (!map.TryGetValue(key, out var value))
            map[key] = value = new TValue();
        return value;
    }

    private static MyListFileState MergeState(MyListFileState? current, MyListSnapshotEntry entry)
    {
        if (current is null)
            return new MyListFileState(entry.State, entry.ViewedAt, entry.AnimeId);
        var latest = (current.ViewedAt, entry.ViewedAt) switch
        {
            (null, var b) => b,
            (var a, null) => a,
            var (a, b) => a > b ? a : b,
        };
        return new MyListFileState(current.State, latest, current.AnimeId is null or 0 ? entry.AnimeId : current.AnimeId);
    }

    public bool HasFid(int? fid) => fid is { } f and not 0 && _allFids.Contains(f);

    public bool FidWatched(int? fid) => fid is { } f and not 0 && _watchedFids.Contains(f);

    /// <summary>
    /// Episodes AniDB links this file to (every snapshot entry for the fid with an EpisodeID), or null when the
    /// snapshot links it to none.
    /// </summary>
    internal IReadOnlySet<int>? EidsForFid(int? fid) =>
        fid is { } f and not 0 && _fidEids.TryGetValue(f, out var eids) ? eids : null;

    /// <summary>State, latest view date and anime id of a file in the snapshot (for reports), or null.</summary>
    public MyListFileState? FileState(int? fid) => fid is { } f and not 0 ? _fileStates.GetValueOrDefault(f) : null;

    /// <summary>Episodes with at least one watched entry, dated or not.</summary>
    internal IReadOnlySet<int> WatchedEids => _watchedEids;

    /// <summary>Any watched entry of the episode lacks a view date, whether or not another entry has one.</summary>
    internal bool HasUndatedWatch(int eid) => _undatedEids.Contains(eid);

    /// <summary>The latest dated watch of the episode, or null when it has none.</summary>
    internal DateTimeOffset? MaxWatchForEpisode(int eid)
    {
        if (!_views.TryGetValue(eid, out var dates) || dates.Count == 0)
            return null;
        var max = dates[0];
        for (var i = 1; i < dates.Count; i++)
        {
            if (dates[i] > max)
                max = dates[i];
        }
        return max;
    }

}

/// <summary>Whether the MyList snapshot is recent enough to drive R2/R3 writes.</summary>
public static class SnapshotFreshness
{
    /// <summary>Tolerated clock skew between the Shoko host and the reconciler's clock.</summary>
    public static readonly TimeSpan FutureSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Fresh = not older than <paramref name="maxAge"/> and not (beyond skew) in the future: a bogus future
    /// timestamp must not pass as fresh forever.
    /// </summary>
    public static bool IsFresh(TimeSpan age, TimeSpan maxAge) => -FutureSkew <= age && age < maxAge;
}
