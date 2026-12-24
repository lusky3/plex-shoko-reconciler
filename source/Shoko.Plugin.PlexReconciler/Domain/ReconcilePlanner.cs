using System.Collections.Frozen;

namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>
/// The MyList snapshot plus watches the reconciler has written (ledger) or is about to write (this plan) that the
/// snapshot cannot show yet. Pending fids count as watched; pending eids count as watched on their pending dates, so
/// later files of those episodes go through the gated R3 path. Questions only the snapshot can answer (is a fid in
/// MyList, which eids AniDB links it to) go to the <see cref="MyListIndex"/> directly.
/// </summary>
public sealed class WatchState
{
    private readonly MyListIndex _snapshot;
    private readonly HashSet<int> _fids = [];
    private readonly Dictionary<int, List<DateTimeOffset>> _views = [];
    private readonly Dictionary<int, List<int>> _plannedByEid = [];
    private readonly HashSet<int> _watchedEids;

    /// <param name="pending">Watches already written (ledger) that the snapshot may not show yet.</param>
    /// <param name="planned">SETs planned in this run (not yet written).</param>
    public WatchState(MyListIndex snapshot, IEnumerable<PendingWatch> pending, IEnumerable<PendingWatch>? planned = null)
    {
        _snapshot = snapshot;
        foreach (var watch in pending)
            AddWatch(watch);
        if (planned is not null)
        {
            foreach (var watch in planned)
            {
                AddWatch(watch);
                foreach (var eid in watch.Eids)
                {
                    if (!_plannedByEid.TryGetValue(eid, out var fileIds))
                        _plannedByEid[eid] = fileIds = [];
                    fileIds.Add(watch.FileId);
                }
            }
        }
        var watched = new HashSet<int>(snapshot.WatchedEids);
        watched.UnionWith(_views.Keys);
        _watchedEids = watched;
    }

    private void AddWatch(PendingWatch watch)
    {
        if (watch.Fid is { } fid and not 0)
            _fids.Add(fid);
        foreach (var eid in watch.Eids)
        {
            if (!_views.TryGetValue(eid, out var dates))
                _views[eid] = dates = [];
            dates.Add(watch.When);
        }
    }

    public bool FidWatched(int? fid) => _snapshot.FidWatched(fid) || fid is { } f and not 0 && _fids.Contains(f);

    public IReadOnlySet<int> WatchedEids() => _watchedEids;

    /// <summary>
    /// File ids of SETs planned in this run that cover any of these eids. A planned R2 only exists for eids unwatched
    /// in the snapshot and ledger, so each one is needed for the eids to count.
    /// </summary>
    public IReadOnlySet<int> PlannedPrerequisites(IEnumerable<int> eids)
    {
        if (_plannedByEid.Count == 0)
            return FrozenSet<int>.Empty;
        HashSet<int>? result = null;
        foreach (var eid in eids)
        {
            if (!_plannedByEid.TryGetValue(eid, out var fileIds))
                continue;
            result ??= [];
            foreach (var fileId in fileIds)
                result.Add(fileId);
        }
        return result ?? (IReadOnlySet<int>)FrozenSet<int>.Empty;
    }

    /// <summary>
    /// The latest known watch of these episodes, or null. Null as well when any of them is watched in the snapshot
    /// without a view date (undated watch guard): the undated watch could be the latest one.
    /// </summary>
    public DateTimeOffset? MaxWatch(IEnumerable<int> eids)
    {
        DateTimeOffset? max = null;
        foreach (var eid in eids)
        {
            if (_snapshot.HasUndatedWatch(eid))
                return null;
            if (_views.TryGetValue(eid, out var pendingDates))
            {
                foreach (var date in pendingDates)
                {
                    if (max is null || date > max.Value)
                        max = date;
                }
            }
            if (_snapshot.MaxWatchForEpisode(eid) is { } snapshotDate && (max is null || snapshotDate > max.Value))
                max = snapshotDate;
        }
        return max;
    }
}

/// <summary>Pure decision engine: snapshots in, actions out. No I/O, no clock, no logging.</summary>
public static class ReconcilePlanner
{
    /// <summary>
    /// The Shoko files behind a Plex item, or the R4 reports explaining why there are none usable. Exactly one of the
    /// two lists has entries.
    /// </summary>
    private sealed record Resolution(IReadOnlyList<Match> Matches, IReadOnlyList<ReconcileAction> Reports)
    {
        public bool Blocked => Reports.Count > 0;
    }

