using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Which watch dates of a run have to be written before which. The planner counts only plays after the last known
/// watch of an episode (R3). A later date of the same episode written first would become that watch, and the earlier
/// play would never be written. So a date waits for every earlier one of the same user (the owner, or that Shoko user)
/// that shares an AniDB episode with it, and for some of the same date (<see cref="Before"/>). A re-watch that is only
/// reported because it needs several first watches of this run (<see cref="Reasons.MultiplePrerequisites"/>) is such an
/// earlier date too: a later run plans it once they are all written. Nothing waits for a play reported as
/// <see cref="Reasons.PartialEpisode"/>, a known limit (SPEC.md, 5.4).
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
        Sets = [.. InOrder(planned.Where(IsPlannedDate).Select(a => a with { Kind = ActionKind.SetFileWatched }))];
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

    /// <summary>The planned SETs of every user, <see cref="InOrder"/>. A report that counts is in here as the SET it will be.</summary>
    public IReadOnlyList<ReconcileAction> Sets { get; }

    /// <summary>
    /// The planned SETs that <paramref name="action"/> has to follow, one of them more than once when they share several
    /// episodes. One with an equal date is among them only when it comes first and has an episode the action does not
    /// have: that episode would lose the date. The others get the same date from either.
    /// </summary>
    public IEnumerable<ReconcileAction> Before(ReconcileAction action) =>
        action.Kind != ActionKind.SetFileWatched
            ? []
            : action.Eids.SelectMany(eid =>
                _setsByEpisode.GetValueOrDefault((action.User?.ShokoUserId, eid), [])
                    .TakeWhile(set => set.When <= action.When && set != action)
                    .Where(set => set.When < action.When || !set.Eids.All(action.Eids.Contains)));

    /// <summary>
    /// The order one user's SETs are written in: oldest first, and of equal dates the one with the most episodes, then
    /// the planner's order. <see cref="Before"/> only looks back in this order, so no two SETs wait for each other.
    /// </summary>
    public static IEnumerable<ReconcileAction> InOrder(IEnumerable<ReconcileAction> sets) =>
        sets.OrderBy(set => set.When).ThenByDescending(set => set.Eids.Count);

    /// <summary>
    /// Whether the action has to wait for a later run: the first watch it depends on was not written in this run, or an
    /// earlier date can still be written. A date outside the run's scope has no outcome, so only the ledger can have it
    /// as written.
    /// </summary>
    public bool Waits(ReconcileAction action) =>
        action.DependsOnFileId is { } dependency && !WrittenInThisRun((action.User?.ShokoUserId, dependency))
        || Before(action).Any(CanStillBeWritten);

    private static bool IsPlannedDate(ReconcileAction action) =>
        action.Kind == ActionKind.SetFileWatched || action.Reason == Reasons.MultiplePrerequisites;

    public void Record(Outcome outcome)
    {
        if (outcome.Action is { Kind: ActionKind.SetFileWatched } set)
            _outcomes[(set.User?.ShokoUserId, set.FileId)] = outcome;
    }

    /// <summary>In a dry run: would be written by an apply run.</summary>
    private bool WrittenInThisRun((int? ShokoUser, int? File) key) =>
        _outcomes.TryGetValue(key, out var outcome) && outcome.Status is Status.Applied or Status.DryRun;

    /// <summary>
    /// False when waiting for this one would never end: it is written, or Shoko already has the file as watched, whose
    /// date is never overwritten, or it depends on a first watch that no run writes. A failed, capped or skipped SET can
    /// be planned again by a later run.
    /// </summary>
    private bool CanStillBeWritten(ReconcileAction set)
    {
        var key = (set.User?.ShokoUserId, set.FileId);
        return !WrittenInThisRun(key)
            && _outcomes.GetValueOrDefault(key)?.Detail != Reasons.ShokoAlreadyWatched
            && !_alreadyWritten(set)
            && !Before(set).Any(IsFirstWatchNoRunWrites);
    }

    /// <summary>
    /// A first watch that is planned although an earlier run wrote it, because the planner cannot see that watch. Every
    /// run skips it. One that this run wrote is in the ledger by now as well, but the next run sees it.
    /// </summary>
    private bool IsFirstWatchNoRunWrites(ReconcileAction set) =>
        set.Rule == Rule.R2 && !WrittenInThisRun((set.User?.ShokoUserId, set.FileId)) && _alreadyWritten(set);
}
