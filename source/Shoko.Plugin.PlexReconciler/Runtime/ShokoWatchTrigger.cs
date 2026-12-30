using Microsoft.Extensions.Logging;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// "Run when Shoko marks a file watched" (<c>specs/shoko-watch-trigger.md</c>). Shoko raises <c>VideoUserDataSaved</c>
/// before its MyList job has told AniDB, so a run queued by the event reads a MyList without the watch. This class takes
/// in the event (quick, in memory, never throws), remembers the new watch, and later checks Shoko's MyList cache until
/// it shows the file as watched. Only then does it queue one full apply run. It never causes AniDB traffic: the cache
/// is read in <see cref="IMyListCache"/> without a fetch mode that reaches AniDB. State is in memory only. Safe to use
/// from any thread.
/// </summary>
public sealed class ShokoWatchTrigger(
    IReconcileSettings settings,
    IShokoSnapshotReader videos,
    IMyListCache cache,
    Action queueRun,
    TimeProvider time,
    ILogger<ShokoWatchTrigger>? logger = null,
    TimeZoneInfo? serverZone = null)
{
    /// <summary>When the MyList is checked, counted from the save. The last check is the last chance.</summary>
    public static IReadOnlyList<TimeSpan> CheckOffsets { get; } =
        [TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    /// <summary>Most files that wait for the MyList at once.</summary>
    public const int MaxWaiting = 500;

    /// <summary>Most (user, file) pairs whose last date and count are remembered.</summary>
    public const int MaxRemembered = 10_000;

    /// <summary>How far from now <c>LastPlayedAt</c> may be for a first sight of a playback save to count.</summary>
    internal static readonly TimeSpan AboutNow = TimeSpan.FromMinutes(5);

    /// <summary>A burst of imports runs this long after its last import.</summary>
    internal static readonly TimeSpan ImportQuiet = TimeSpan.FromSeconds(15);

    /// <summary>A burst of imports runs at the latest this long after its first import.</summary>
    internal static readonly TimeSpan ImportCap = TimeSpan.FromMinutes(5);

    /// <summary>The fallback run after the waiting limit was hit comes this long after the first watch that did not fit.</summary>
    internal static readonly TimeSpan OverflowDelay = TimeSpan.FromMinutes(5);

    private readonly TimeZoneInfo _zone = serverZone ?? TimeZoneInfo.Local;
    private readonly Lock _gate = new();
    private readonly Dictionary<(int UserId, int VideoId), Seen> _seen = [];
    private readonly LinkedList<(int UserId, int VideoId)> _recent = new();
    private readonly Dictionary<int, Pending> _waiting = [];
    private DateTimeOffset? _importFirst;
    private DateTimeOffset? _importLast;
    private DateTimeOffset? _overflowDue;

    private readonly record struct Seen(DateTimeOffset? LastPlayedAt, int PlaybackCount, LinkedListNode<(int UserId, int VideoId)> Node);

    private sealed record Pending(DateTimeOffset SavedAt, int Attempt);

    /// <summary>How many files wait for the MyList.</summary>
    public int Waiting
    {
        get
        {
            lock (_gate)
                return _waiting.Count;
        }
    }

    /// <summary>How many (user, file) pairs are remembered.</summary>
    public int Remembered
    {
        get
        {
            lock (_gate)
                return _seen.Count;
        }
    }

    /// <summary>The earliest time something is due; <c>null</c> when nothing waits.</summary>
    public DateTimeOffset? NextDueAt
    {
        get
        {
            lock (_gate)
            {
                DateTimeOffset? next = null;
                foreach (var waiting in _waiting.Values)
                    next = Earlier(next, DueOf(waiting));
                if (_importLast is { } last && _importFirst is { } first)
                    next = Earlier(next, Min(last + ImportQuiet, first + ImportCap));
                return Earlier(next, _overflowDue);
            }
        }
    }

    private static DateTimeOffset DueOf(Pending waiting) => waiting.SavedAt + CheckOffsets[waiting.Attempt];

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : Min(a.Value, b.Value);

    /// <summary>Drops everything that is remembered or waits.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _seen.Clear();
            _recent.Clear();
            _waiting.Clear();
            _importFirst = _importLast = _overflowDue = null;
        }
    }

    /// <summary>
    /// A video saved in Shoko. Runs inside Shoko's own save: it looks only at memory, never reads the MyList and never throws.
    /// </summary>
    /// <param name="isOwnWrite">Whether the plugin itself is saving that video (by Shoko's file id).</param>
    public void OnSaved(VideoUserDataSavedEventArgs e, Func<int, bool> isOwnWrite)
    {
        try
        {
            if (!Enabled())
            {
                Clear();
                return;
            }
            if (!e.User.IsAnidbUser)
                return;
            var data = e.UserData;
            var (userId, videoId) = (e.User.LocalID, e.Video.LocalID);
            var (watched, playedAt, count) = (data.IsWatched, data.LastPlayedAt, data.PlaybackCount);
            var now = time.GetUtcNow();
            lock (_gate)
            {
                var isNew = Observe((userId, videoId), playedAt, count, e.Reason, now);
                if (!isNew || !watched || isOwnWrite(videoId))
                    return;
                if (IsFromAniDb(e))
                {
                    _importFirst ??= now;
                    _importLast = now;
                }
                else if (_waiting.ContainsKey(videoId))
                {
                    // keeps its schedule
                }
                else if (_waiting.Count >= MaxWaiting)
                {
                    _overflowDue ??= now + OverflowDelay;
                }
                else
                {
                    _waiting[videoId] = new Pending(now, 0);
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning("A watch saved in Shoko could not be taken in ({Error})", PositionErrors.TextOf(ex));
        }
    }

    /// <summary>Takes in the date and count of a save; true when they are a new watch (<c>specs</c> criteria 6 and 7).</summary>
    private bool Observe((int UserId, int VideoId) key, DateTime? playedAt, int count, VideoUserDataSaveReason reason, DateTimeOffset now)
    {
        var known = _seen.TryGetValue(key, out var kept);
        // The same instant is the same watch whatever the kind of the DateTime Shoko handed out.
        DateTimeOffset? instant = playedAt is { } stamp ? ShokoTime.FromServerLocal(stamp, _zone) : null;
        bool isNew;
        if (known)
            isNew = kept.LastPlayedAt != instant || kept.PlaybackCount != count;
        else if (reason is VideoUserDataSaveReason.PlaybackStart or VideoUserDataSaveReason.PlaybackPause
            or VideoUserDataSaveReason.PlaybackResume or VideoUserDataSaveReason.PlaybackProgress)
            isNew = playedAt is { } at && (ShokoTime.FromServerLocal(at, _zone) - now).Duration() <= AboutNow;
        else
            isNew = true;
        LinkedListNode<(int UserId, int VideoId)> node;
        if (known)
        {
            node = kept.Node;
            _recent.Remove(node);
        }
        else
        {
            if (_seen.Count >= MaxRemembered && _recent.First is { } oldest)
            {
                _recent.RemoveFirst();
                _seen.Remove(oldest.Value);
            }
            node = new LinkedListNode<(int UserId, int VideoId)>(key);
        }
        _recent.AddLast(node);
        _seen[key] = new Seen(instant, count, node);
        return isNew;
    }

    /// <summary>
    /// Takes the files that are due: reads Shoko's MyList cache once for all of them, and queues one run when any of
    /// them (or a burst of imports, or the fallback of a full list) is ready. Never throws, except for cancellation.
    /// </summary>
    public async Task CheckDueAsync(CancellationToken ct)
    {
        if (!Enabled())
        {
            Clear();
            return;
        }
        var now = time.GetUtcNow();
        List<(int VideoId, Pending Entry)> due;
        var run = false;
        lock (_gate)
        {
            due = _waiting.Where(w => DueOf(w.Value) <= now).Select(w => (w.Key, w.Value)).ToList();
            if (_importLast is { } last && _importFirst is { } first && now >= Min(last + ImportQuiet, first + ImportCap))
            {
                _importFirst = _importLast = null;
                run = true;
            }
            if (_overflowDue is { } overflow && now >= overflow)
            {
                _overflowDue = null;
                run = true;
            }
        }
        if (due.Count > 0)
            run |= await CheckAsync(due, now, ct).ConfigureAwait(false);
        if (run && Enabled())
            queueRun();
    }

    private async Task<bool> CheckAsync(List<(int VideoId, Pending Entry)> due, DateTimeOffset now, CancellationToken ct)
    {
        MyListIndex? index = null;
        try
        {
            index = await cache.ReadCachedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug("Shoko's MyList cache could not be read to check a watch ({Error})", PositionErrors.TextOf(ex));
        }
        var resolved = false;
        foreach (var (videoId, entry) in due)
        {
            if (IsWatchedOnMyList(videoId, index))
            {
                resolved |= Remove(videoId, entry);
            }
            else if (NextAttempt(entry, now) is not { } next)
            {
                Remove(videoId, entry);
                logger?.LogInformation(
                    "Shoko file {File} was watched, but Shoko's MyList did not show it within {Hours} hour(s), so no run was queued for it",
                    videoId, (int)CheckOffsets[^1].TotalHours);
            }
            else
            {
                lock (_gate)
                {
                    if (_waiting.TryGetValue(videoId, out var current) && current == entry)
                        _waiting[videoId] = entry with { Attempt = next };
                }
            }
        }
        return resolved;
    }

    /// <summary>The first check after now, so a pass after a long pause does not read the cache once per missed check.</summary>
    private static int? NextAttempt(Pending entry, DateTimeOffset now)
    {
        for (var attempt = entry.Attempt + 1; attempt < CheckOffsets.Count; attempt++)
        {
            if (entry.SavedAt + CheckOffsets[attempt] > now)
                return attempt;
        }
        return null;
    }

    /// <summary>
    /// An import from AniDB itself: Shoko does not send it back to AniDB, and the MyList shows it already. An import from
    /// another source is sent to AniDB like any other watch, so it waits.
    /// </summary>
    private static bool IsFromAniDb(VideoUserDataSavedEventArgs e) =>
        e.IsImport && string.Equals(e.ImportSource, "AniDB", StringComparison.OrdinalIgnoreCase);

    private bool Remove(int videoId, Pending entry)
    {
        lock (_gate)
        {
            return _waiting.TryGetValue(videoId, out var current) && current == entry && _waiting.Remove(videoId);
        }
    }

    /// <summary>
    /// By AniDB file id for a file that is not linked by hand; by episode for a manually linked file and for one without
    /// a file id. A file Shoko no longer has, or a failed read, is not watched.
    /// </summary>
    private bool IsWatchedOnMyList(int videoId, MyListIndex? index)
    {
        if (index is null)
            return false;
        try
        {
            if (videos.GetVideo(videoId) is not { } video)
                return false;
            if (video.AniDBFileId is { } fid && !video.ManualLink)
                return index.FidWatched(fid);
            return video.EpisodeIds.Any(index.WatchedEids.Contains);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug("Shoko file {File} could not be looked up to check a watch ({Error})", videoId, PositionErrors.TextOf(ex));
            return false;
        }
    }

    /// <summary>This runs inside Shoko's own save, which must not fail because the plugin settings cannot be loaded.</summary>
    private bool Enabled()
    {
        try
        {
            return settings.Current.EnableR1EventTrigger;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
