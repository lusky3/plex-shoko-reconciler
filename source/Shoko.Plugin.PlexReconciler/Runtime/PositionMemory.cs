using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// What one run stores for the next decision (<c>specs/resume-position.md</c>, W-1, W-3 and W-5). Nothing else writes to
/// <see cref="PositionStore"/>.
/// </summary>
internal sealed class PositionMemory(PositionStore store, PositionRun run, PositionDecider decider)
{
    /// <summary>Removes the mark of a conflict and keeps the positions stored with it.</summary>
    public void Close(PositionRow conflict) => store.CloseConflict(conflict.RatingKey, run.Server);

    /// <summary>Whether this run stores anything for a verdict that copies nothing.</summary>
    public bool Stores(PositionPair pair, PositionVerdict verdict) =>
        verdict != PositionVerdict.Nothing
        && run.Apply
        && !run.Unconfirmed(PositionRows.Row(pair, ActionKind.Report, ""))
        && !(verdict == PositionVerdict.Conflict && IsOpenConflict(pair));

    /// <summary>Whether the conflict is stored already. It then keeps its first values, however slowly a side moves on.</summary>
    private static bool IsOpenConflict(PositionPair pair) =>
        pair.Stored is { InConflict: true } stored
        && PositionPlanner.Same(stored.PlexMs, pair.PlexMs)
        && PositionPlanner.Same(stored.ShokoMs, pair.ShokoMs);

    /// <summary>Stores what became of a copy, for each status but a dry run.</summary>
    public async Task StoreAsync(PositionPair pair, PositionVerdict verdict, CopyResult result)
    {
        var toPlex = verdict == PositionVerdict.ToPlex;
        var (from, to) = toPlex ? (pair.PlexMs, pair.ShokoMs) : (pair.ShokoMs, pair.PlexMs);
        var direction = toPlex ? PositionRow.ToPlex : PositionRow.ToShoko;
        if (result.Status == Status.Applied)
        {
            var (plexMs, shokoMs) = toPlex ? (result.TargetMs, to) : (to, result.TargetMs);
            store.Copied(pair.Key, pair.FileId, run.Server, plexMs, shokoMs, direction, from, to, applied: true);
            return;
        }
        if (result.Status == Status.Failed)
        {
            var kept = NotCopied(pair, verdict);
            store.Copied(pair.Key, pair.FileId, run.Server, kept.PlexMs, kept.ShokoMs, direction, from, to, applied: false);
            return;
        }
        var stored = Keep(pair, verdict);
        if (result.Moved is { } moved)
        {
            moved = moved with { Stored = stored };
            Keep(moved, await decider.DecideAsync(moved).ConfigureAwait(false));
        }
    }

    /// <summary>Stores what a verdict asks for when nothing is copied, and returns what is stored then.</summary>
    public StoredPosition? Keep(PositionPair pair, PositionVerdict verdict)
    {
        if (verdict == PositionVerdict.Nothing)
            return pair.Stored;
        if (verdict == PositionVerdict.Conflict)
        {
            store.Conflict(pair.Key, pair.FileId, run.Server, pair.PlexMs, pair.ShokoMs);
            return new StoredPosition(pair.PlexMs, pair.ShokoMs, InConflict: true);
        }
        var kept = verdict == PositionVerdict.Store ? new StoredPosition(pair.PlexMs, pair.ShokoMs) : NotCopied(pair, verdict);
        // An item that only one side started has nothing to store yet.
        if (IsStored(pair, kept))
            return pair.Stored;
        store.Seen(pair.Key, pair.FileId, run.Server, kept.PlexMs, kept.ShokoMs);
        return kept;
    }

    /// <summary>
    /// What is stored when a side wins and is not copied (W-5): the other side's position as it was decided on, and
    /// the winner's as it was stored.
    /// </summary>
    private static StoredPosition NotCopied(PositionPair pair, PositionVerdict verdict) =>
        verdict is PositionVerdict.ToShoko or PositionVerdict.PlexPastThreshold
            ? new StoredPosition(pair.Stored?.PlexMs ?? 0, pair.ShokoMs)
            : new StoredPosition(pair.PlexMs, pair.Stored?.ShokoMs ?? 0);

    /// <summary>Whether these values are what is stored, without the mark of a conflict. Nothing stored counts as none.</summary>
    private static bool IsStored(PositionPair pair, StoredPosition values)
    {
        var stored = pair.Stored ?? new StoredPosition(0, 0);
        return !stored.InConflict
            && PositionPlanner.OrNone(stored.PlexMs) == PositionPlanner.OrNone(values.PlexMs)
            && PositionPlanner.OrNone(stored.ShokoMs) == PositionPlanner.OrNone(values.ShokoMs);
    }
}
