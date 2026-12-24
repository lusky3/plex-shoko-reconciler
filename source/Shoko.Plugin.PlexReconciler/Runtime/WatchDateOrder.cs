using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Which watch dates of a run have to be written before which. The planner counts only plays after the last known
/// watch of an episode (R3). A later date of the same episode written first would become that watch, and the earlier
/// play would never be written. So a date waits for every earlier one of the same user (the owner, or that Shoko user)
/// that shares an AniDB episode with it.
/// </summary>
internal sealed class WatchDateOrder
{
    private readonly Func<ReconcileAction, bool> _alreadyWritten;
    private readonly Dictionary<(int? ShokoUser, int Eid), List<ReconcileAction>> _setsByEpisode = [];

    /// <summary>What became of each SET of this run so far, per Shoko user (<c>null</c>: the owner) and file.</summary>
    private readonly Dictionary<(int? ShokoUser, int? File), Outcome> _outcomes = [];

    /// <param name="planned">
    /// Everything the run planned, for every user, before its scope left anything out: a run for one episode has to
    /// wait for a play it does not cover.
    /// </param>
    /// <param name="alreadyWritten">Whether the ledger has the action as done. Nothing waits for it then.</param>
    public WatchDateOrder(IEnumerable<ReconcileAction> planned, Func<ReconcileAction, bool> alreadyWritten)
    {
        _alreadyWritten = alreadyWritten;
        Sets = [.. planned.Where(a => a.Kind == ActionKind.SetFileWatched).OrderBy(a => a.When)];
        foreach (var set in Sets)
        {
            foreach (var eid in set.Eids)
            {
                var key = (set.User?.ShokoUserId, eid);
                if (!_setsByEpisode.TryGetValue(key, out var sets))
                    _setsByEpisode[key] = sets = [];
                sets.Add(set);
            }
        }
    }

    /// <summary>The planned SETs of every user, oldest first.</summary>
    public IReadOnlyList<ReconcileAction> Sets { get; }

    /// <summary>
    /// The planned SETs that <paramref name="action"/> has to follow, one of them more than once when they share several
    /// episodes. Equal dates are not among them: the episode gets the same date from either.
    /// </summary>
    public IEnumerable<ReconcileAction> Before(ReconcileAction action) =>
        action.Kind != ActionKind.SetFileWatched
            ? []
            : action.Eids.SelectMany(eid =>
                _setsByEpisode.GetValueOrDefault((action.User?.ShokoUserId, eid), []).TakeWhile(set => set.When < action.When));

    /// <summary>
    /// Whether the action has to wait for a later run: the first watch it depends on was not written in this run, or an
    /// earlier date can still be written. A date outside the run's scope has no outcome, so only the ledger can have it
    /// as written.
    /// </summary>
    public bool Waits(ReconcileAction action) =>
        action.DependsOnFileId is { } dependency && !WrittenInThisRun((action.User?.ShokoUserId, dependency))
        || Before(action).Any(CanStillBeWritten);

    public void Record(Outcome outcome)
    {
        if (outcome.Action is { Kind: ActionKind.SetFileWatched } set)
            _outcomes[(set.User?.ShokoUserId, set.FileId)] = outcome;
    }

    /// <summary>In a dry run: would be written by an apply run.</summary>
    private bool WrittenInThisRun((int? ShokoUser, int? File) key) =>
        _outcomes.TryGetValue(key, out var outcome) && outcome.Status is Status.Applied or Status.DryRun;

    /// <summary>
    /// False once it is written, and for a file that Shoko already has as watched: its date is never overwritten, so
    /// waiting for this one would never end. A failed, capped or skipped SET is planned again by the next run.
    /// </summary>
    private bool CanStillBeWritten(ReconcileAction set)
    {
        var key = (set.User?.ShokoUserId, set.FileId);
        return !WrittenInThisRun(key)
            && _outcomes.GetValueOrDefault(key)?.Detail != Reasons.ShokoAlreadyWatched
            && !_alreadyWritten(set);
    }
}
