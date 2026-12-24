using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// What an apply run does not write because a movie library is not confirmed: everything of its films, and each later
/// watch date that has to follow one of the held dates (<see cref="WatchDateOrder"/>). Those would wait anyway. They are
/// named here, before the run writes anything, so that they have the reason the admin can act on even when the film is
/// outside the run's scope.
/// </summary>
internal sealed class UnconfirmedHold
{
    private readonly IReadOnlySet<string> _filmKeys;
    private readonly HashSet<(int? ShokoUser, int File)> _heldSets = [];

    /// <summary>Holds nothing, and asks the ledger nothing.</summary>
    public static UnconfirmedHold Nothing { get; } = new(new HashSet<string>(), new WatchDateOrder([], _ => false), _ => false);

    /// <param name="filmKeys">The rating keys of the films (<see cref="LibraryReading.HeldKeys"/>).</param>
    /// <param name="order">Of everything the run planned.</param>
    /// <param name="alreadyWritten">Whether the ledger has the action as done. It then holds nothing back.</param>
    public UnconfirmedHold(IReadOnlySet<string> filmKeys, WatchDateOrder order, Func<ReconcileAction, bool> alreadyWritten)
    {
        _filmKeys = filmKeys;
        if (filmKeys.Count == 0)
            return;
        // Oldest first, so a date that waits holds back the ones after it, for the other episodes of its file too.
        foreach (var set in order.Sets)
        {
            if ((IsOfFilm(set) || order.Before(set).Any(IsHeldSet)) && !alreadyWritten(set))
                _heldSets.Add((set.User?.ShokoUserId, set.FileId!.Value));
        }
    }

    public bool Holds(ReconcileAction action) => IsOfFilm(action) || IsHeldSet(action);

    private bool IsHeldSet(ReconcileAction action) =>
        action.FileId is { } file && _heldSets.Contains((action.User?.ShokoUserId, file));

    /// <summary>
    /// Whether a film of an unconfirmed library is behind the action. A file that is in a TV library too counts: its
    /// date may be the film's.
    /// </summary>
    private bool IsOfFilm(ReconcileAction action) =>
        (action.RatingKey is { } key && _filmKeys.Contains(key)) || action.SourceRatingKeys.Any(_filmKeys.Contains);
}