    /// <summary>One planning pass, merged: at most one SET per file, and everything else (reports and R1 marks).</summary>
    private sealed record Merged(List<ReconcileAction> Sets, List<ReconcileAction> Others);

    /// <summary>
    /// Per-pass inputs of <see cref="PlanItem"/>. <see cref="WatchState"/>: snapshot + writes already applied
    /// (ledger); drives R1, which must only follow watches that really exist. <see cref="WatchStateWithPlanned"/>:
    /// additionally counts the SETs planned earlier in this same Plan() call; drives R2/R3, so a second file of an
    /// episode is gated as a re-watch instead of getting its own R2. <see cref="UncertainEids"/>: episodes whose
    /// AniDB watch state the snapshot cannot tell (computed once per plan over every Shoko file).
    /// </summary>
    private sealed record PlanContext(
        IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> History,
        MyListIndex Snapshot,
        WatchState WatchState,
        WatchState WatchStateWithPlanned,
        R2bPolicy R2bPolicy,
        bool SnapshotFresh,
        IReadOnlySet<string> R1Marked,
        IReadOnlySet<int> UncertainEids);

    /// <param name="r1Marked">
    /// Rating keys the reconciler already marked played (R1); their lastViewedAt is never used as a date.
    /// </param>
    /// <param name="pending">SETs already applied that the snapshot may not show yet.</param>
    public static IReadOnlyList<ReconcileAction> Plan(
        IReadOnlyList<PlexItem> items,
        IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> history,
        PathMatcher matcher,
        MyListIndex mylist,
        R2bPolicy r2bPolicy,
        bool snapshotFresh,
        IReadOnlySet<string>? r1Marked = null,
        IEnumerable<PendingWatch>? pending = null) =>
        Plan(items, history, matcher, mylist, r2bPolicy, snapshotFresh, r1Marked, pending, out _);

    /// <param name="passes">How often the items were planned: once, plus once per pass that found R2 conflicts.</param>
    internal static IReadOnlyList<ReconcileAction> Plan(
        IReadOnlyList<PlexItem> items,
        IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> history,
        PathMatcher matcher,
        MyListIndex mylist,
        R2bPolicy r2bPolicy,
        bool snapshotFresh,
        IReadOnlySet<string>? r1Marked,
        IEnumerable<PendingWatch>? pending,
        out int passes)
    {
        if (!Enum.IsDefined(r2bPolicy))
            throw new ArgumentException("r2b_policy must be 'record' or 'ignore'", nameof(r2bPolicy));
        var pendingList = pending?.ToList() ?? [];
        var watchState = new WatchState(mylist, pendingList);
        var marked = r1Marked ?? new HashSet<string>();
        var resolved = items.Select(item => (Item: item, Resolution: Resolve(item, matcher))).ToList();
        var uncertainEids = UncertainEids(matcher.Files, mylist);

        PlanContext ContextWith(IEnumerable<PendingWatch> planned) => new(
            history,
            mylist,
            watchState,
            new WatchState(mylist, pendingList, planned),
            r2bPolicy,
            snapshotFresh,
            marked,
            uncertainEids);

        return InReportOrder(PlanSettlingR2Conflicts(resolved, ContextWith, out passes));
    }

    /// <summary>
    /// Two different files of one episode must not both get R2 in one run: Plex history cannot tell which file was
    /// played, so both would claim the same first-watch date. Each pass keeps the earliest of every such conflict as
    /// R2, treats it as written and plans again, so the others go through the gated R3 path (only plays after that
    /// date and after the file's import count).
    /// </summary>
    private static List<ReconcileAction> PlanSettlingR2Conflicts(
        List<(PlexItem Item, Resolution Resolution)> resolved,
        Func<IEnumerable<PendingWatch>, PlanContext> contextWith,
        out int passes)
    {
        var settled = new List<ReconcileAction>();
        passes = 0;
        while (true)
        {
            passes++;
            var ctx = contextWith(settled.Select(a => new PendingWatch(a.FileId ?? 0, a.Fid, a.Eids, a.When!.Value)));
            var merged = Merge(resolved.SelectMany(r => PlanItem(r.Item, r.Resolution, ctx)).ToList());
            var winners = R2ConflictWinners(merged.Sets);
            if (winners.Count == 0)
                return [.. merged.Others, .. merged.Sets, .. settled];
            settled.AddRange(winners);
        }
    }

