using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>What one mapped user's part of a run is.</summary>
/// <param name="All">Every action planned for the user, whatever the run's scope is.</param>
/// <param name="Listed">Those of them that the scope lists.</param>
/// <param name="History">The plays of the user's Plex account in the libraries the run read, by rating key.</param>
internal sealed record UserPlan(
    SyncUser User,
    IReadOnlyList<ReconcileAction> All,
    IReadOnlyList<ReconcileAction> Listed,
    IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> History);

/// <summary>Every pair of the settings, in their order: planned, or left out of the run.</summary>
internal sealed record MappedUsersPlan(IReadOnlyList<UserPlan> Planned, IReadOnlyList<LeftOutUser> LeftOut)
{
    public static readonly MappedUsersPlan Empty = new([], []);

    /// <summary>
    /// The report rows of this plan that are never written: what the planner reports, then one row per user left
    /// out. The latter name no Plex item, so they are listed whatever the run's scope is.
    /// </summary>
    public IEnumerable<Outcome> ReportRows() =>
        Planned.SelectMany(p => p.Listed)
            .Where(a => a.Kind == ActionKind.Report)
            .Select(a => new Outcome(a, Status.Reported))
            .Concat(LeftOut.Select(LeftOutRow));

    private static Outcome LeftOutRow(LeftOutUser left) => new(
        new ReconcileAction(
            ActionKind.Report,
            Rule.R4,
            RatingKey: null,
            FileId: null,
            Fid: null,
            EquatableArray<int>.Empty,
            When: null,
            left.Reason,
            User: left.User),
        Status.Reported,
        left.Detail);
}

/// <summary>
/// Reads and plans the users paired with other Plex accounts. A pair that is not valid, or whose data cannot be read,
/// is left out with one warning and never stops the others or the owner. The logs name the account id only: the
/// account name is personal data.
/// </summary>
internal sealed class MappedUsers(IPlexClient plex, IShokoUserReader users, ILogger logger)
{
    /// <param name="sections">
    /// The libraries the run read. One it left out is not asked for plays either: a failed read would leave the user out.
    /// </param>
    /// <param name="items">The items of those libraries, as read for the owner.</param>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<MappedUsersPlan> PlanAsync(
        ReconcileRules rules,
        IReadOnlyList<int> sections,
        IReadOnlyList<PlexItem> items,
        PathMatcher matcher,
        RunScope scope,
        CancellationToken ct)
    {
        // A file edited by hand can hold no list at all, or null entries.
        var pairs = rules.UserMappings?.Where(pair => pair is not null).ToList() ?? [];
        if (pairs.Count == 0)
            return MappedUsersPlan.Empty;
        var synced = UserMapping.ToUsers(pairs);

        ShokoUserList known;
        try
        {
            ct.ThrowIfCancellationRequested();
            known = users.ListUsers();
        }
        catch (Exception ex)
        {
            // Only the run's own stop ends the run; a call that timed out is a failed read like any other.
            ct.ThrowIfCancellationRequested();
            return new MappedUsersPlan([], synced.Select(user => ReadFailed(user, ex)).ToList());
        }

        var planned = new List<UserPlan>();
        var leftOut = new List<LeftOutUser>();
        foreach (var (pair, user) in pairs.Zip(synced))
        {
            if (UserMappingCheck.ProblemWithShokoUser(pair, known) is { } problem)
            {
                leftOut.Add(LeaveOut(user, Reasons.UserMappingInvalid, problem));
                continue;
            }
            try
            {
                planned.Add(await PlanUserAsync(user, rules, sections, items, matcher, scope, ct).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                leftOut.Add(ReadFailed(user, ex));
            }
        }
        // The last user's watches are read without the token, so a stop during that read is only seen here.
        ct.ThrowIfCancellationRequested();
        return new MappedUsersPlan(planned, leftOut);
    }

    private async Task<UserPlan> PlanUserAsync(
        SyncUser user,
        ReconcileRules rules,
        IReadOnlyList<int> sections,
        IReadOnlyList<PlexItem> items,
        PathMatcher matcher,
        RunScope scope,
        CancellationToken ct)
    {
        var plays = new PlayHistory();
        foreach (var section in sections)
            plays.Add(await plex.GetAccountHistoryAsync(section, user.PlexAccountId, ct).ConfigureAwait(false));
        ct.ThrowIfCancellationRequested();
        var history = plays.Sorted();
        var watches = users.ReadWatches(user.ShokoUserId);
        var all = MappedUserPlanner.Plan(user, items, history, matcher, watches, rules.R2bPolicy);
        return new UserPlan(user, all, [.. all.Where(scope.Lists)], history);
    }

    private LeftOutUser ReadFailed(SyncUser user, Exception ex) => LeaveOut(user, Reasons.UserReadFailed, ex.GetType().Name);

    private LeftOutUser LeaveOut(SyncUser user, string reason, string detail)
    {
        logger.LogWarning(
            "Plex account {AccountId} is left out of this run: {Reason} ({Detail})", user.PlexAccountId, reason, detail);
        return new LeftOutUser(user, reason, detail);
    }
}

/// <summary>One account's plays by rating key, collected library by library.</summary>
internal sealed class PlayHistory
{
    private readonly Dictionary<string, List<DateTimeOffset>> _plays = [];

    public void Add(IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> library)
    {
        foreach (var (key, plays) in library)
        {
            if (!_plays.TryGetValue(key, out var known))
                _plays[key] = known = [];
            known.AddRange(plays);
        }
    }

    /// <summary>Each item's plays, oldest first.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> Sorted() =>
        _plays.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<DateTimeOffset>)[.. kv.Value.Order()]);
}
