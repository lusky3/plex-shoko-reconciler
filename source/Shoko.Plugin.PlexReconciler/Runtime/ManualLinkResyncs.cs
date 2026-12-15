namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Which manual links that Shoko already has watched had their AniDB generic entries synced lately. Such a SET
/// leaves no ledger row, so the planner plans it again on every run until the MyList shows the entries; without
/// this, the same links would be synced on every run and use the write budget of later writes each time. A file is
/// synced at most once per <see cref="Interval"/>, whatever the sync answered, unless Shoko was busy and nothing was tried. Held in memory only: after a restart
/// each file may be synced once more. Safe to use from any thread.
/// </summary>
internal sealed class ManualLinkResyncs(TimeProvider time)
{
    /// <summary>How long a file waits before its sync may run again: about as long as Shoko keeps its MyList cache.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly Lock _gate = new();
    private readonly Dictionary<int, DateTimeOffset> _triedAt = [];

    /// <summary>True when the file's sync may run now; the attempt is recorded. False when it ran within the interval.</summary>
    public bool TryBegin(int fileId)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            foreach (var expired in _triedAt.Where(e => now - e.Value >= Interval).Select(e => e.Key).ToList())
                _triedAt.Remove(expired);
            return _triedAt.TryAdd(fileId, now);
        }
    }

    /// <summary>Takes back a recorded attempt that tried nothing (Shoko was busy), so the next run may try again.</summary>
    public void Forget(int fileId)
    {
        lock (_gate)
            _triedAt.Remove(fileId);
    }
}