    /// <summary>By rating key, reports without a file first, then by file id, rule and reason.</summary>
    private static List<ReconcileAction> InReportOrder(IEnumerable<ReconcileAction> actions) =>
        actions
            .OrderBy(a => a.RatingKey ?? "", StringComparer.Ordinal)
            .ThenBy(a => a.FileId is not null)
            .ThenBy(a => a.FileId ?? 0)
            .ThenBy(a => a.Rule.Value(), StringComparer.Ordinal)
            .ThenBy(a => a.Reason, StringComparer.Ordinal)
            .ToList();

    private static ReconcileAction Report(
        Rule rule, string reason, string ratingKey, ShokoVideoEntry? file = null, DateTimeOffset? when = null) =>
        new(
            ActionKind.Report,
            rule,
            ratingKey,
            file?.VideoId,
            file?.AniDBFileId,
            file?.EpisodeIds ?? EquatableArray<int>.Empty,
            when,
            reason,
            AnimeId: file?.AnimeId,
            ReleaseGroup: file?.ReleaseGroup,
            Path: file?.AbsolutePaths.FirstOrDefault());

    private static ReconcileAction Set(
        Rule rule,
        string reason,
        string ratingKey,
        ShokoVideoEntry file,
        DateTimeOffset when,
        string? matchedPath,
        int plexViewCount,
        int? dependsOn = null) =>
        new(
            ActionKind.SetFileWatched,
            rule,
            ratingKey,
            file.VideoId,
            file.AniDBFileId,
            file.EpisodeIds,
            when,
            reason,
            DependsOnFileId: dependsOn,
            MatchedPath: matchedPath,
            AnimeId: file.AnimeId,
            ReleaseGroup: file.ReleaseGroup,
            PlexViewCount: plexViewCount,
            ManualLink: file.ManualLink);

    private static Resolution Reports(params ReconcileAction[] reports) => new([], reports);

    /// <summary>Independent of watch state, so Plan() resolves each item once.</summary>
    private static Resolution Resolve(PlexItem item, PathMatcher matcher)
    {
        var ratingKey = item.RatingKey;
        var found = item.Paths.Select(matcher.Lookup).ToList();
        // One file of several known to Shoko is a problem to look at; none is what a film that isn't anime looks like.
        if (item.IsFilm && found.Count > 0 && found.All(m => m is NoMatch))
            return Reports(Report(Rule.R4, Reasons.FilmNotInShoko, ratingKey));
        if (found.Any(m => m is NoMatch))
            return Reports(Report(Rule.R4, Reasons.NoShokoMatch, ratingKey));
        if (found.Any(m => m is Ambiguous))
            return Reports(Report(Rule.R4, Reasons.AmbiguousPath, ratingKey));
        var matches = found.OfType<Match>().ToList();
        var fallback = matches.Where(m => m.Path is null).Select(m => m.File).DistinctBy(f => f.VideoId).ToList();
        if (fallback.Count > 0)
        {
            // parent-dir + filename only: may be another show's same-named episode, so never act on it
            return Reports(fallback.Select(f => Report(Rule.R4, Reasons.FallbackMatch, ratingKey, f)).ToArray());
        }
        var files = matches.Select(m => m.File).ToList();
        if (files.Count == 0 || files.Any(f => f.AniDBFileId is null && !f.ManualLink))
            return Reports(Report(Rule.R4, Reasons.Unrecognised, ratingKey));
        if (files.Any(f => f.EpisodeIds.Count == 0))
            return Reports(Report(Rule.R4, Reasons.NoEpisodes, ratingKey));
        return new Resolution(matches, []);
    }

    /// <summary>
    /// The snapshot holds some, not all, of this multi-episode file's episode rows. Shoko's MyList cache keeps one
    /// row per MyList id, so a file covering several episodes loses rows in cached reads until the next full fetch.
    /// </summary>
    private static bool SnapshotIncomplete(ShokoVideoEntry file, MyListIndex snapshot) =>
        !file.ManualLink // its AniDB file id is ignored; it is judged by episode
        && file.EpisodeIds.Count > 1
        && snapshot.EidsForFid(file.AniDBFileId) is { Count: > 0 } anidbEids
        && anidbEids.IsProperSubsetOf(file.EpisodeIds);

    /// <summary>
    /// Every episode of a multi-episode Shoko file the snapshot only partly holds (see
    /// <see cref="SnapshotIncomplete"/>). Their watch state on AniDB is unknown: a dropped row may be the only
    /// watched one. Empty when the snapshot holds every row (a full read).
    /// </summary>
    internal static IReadOnlySet<int> UncertainEids(IEnumerable<ShokoVideoEntry> files, MyListIndex snapshot)
    {
        HashSet<int>? result = null;
        foreach (var file in files)
        {
            if (!SnapshotIncomplete(file, snapshot))
                continue;
            result ??= [];
            result.UnionWith(file.EpisodeIds);
        }
        return result ?? (IReadOnlySet<int>)FrozenSet<int>.Empty;
    }

