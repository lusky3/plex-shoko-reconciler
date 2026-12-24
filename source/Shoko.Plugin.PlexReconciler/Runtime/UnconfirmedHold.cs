using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// What an apply run does not write because a movie library is not confirmed: everything of its films, and each later
/// watch date that would make one of the held dates impossible to write afterwards.
/// </summary>
internal sealed class UnconfirmedHold
{
    private readonly IReadOnlySet<string> _filmKeys;
    private readonly HashSet<(int? ShokoUser, int File)> _heldSets = [];

    /// <summary>Holds nothing, and asks the ledger nothing.</summary>
    public static UnconfirmedHold Nothing { get; } = new(new HashSet<string>(), [], _ => false);

    /// <param name="filmKeys">The rating keys of the films (<see cref="LibraryReading.HeldKeys"/>).</param>
    /// <param name="planned">
    /// Everything the run planned, for every user, before its scope left anything out: a run for one episode has to
    /// wait for a film it does not cover.
    /// </param>
    /// <param name="alreadyWritten">Whether the ledger has the action as done. It then holds nothing back.</param>
    public UnconfirmedHold(
        IReadOnlySet<string> filmKeys, IEnumerable<ReconcileAction> planned, Func<ReconcileAction, bool> alreadyWritten)
    {
        _filmKeys = filmKeys;
        if (filmKeys.Count == 0)
            return;
        foreach (var user in planned.Where(a => a.Kind == ActionKind.SetFileWatched).GroupBy(a => a.User?.ShokoUserId))
            HoldSets(user.Key, user.OrderBy(a => a.When), alreadyWritten);
    }

    public bool Holds(ReconcileAction action) =>
        IsOfFilm(action) || action.FileId is { } file && _heldSets.Contains((action.User?.ShokoUserId, file));

    /// <summary>
    /// The planner counts only plays after the last known watch of an episode (R3). A later date of the same episode
    /// written now would become that watch, and the held play would never be written. A date that waits for this
    /// reason holds back the ones after it in the same way, for the other episodes of its file.
    /// </summary>
    /// <param name="sets">One user's SETs, oldest first; the planner makes one per file.</param>
    private void HoldSets(int? shokoUser, IEnumerable<ReconcileAction> sets, Func<ReconcileAction, bool> alreadyWritten)
    {
        var heldSince = new Dictionary<int, DateTimeOffset>();
        foreach (var set in sets)
        {
            var waits = IsOfFilm(set) || set.Eids.Any(eid => heldSince.TryGetValue(eid, out var since) && since < set.When);
            if (!waits || alreadyWritten(set))
                continue;
            _heldSets.Add((shokoUser, set.FileId!.Value));
            foreach (var eid in set.Eids)
                heldSince.TryAdd(eid, set.When!.Value);
        }
    }

    /// <summary>
    /// Whether a film of an unconfirmed library is behind the action. A file that is in a TV library too counts: its
    /// date may be the film's.
    /// </summary>
    private bool IsOfFilm(ReconcileAction action) =>
        (action.RatingKey is { } key && _filmKeys.Contains(key)) || action.SourceRatingKeys.Any(_filmKeys.Contains);
}
