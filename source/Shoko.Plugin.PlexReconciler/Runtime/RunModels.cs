using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Which planned actions a run acts on. Planning always covers every Plex item, so a scoped run decides exactly what a
/// full run would; the scope only filters the result (before the write cap).
/// </summary>
/// <param name="Rules">Only these writes execute (<c>null</c>: all); reports are still listed.</param>
/// <param name="FileId">Only the write for this Shoko file executes (<c>null</c>: all).</param>
/// <param name="RatingKeys">
/// A trigger for specific Plex items: only the actions of these items execute and are listed (<c>null</c>: all).
/// </param>
/// <param name="RecheckAttempts">
/// A re-check run (<see cref="RunSources.Recheck"/>) only: for each rating key, which re-check of that key this run is
/// (1 to 3). <c>null</c> for every other run, the first trigger of a key included.
/// </param>
/// <param name="PendingRechecks">
/// A full run only: the rating keys waiting for a re-check. The run returns those it still finds unplayed in
/// <see cref="RunResult.UnplayedRequested"/>, so the worker can drop the others. It changes nothing else.
/// </param>
/// <param name="Eids">
/// A quick action: only the actions whose AniDB episode ids (<see cref="ReconcileAction.Eids"/>) intersect this set are
/// listed and executed (<c>null</c>: all). A report-only row with no episode ids is not listed under this scope. An
/// empty set matches nothing. It combines with the other conditions; all of them must hold.
/// </param>
/// <param name="PlexAccountId">
/// With <paramref name="RatingKeys"/> only: the mapped Plex account whose play was announced (<c>null</c>: the owner).
/// It says whose missing plays the run reports, in <see cref="RunResult.UserUnplayed"/> or
/// <see cref="RunResult.UnplayedRequested"/>. The run plans every user all the same.
/// </param>
/// <param name="UserPendingRechecks">
/// The same as <paramref name="PendingRechecks"/> for mapped users, by Plex account id. The run returns those it still
/// finds unplayed in <see cref="RunResult.UserUnplayed"/>.
/// </param>
public sealed record RunScope(
    IReadOnlySet<Rule>? Rules = null,
    int? FileId = null,
    IReadOnlySet<string>? RatingKeys = null,
    IReadOnlyDictionary<string, int>? RecheckAttempts = null,
    IReadOnlySet<string>? PendingRechecks = null,
    IReadOnlySet<int>? Eids = null,
    long? PlexAccountId = null,
    IReadOnlyDictionary<long, IReadOnlySet<string>>? UserPendingRechecks = null)
{
    public static readonly RunScope Full = new();

    public bool Lists(ReconcileAction action) =>
        (RatingKeys is null
            || action.RatingKey is { } key && RatingKeys.Contains(key)
            || action.SourceRatingKeys.Any(RatingKeys.Contains))
        && (Eids is null || action.Eids.Any(Eids.Contains));

    public bool Executes(ReconcileAction action) =>
        Lists(action)
        && (Rules is null || Rules.Contains(action.Rule))
        && (FileId is null || action.FileId == FileId);
}

/// <summary>A mapped user a run did not sync.</summary>
/// <param name="Reason"><see cref="Reasons.UserMappingInvalid"/> or <see cref="Reasons.UserReadFailed"/>.</param>
/// <param name="Detail">What is wrong with the pair, or the type name of the failed read's exception.</param>
public sealed record LeftOutUser(SyncUser User, string Reason, string Detail);

/// <param name="Counts">Outcomes per status wire value, plus <c>shoko_changed</c> or <c>snapshot_unavailable</c>.</param>
/// <param name="Detail">Why the snapshot is unavailable.</param>
public sealed record RunResult(
    string RunId,
    IReadOnlyDictionary<string, int> Counts,
    string ReportPath,
    SnapshotState Snapshot,
    string Detail = "")
{
    /// <summary>
    /// Ids of applied ledger rows the run could not read. When there are any, the run wrote no watch date of the Plex
    /// owner: the owner's R2 and R3 actions are listed as skipped with <see cref="Reasons.LedgerRowUnreadable"/>.
    /// </summary>
    public IReadOnlyList<long> UnreadableLedgerRows { get; init; } = [];

    /// <summary>
    /// The requested rating keys (<see cref="RunScope.RatingKeys"/>, or on a full run
    /// <see cref="RunScope.PendingRechecks"/>) that Plex has with a view count of 0 and no history play, and for
    /// which the run listed no action, in ordinal order. This is about the Plex owner: a mapped user's plays and
    /// actions do not count. Empty when the run read no snapshot, or was asked about a mapped user
    /// (<see cref="RunScope.PlexAccountId"/>).
    /// </summary>
    public IReadOnlyList<string> UnplayedRequested { get; init; } = [];

    /// <summary>
    /// The same for mapped users, by Plex account id: the keys the run was asked about for that account
    /// (<see cref="RunScope.PlexAccountId"/> or <see cref="RunScope.UserPendingRechecks"/>) that Plex has, but that
    /// account has not played. An account with none is not in it, nor is one the run did not plan: see
    /// <see cref="LeftOutUsers"/>.
    /// </summary>
    public IReadOnlyDictionary<long, IReadOnlyList<string>> UserUnplayed { get; init; } = new Dictionary<long, IReadOnlyList<string>>();

    /// <summary>
    /// The mapped users left out of the run, in the order of the settings. Empty when the run read no snapshot, because
    /// it did not get to them.
    /// </summary>
    public IReadOnlyList<LeftOutUser> LeftOutUsers { get; init; } = [];

    /// <summary>
    /// Whether the run read none of the selected libraries, because Plex no longer lists them or their type is not
    /// supported. It then says nothing about any item. False when the run read no snapshot, because it did not get to
    /// the libraries.
    /// </summary>
    public bool NoLibraryRead { get; init; }

    /// <summary>Whether the run looked at no item: it read no MyList snapshot, or none of the selected libraries.</summary>
    public bool SawNothing => Snapshot == SnapshotState.Unavailable || NoLibraryRead;

    /// <summary>How many outcomes of the run have this status.</summary>
    public int Count(Status status) => Counts.GetValueOrDefault(status.Value());

    /// <summary>How many of the failed outcomes failed the pre-write re-check.</summary>
    public int ShokoChanged => Counts.GetValueOrDefault(Reasons.ShokoChanged);
}

/// <summary>A request to run, from the poll timer, a Shoko event, a Plex webhook, Tautulli or the web UI.</summary>
/// <param name="RatingKeys"><c>null</c> or empty: a full run; otherwise scoped to these Plex items.</param>
/// <param name="Source">A <see cref="RunSources"/> value.</param>
/// <param name="PlexAccountId">
/// The mapped Plex account whose play is announced or re-checked (<c>null</c>: the owner). It only steers the
/// re-check, and a full run ignores it.
/// </param>
public sealed record TriggerRequest(IReadOnlyList<string>? RatingKeys, bool Apply, string Source, long? PlexAccountId = null);