    /// <summary>
    /// AniDB and Shoko link the file to different episodes. A snapshot that holds only some of Shoko's episodes is
    /// not a disagreement (see <see cref="SnapshotIncomplete"/>); one that holds more than Shoko's is.
    /// </summary>
    private static bool EidMismatch(ShokoVideoEntry file, MyListIndex snapshot) =>
        !file.ManualLink // its AniDB file id is ignored; it is judged by episode
        && snapshot.EidsForFid(file.AniDBFileId) is { Count: > 0 } anidbEids
        && !anidbEids.SetEquals(file.EpisodeIds)
        && !SnapshotIncomplete(file, snapshot);

    private static List<ReconcileAction> PlanR1(string ratingKey, EquatableArray<int> eids, WatchState watchState)
    {
        var watched = watchState.WatchedEids();
        if (eids.All(watched.Contains))
        {
            var mark = new ReconcileAction(
                ActionKind.MarkPlexPlayed,
                Rule.R1,
                ratingKey,
                FileId: null,
                Fid: null,
                eids,
                When: null,
                Reasons.AniDbEpisodeWatched,
                PlexViewCount: 0); // R1 is only planned for unwatched Plex items
            return [mark];
        }
        if (eids.Any(watched.Contains))
            return [Report(Rule.R4, Reasons.PartialEpisode, ratingKey)];
        return [];
    }

    private static ReconcileAction PlanR2(
        PlexItem item, ShokoVideoEntry file, string? path, IReadOnlyList<DateTimeOffset> plays, PlanContext ctx)
    {
        var ratingKey = item.RatingKey;
        DateTimeOffset when;
        if (plays.Count > 0)
        {
            when = plays.Min();
        }
        else if (ctx.R1Marked.Contains(ratingKey))
        {
            // Without a history row the only date is Plex lastViewedAt, and for an item the reconciler marked
            // played itself (R1) that is the reconciler's own scrobble time, not a real watch of this file: never
            // send it to AniDB.
            return Report(Rule.R4, Reasons.PlexMarkedByReconciler, ratingKey, file);
        }
        else
        {
            if (item.LastViewedAt is not { } lastViewed)
                return Report(Rule.R4, Reasons.NoDate, ratingKey, file);
            when = lastViewed;
            // lastViewedAt has no file identity and may be a scrobble (this tool's R1 from a lost ledger, or a
            // manual mark) from before Shoko knew this file: only a date on or after the file's import can be its
            // watch.
            if (file.CreatedAt is not { } created)
                return Report(Rule.R4, Reasons.UnknownFileAge, ratingKey, file, when);
            if (when < created)
                return Report(Rule.R4, Reasons.PredatesFile, ratingKey, file, when);
        }
        if (!ctx.SnapshotFresh)
            return Report(Rule.R4, Reasons.StaleSnapshot, ratingKey, file, when);
        return Set(Rule.R2, Reasons.NewWatch, ratingKey, file, when, path, item.ViewCount);
    }

    private static ReconcileAction PlanR3(
        PlexItem item, ShokoVideoEntry file, string? path, IReadOnlyList<DateTimeOffset> playsAll, PlanContext ctx)
    {
        var ratingKey = item.RatingKey;
        if (file.CreatedAt is not { } created)
            return Report(Rule.R3, Reasons.UnknownFileAge, ratingKey, file);
        if (ctx.R2bPolicy != R2bPolicy.Record)
            return Report(Rule.R3, Reasons.IgnorePolicy, ratingKey, file);
        var cutoff = ctx.WatchStateWithPlanned.MaxWatch(file.EpisodeIds);
        var plays = playsAll.Where(t => cutoff is not null && t > cutoff && t > created).ToList();
        if (plays.Count == 0)
            return Report(Rule.R3, Reasons.NoPlayback, ratingKey, file);
        var first = plays.Min();
        if (!ctx.SnapshotFresh)
            return Report(Rule.R3, Reasons.StaleSnapshot, ratingKey, file, first);
        var prereqs = ctx.WatchStateWithPlanned.PlannedPrerequisites(file.EpisodeIds);
        if (prereqs.Count > 1)
        {
            // would need several R2s of this run to land first: decide next run, once they are written
            return Report(Rule.R3, Reasons.MultiplePrerequisites, ratingKey, file, first);
        }
        int? prerequisite = prereqs.Count == 1 ? prereqs.Single() : null;
        return Set(Rule.R3, Reasons.RewatchNewRelease, ratingKey, file, first, path, item.ViewCount, prerequisite);
    }

    private static ReconcileAction? PlanFile(PlexItem item, ShokoVideoEntry file, string? path, PlanContext ctx)
    {
        var ratingKey = item.RatingKey;
        var state = ctx.WatchStateWithPlanned;
        var watched = state.WatchedEids();
        if (file.ManualLink)
        {
            // no AniDB file id to look up: the generic episode entries and pending SETs are the only evidence
            if (file.EpisodeIds.All(watched.Contains))
                return null;
        }
        else
        {
            if (state.FidWatched(file.AniDBFileId))
                return null;
            if (!ctx.Snapshot.HasFid(file.AniDBFileId))
                return Report(Rule.R4, Reasons.NotInSnapshot, ratingKey, file);
        }
        var watchedOfFile = file.EpisodeIds.Count(watched.Contains);
        var playsAll = ctx.History.GetValueOrDefault(ratingKey) ?? [];
        if (watchedOfFile == 0)
            return PlanR2(item, file, path, playsAll, ctx);
        if (watchedOfFile < file.EpisodeIds.Count)
            return Report(Rule.R4, Reasons.PartialEpisode, ratingKey, file);
        return PlanR3(item, file, path, playsAll, ctx);
    }

    private static List<ReconcileAction> PlanItem(PlexItem item, Resolution resolution, PlanContext ctx) =>
        Decide(item, resolution, ctx).Select(action => Describe(action, item, resolution)).ToList();

    /// <summary>
    /// Fills the report-only title and path. The path is the Shoko path the item matched for an action about a Shoko
    /// file (for a file found only by the fallback, its first path), else the item's own first path.
    /// </summary>
    private static ReconcileAction Describe(ReconcileAction action, PlexItem item, Resolution resolution) => action with
    {
        Title = item.Title,
        Path = action.MatchedPath
            ?? resolution.Matches.FirstOrDefault(m => m.File.VideoId == action.FileId)?.Path
            ?? action.Path
            ?? item.Paths.FirstOrDefault(),
    };

    private static List<ReconcileAction> Decide(PlexItem item, Resolution resolution, PlanContext ctx)
    {
        if (resolution.Blocked)
            return [.. resolution.Reports];
        var matches = resolution.Matches;
        var ratingKey = item.RatingKey;
        var files = matches.Select(m => m.File).ToList();
        var matched = new Dictionary<int, string?>();
        foreach (var m in matches)
            matched.TryAdd(m.File.VideoId, m.Path);

        // AniDB and Shoko link a file to different episodes: we cannot tell which is right, so nothing is written
        // for this item, not even the Plex-only R1
        var mismatched = files.Where(f => EidMismatch(f, ctx.Snapshot)).DistinctBy(f => f.VideoId).ToList();
        if (mismatched.Count > 0)
            return mismatched.Select(f => Report(Rule.R4, Reasons.EidMismatch, ratingKey, f)).ToList();
        // The snapshot dropped episode rows of a multi-episode file these episodes belong to (this file or another
        // one), so whether AniDB has them watched is unknown: report, never write, not even the Plex-only R1
        var uncertain = files
            .Where(f => f.EpisodeIds.Any(ctx.UncertainEids.Contains))
            .DistinctBy(f => f.VideoId)
            .ToList();
        if (uncertain.Count > 0)
            return uncertain.Select(f => Report(Rule.R4, Reasons.SnapshotIncompleteMultiEpisode, ratingKey, f)).ToList();
        // Unwatched means never played: viewCount 0 with a history play is an item the user un-marked, which R1 must
        // not mark again and whose play still counts for R2/R3.
        var neverPlayed = item.ViewCount == 0 && ctx.History.GetValueOrDefault(ratingKey) is not { Count: > 0 };
        if (neverPlayed)
            return PlanR1(ratingKey, files.SelectMany(f => f.EpisodeIds).Distinct().Order().ToArray(), ctx.WatchState);
        var distinct = files.DistinctBy(f => f.VideoId).ToList();
        if (distinct.Count > 1)
            return distinct.Select(f => Report(Rule.R4, Reasons.MultiVersion, ratingKey, f)).ToList();
        // one row per Shoko video: several parts of the item can be locations of the same video
        return distinct
            .Select(f => PlanFile(item, f, matched[f.VideoId], ctx))
            .OfType<ReconcileAction>()
            .ToList();
    }

    /// <summary>Earliest date wins; equal dates go to the smallest rating key (independent of input order).</summary>
    private static bool IsEarlier(ReconcileAction candidate, ReconcileAction current)
    {
        if (current.When is null)
            return true;
        var byDate = candidate.When!.Value.CompareTo(current.When.Value);
        if (byDate != 0)
            return byDate < 0;
        return string.CompareOrdinal(candidate.RatingKey ?? "", current.RatingKey ?? "") < 0;
    }

    /// <summary>One SET per file_id (earliest date, remembering every item that planned one), one R1 per rating key.</summary>
    private static Merged Merge(List<ReconcileAction> actions)
    {
        var others = new List<ReconcileAction>();
        var bestSet = new Dictionary<int, ReconcileAction>();
        var order = new List<int>();
        var sources = new Dictionary<int, SortedSet<string>>();
        var seenR1 = new HashSet<string?>();
        foreach (var action in actions)
        {
            if (action.Kind == ActionKind.SetFileWatched)
            {
                if (action.FileId is not { } fileId || action.When is null)
                    throw new InvalidOperationException("SET action without file_id or date");
                if (!bestSet.TryGetValue(fileId, out var current))
                    order.Add(fileId);
                if (current is null || IsEarlier(action, current))
                    bestSet[fileId] = action;
                if (action.RatingKey is { } ratingKey)
                {
                    if (!sources.TryGetValue(fileId, out var keys))
                        sources[fileId] = keys = new SortedSet<string>(StringComparer.Ordinal);
                    keys.Add(ratingKey);
                }
            }
            else if (action.Kind != ActionKind.MarkPlexPlayed)
            {
                others.Add(action);
            }
            else if (seenR1.Add(action.RatingKey))
            {
                others.Add(action);
            }
        }
        var sets = order
            .Select(fileId => bestSet[fileId] with
            {
                SourceRatingKeys = sources.TryGetValue(fileId, out var keys) ? keys.ToArray() : EquatableArray<string>.Empty,
            })
            .ToList();
        return new Merged(sets, others);
    }

    /// <summary>
    /// R2 SETs of different files that share an eid conflict. Conflicts linked through shared eids form one group;
    /// the earliest SET of each group wins. Groups cannot affect each other (a winner only marks its own eids
    /// watched, and every R2 sharing one of them is in its group), so settling all groups in one pass gives the same
    /// result as settling one conflict per pass.
    /// </summary>
    private static List<ReconcileAction> R2ConflictWinners(IEnumerable<ReconcileAction> sets)
    {
        var r2 = sets.Where(a => a.Rule == Rule.R2).ToList();
        var filesByEid = new Dictionary<int, HashSet<int?>>();
        foreach (var action in r2)
        {
            foreach (var eid in action.Eids)
            {
                if (!filesByEid.TryGetValue(eid, out var fileIds))
                    filesByEid[eid] = fileIds = [];
                fileIds.Add(action.FileId);
            }
        }
        var conflicted = r2.Where(a => a.Eids.Any(e => filesByEid[e].Count > 1)).ToList();
        var parent = new Dictionary<int, int>();

        int Find(int x)
        {
            while (true)
            {
                if (!parent.TryGetValue(x, out var p))
                    parent[x] = p = x;
                if (p == x)
                    return x;
                var grandparent = parent.TryGetValue(p, out var gp) ? gp : p;
                parent[x] = grandparent;
                x = grandparent;
            }
        }

        foreach (var action in conflicted) // union each SET's eids into one group
        {
            var root = Find(action.Eids[0]);
            foreach (var eid in action.Eids.Skip(1))
                parent[Find(eid)] = root;
        }
        var best = new Dictionary<int, ReconcileAction>();
        foreach (var action in conflicted)
        {
            var group = Find(action.Eids[0]);
            if (!best.TryGetValue(group, out var current) || Earlier(action, current))
                best[group] = action;
        }
        return best.Values.OrderBy(a => a.When).ThenBy(a => a.FileId ?? 0).ToList();

        static bool Earlier(ReconcileAction a, ReconcileAction b)
        {
            var byDate = Nullable.Compare(a.When, b.When);
            return byDate != 0 ? byDate < 0 : (a.FileId ?? 0) < (b.FileId ?? 0);
        }
    }
}
