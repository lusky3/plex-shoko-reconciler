using System.Diagnostics;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Shared builders for planner-level tests (port of the helpers in PXAR's test_rules.py).</summary>
internal static class Plans
{
    public static readonly DateTimeOffset T1 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset T2 = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset T3 = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset T2025 = new(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Default Shoko import time (before every playback).</summary>
    public static readonly DateTimeOffset T0 = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static MyListSnapshotEntry Entry(int? fid, int? eid, DateTimeOffset? when) =>
        new(fid, eid, 1, when, "HDD", when is not null);

    public static ShokoVideoEntry Shoko(int fileId, int? fid, int[] eids, string path, bool manual = false, DateTimeOffset? created = null, bool noCreated = false) =>
        new(fileId, fid, eids, manual, new[] { path }, noCreated ? null : created ?? T0);

    public static PlexItem Item(string rk, string[] paths, int views = 1, DateTimeOffset? last = null, int section = 4, string? title = null) =>
        new(rk, section, paths, views, last, title);

    public static PlexItem Item(string rk, string path, int views = 1, DateTimeOffset? last = null, int section = 4) =>
        Item(rk, [path], views, last, section);

    public static Dictionary<string, IReadOnlyList<DateTimeOffset>> History(params (string Rk, DateTimeOffset[] Plays)[] rows) =>
        rows.ToDictionary(r => r.Rk, r => (IReadOnlyList<DateTimeOffset>)r.Plays);

    public static List<ReconcileAction> Sets(IEnumerable<ReconcileAction> actions) =>
        actions.Where(a => a.Kind == ActionKind.SetFileWatched).ToList();

    public static List<(Rule, string)> Reports(IEnumerable<ReconcileAction> actions) =>
        actions.Where(a => a.Kind == ActionKind.Report).Select(a => (a.Rule, a.Reason)).ToList();
}

internal sealed class Scenario
{
    public required List<PlexItem> Items { get; init; }
    public required List<ShokoVideoEntry> Files { get; init; }
    public List<MyListSnapshotEntry> Entries { get; init; } = [];
    public Dictionary<string, IReadOnlyList<DateTimeOffset>> History { get; set; } = [];
    public R2bPolicy Policy { get; init; } = R2bPolicy.Record;
    public bool Fresh { get; init; } = true;

    public MyListIndex MyList() => new(Entries);

    public IReadOnlyList<ReconcileAction> Run(
        IEnumerable<PathMapEntry>? map = null, IReadOnlySet<string>? r1Marked = null, IEnumerable<PendingWatch>? pending = null) =>
        ReconcilePlanner.Plan(Items, History, new PathMatcher(Files, map ?? []), MyList(), Policy, Fresh, r1Marked, pending);

    /// <summary>One Plex item (rk 'a') backed by file 1 (fid 12345, eid 50), plus a snapshot row for that file.</summary>
    public static Scenario Simple(
        List<PlexItem>? items = null,
        List<ShokoVideoEntry>? files = null,
        List<MyListSnapshotEntry>? entries = null,
        Dictionary<string, IReadOnlyList<DateTimeOffset>>? history = null,
        R2bPolicy policy = R2bPolicy.Record,
        bool fresh = true,
        bool noSnapshotRow = false)
    {
        var allEntries = new List<MyListSnapshotEntry>();
        if (!noSnapshotRow)
            allEntries.Add(Plans.Entry(12345, 50, null));
        allEntries.AddRange(entries ?? []);
        return new Scenario
        {
            Items = items ?? [Plans.Item("a", "/p/x.mkv", last: Plans.T2)],
            Files = files ?? [Plans.Shoko(1, 12345, [50], "/p/x.mkv")],
            Entries = allEntries,
            History = history ?? [],
            Policy = policy,
            Fresh = fresh,
        };
    }
}

public class ReconcilePlannerTests
{
    // ---- display title and path (report columns only) ----

    [Fact]
    public void ASetCarriesThePlexTitleAndTheMatchedShokoPath()
    {
        var scenario = Scenario.Simple(
            items: [Plans.Item("a", ["/plex/x.mkv"], last: Plans.T2, title: "Show S01E05 Pilot")],
            files: [Plans.Shoko(1, 12345, [50], "/shoko/x.mkv")]);

        var set = Assert.Single(scenario.Run(map: [new PathMapEntry("/plex", "/shoko")]));

        Assert.Equal(ActionKind.SetFileWatched, set.Kind);
        Assert.Equal(("Show S01E05 Pilot", "/shoko/x.mkv"), (set.Title, set.Path));
    }

    [Fact]
    public void AnItemWithoutAShokoFileIsReportedWithItsPlexPath()
    {
        var scenario = Scenario.Simple(
            items: [Plans.Item("a", ["/elsewhere/first.mkv", "/elsewhere/second.mkv"], last: Plans.T2, title: "Show S01E05")]);

        var report = Assert.Single(scenario.Run());

        Assert.Equal(Reasons.NoShokoMatch, report.Reason);
        Assert.Equal(("Show S01E05", "/elsewhere/first.mkv"), (report.Title, report.Path));
    }

    [Theory]
    [InlineData(true, Reasons.FilmNotInShoko)]
    [InlineData(false, Reasons.NoShokoMatch)]
    public void AFilmWithoutAShokoFileHasItsOwnReason(bool isFilm, string reason)
    {
        var scenario = Scenario.Simple(
            items: [Plans.Item("a", "/elsewhere/film.mkv", last: Plans.T2) with { IsFilm = isFilm }]);

        Assert.Equal([(Rule.R4, reason)], Plans.Reports(scenario.Run()));
    }

    [Fact]
    public void AFilmWithOneOfTwoFilesInShokoStillNeedsAttention()
    {
        var scenario = Scenario.Simple(
            items: [Plans.Item("a", ["/p/x.mkv", "/elsewhere/film.mkv"], last: Plans.T2) with { IsFilm = true }]);

        Assert.Equal([(Rule.R4, Reasons.NoShokoMatch)], Plans.Reports(scenario.Run()));
    }

    [Fact]
    public void AnR1MarkCarriesTheTitleAndThePlexPath()
    {
        var scenario = Scenario.Simple(
            items: [Plans.Item("a", ["/plex/x.mkv"], views: 0, title: "Show S01E05")],
            files: [Plans.Shoko(1, 12345, [50], "/shoko/x.mkv")],
            entries: [Plans.Entry(999, 50, Plans.T1)]);

        var mark = Assert.Single(scenario.Run(map: [new PathMapEntry("/plex", "/shoko")]));

        Assert.Equal(ActionKind.MarkPlexPlayed, mark.Kind);
        Assert.Equal(("Show S01E05", "/plex/x.mkv"), (mark.Title, mark.Path));
    }

    [Fact]
    public void AReportAboutAShokoFileCarriesThatFilesPath()
    {
        // Only the parent directory and file name agree, so the file is reported and never written.
        var scenario = Scenario.Simple(
            items: [Plans.Item("a", ["/plex/Show/x.mkv"], last: Plans.T2, title: "Show S01E05")],
            files: [Plans.Shoko(1, 12345, [50], "/other/Show/x.mkv")]);

        var report = Assert.Single(scenario.Run());

        Assert.Equal(Reasons.FallbackMatch, report.Reason);
        Assert.Equal(("Show S01E05", "/other/Show/x.mkv"), (report.Title, report.Path));
    }

    [Fact]
    public void AnItemWithoutMetadataHasNoTitleAndStillAPath()
    {
        var set = Assert.Single(Scenario.Simple().Run());

        Assert.Null(set.Title);
        Assert.Equal("/p/x.mkv", set.Path);
    }

    private static readonly DateTimeOffset T1 = Plans.T1, T2 = Plans.T2, T3 = Plans.T3, T2025 = Plans.T2025, T0 = Plans.T0;

    private static MyListSnapshotEntry Entry(int? fid, int? eid, DateTimeOffset? when) => Plans.Entry(fid, eid, when);

    private static ShokoVideoEntry Shoko(int fileId, int? fid, int[] eids, string path, bool manual = false, DateTimeOffset? created = null, bool noCreated = false) =>
        Plans.Shoko(fileId, fid, eids, path, manual, created, noCreated);

    private static PlexItem Item(string rk, string path, int views = 1, DateTimeOffset? last = null, int section = 4) =>
        Plans.Item(rk, path, views, last, section);

    private static PlexItem Item(string rk, string[] paths, int views = 1, DateTimeOffset? last = null, int section = 4) =>
        Plans.Item(rk, paths, views, last, section);

    private static Dictionary<string, IReadOnlyList<DateTimeOffset>> History(params (string, DateTimeOffset[])[] rows) => Plans.History(rows);

    private static List<ReconcileAction> Sets(IEnumerable<ReconcileAction> actions) => Plans.Sets(actions);

    private static List<(Rule, string)> Reports(IEnumerable<ReconcileAction> actions) => Plans.Reports(actions);

    private static Scenario Simple(
        List<PlexItem>? items = null,
        List<ShokoVideoEntry>? files = null,
        List<MyListSnapshotEntry>? entries = null,
        Dictionary<string, IReadOnlyList<DateTimeOffset>>? history = null,
        R2bPolicy policy = R2bPolicy.Record,
        bool fresh = true,
        bool noSnapshotRow = false) =>
        Scenario.Simple(items, files, entries, history, policy, fresh, noSnapshotRow);

    // ---- named scenarios ---------------------------------------------------------------------------------------

    private static Scenario SWipedManualRemark() => Simple(entries: [Entry(12345, 50, T2025)]);

    private static Scenario SReupload() => Simple(items: [Item("a", "/p/x.mkv", views: 0)], entries: [Entry(999, 50, T1)]);

    private static Scenario SNewWatch() => Simple(history: History(("a", [T2, T1])));

    private static Scenario SManualMark() => Simple(items: [Item("a", "/p/x.mkv", last: T3)]);

    private static Scenario SR3After() => Simple(entries: [Entry(999, 50, T1)], history: History(("a", [T3, T2])));

    private static Scenario SR3Before() => Simple(entries: [Entry(999, 50, T2)], history: History(("a", [T1])));

    private static Scenario SR3Manual() => Simple(entries: [Entry(999, 50, T1)]);

    private static Scenario SR3Ignore() =>
        Simple(entries: [Entry(999, 50, T1)], history: History(("a", [T3])), policy: R2bPolicy.Ignore);

    private static Scenario SStale() => Simple(
        items: [Item("a", "/p/x.mkv", last: T2), Item("b", "/p/y.mkv", views: 0)],
        files: [Shoko(1, 12345, [50], "/p/x.mkv"), Shoko(2, 777, [60], "/p/y.mkv")],
        entries: [Entry(888, 60, T1)],
        history: History(("a", [T2])),
        fresh: false);

    private static Scenario SStaleR3() => Simple(entries: [Entry(999, 50, T1)], history: History(("a", [T3])), fresh: false);

    private static Scenario SNoDate() => Simple(items: [Item("a", "/p/x.mkv", last: null)]);

    private static Scenario SManualLink() => Simple(
        files: [Shoko(1, null, [50], "/p/x.mkv", manual: true)],
        history: History(("a", [T2])),
        noSnapshotRow: true);

    private static Scenario SUnrecognised() => Simple(files: [Shoko(1, null, [50], "/p/x.mkv")]);

    private static Scenario SNoMatch() => Simple(items: [Item("a", "/nowhere/z.mkv")]);

    private static Scenario SAmbiguous() => Simple(
        items: [Item("a", "/q/Season 01/x.mkv")],
        files: [Shoko(1, 11, [50], "/r1/Season 01/x.mkv"), Shoko(2, 22, [51], "/r2/Season 01/x.mkv")]);

    private static Scenario SMultiPartialWatched() => Simple(
        files: [Shoko(1, 12345, [50, 51], "/p/x.mkv")],
        entries: [Entry(12345, 51, null), Entry(999, 50, T1)], // AniDB links the fid to both eids too
        history: History(("a", [T3])));

    private static Scenario SMultiPartialUnwatched() => Simple(
        items: [Item("a", "/p/x.mkv", views: 0)],
        files: [Shoko(1, 12345, [50, 51], "/p/x.mkv")],
        entries: [Entry(12345, 51, null), Entry(999, 50, T1)]); // AniDB links the fid to both eids too

    private static Scenario STwoLibraries() => new()
    {
        Items = [Item("a", "/p/x.mkv", last: T2), Item("b", "/p2/x.mkv", section: 5, last: T3)],
        Files = [new ShokoVideoEntry(1, 12345, new[] { 50 }, false, new[] { "/p/x.mkv", "/p2/x.mkv" }, T0)],
        Entries = [Entry(12345, 50, null)],
        History = History(("a", [T3]), ("b", [T1])),
    };

    private static Scenario SR1AlreadyFidWatched() => Simple(items: [Item("a", "/p/x.mkv", views: 0)], entries: [Entry(12345, 50, T1)]);

    private static Scenario STwoPathsOneItem() => Simple(
        items: [Item("a", ["/p/x.mkv", "/p/y.mkv"])],
        files: [Shoko(1, 12345, [50], "/p/x.mkv"), Shoko(2, 777, [60], "/p/y.mkv")],
        entries: [Entry(12345, 50, null), Entry(777, 60, null)],
        history: History(("a", [T1])));

    private static Scenario SSameFidReplayed() => Simple(entries: [Entry(12345, 50, T1)], history: History(("a", [T3])));

    private static Scenario SMultiVersion() => Simple(
        items: [Item("a", ["/p/x.mkv", "/p/x2.mkv"])],
        files: [Shoko(1, 12345, [50], "/p/x.mkv"), Shoko(2, 777, [50], "/p/x2.mkv")],
        entries: [Entry(12345, 50, null), Entry(777, 50, null)],
        history: History(("a", [T2])));

    private static Scenario SMultiVersionUnwatched() => Simple(
        items: [Item("a", ["/p/x.mkv", "/p/x2.mkv"], views: 0)],
        files: [Shoko(1, 12345, [50], "/p/x.mkv"), Shoko(2, 777, [50], "/p/x2.mkv")],
        entries: [Entry(999, 50, T1)]);

    private static Scenario SNotInSnapshot() => Simple(noSnapshotRow: true, entries: [Entry(999, 50, T1)], history: History(("a", [T3])));

    private static Scenario SUnknownFileAge() => Simple(
        files: [Shoko(1, 12345, [50], "/p/x.mkv", noCreated: true)], entries: [Entry(999, 50, T1)], history: History(("a", [T3])));

    private static Scenario SR3PlayBeforeCreated() => Simple(
        files: [Shoko(1, 12345, [50], "/p/x.mkv", created: T3)], entries: [Entry(999, 50, T1)], history: History(("a", [T2])));

    private static Scenario SR3PlayEqualsCutoff() => Simple(entries: [Entry(999, 50, T2)], history: History(("a", [T2])));

    private static readonly Dictionary<string, Func<Scenario>> AllScenarios = new()
    {
        [nameof(SWipedManualRemark)] = SWipedManualRemark,
        [nameof(SReupload)] = SReupload,
        [nameof(SNewWatch)] = SNewWatch,
        [nameof(SManualMark)] = SManualMark,
        [nameof(SR3After)] = SR3After,
        [nameof(SR3Before)] = SR3Before,
        [nameof(SR3Manual)] = SR3Manual,
        [nameof(SR3Ignore)] = SR3Ignore,
        [nameof(SStale)] = SStale,
        [nameof(SStaleR3)] = SStaleR3,
        [nameof(SNoDate)] = SNoDate,
        [nameof(SManualLink)] = SManualLink,
        [nameof(SUnrecognised)] = SUnrecognised,
        [nameof(SNoMatch)] = SNoMatch,
        [nameof(SAmbiguous)] = SAmbiguous,
        [nameof(SMultiPartialWatched)] = SMultiPartialWatched,
        [nameof(SMultiPartialUnwatched)] = SMultiPartialUnwatched,
        [nameof(STwoLibraries)] = STwoLibraries,
        [nameof(SR1AlreadyFidWatched)] = SR1AlreadyFidWatched,
        [nameof(STwoPathsOneItem)] = STwoPathsOneItem,
        [nameof(SSameFidReplayed)] = SSameFidReplayed,
        [nameof(SMultiVersion)] = SMultiVersion,
        [nameof(SMultiVersionUnwatched)] = SMultiVersionUnwatched,
        [nameof(SNotInSnapshot)] = SNotInSnapshot,
        [nameof(SUnknownFileAge)] = SUnknownFileAge,
        [nameof(SR3PlayBeforeCreated)] = SR3PlayBeforeCreated,
        [nameof(SR3PlayEqualsCutoff)] = SR3PlayEqualsCutoff,
    };

    public static TheoryData<string> ScenarioNames() => new(AllScenarios.Keys);

    // ---- tests -------------------------------------------------------------------------------------------------

    [Fact]
    public void PlexWipedManualRemarkSameFileNoWrite() => Assert.Empty(SWipedManualRemark().Run());

    [Fact]
    public void ReuploadDifferentReleaseMarksPlexOnly()
    {
        var acts = SReupload().Run();
        Assert.Equal([(ActionKind.MarkPlexPlayed, Rule.R1)], acts.Select(a => (a.Kind, a.Rule)));
        var a = acts[0];
        Assert.Equal(("a", (int?)null, (int?)null, (EquatableArray<int>)new[] { 50 }, (DateTimeOffset?)null, "anidb_episode_watched"),
            (a.RatingKey, a.FileId, a.Fid, a.Eids, a.When, a.Reason));
    }

    [Fact]
    public void NewWatchRecordsExactFidWithFirstPlayback()
    {
        var a = Assert.Single(SNewWatch().Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, (int?)12345, (int?)1, (DateTimeOffset?)T1, "a"), (a.Kind, a.Rule, a.Fid, a.FileId, a.When, a.RatingKey));
        Assert.Equal(((EquatableArray<int>)new[] { 50 }, "new_watch"), (a.Eids, a.Reason));
    }

    [Fact]
    public void ManualMarkNewEpisodeUsesLastViewedAt()
    {
        var a = Assert.Single(SManualMark().Run());
        Assert.Equal((Rule.R2, (DateTimeOffset?)T3, (int?)12345), (a.Rule, a.When, a.Fid));
    }

    [Fact]
    public void R3RecordRequiresPlaybackAfterAnidbWatch()
    {
        var a = Assert.Single(SR3After().Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R3, (DateTimeOffset?)T2, (int?)12345, "rewatch_new_release"), (a.Kind, a.Rule, a.When, a.Fid, a.Reason));
        var acts = SR3Before().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
    }

    [Fact]
    public void R3ManualMarkNeverRecords()
    {
        var acts = SR3Manual().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
    }

    [Fact]
    public void R3IgnorePolicy()
    {
        var acts = SR3Ignore().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "ignore_policy")], Reports(acts));
    }

    [Fact]
    public void StaleSnapshotDefersR2ButNotR1()
    {
        var acts = SStale().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(ActionKind.Report, Rule.R4, "a"), (ActionKind.MarkPlexPlayed, Rule.R1, "b")], acts.Select(a => (a.Kind, a.Rule, a.RatingKey!)));
        Assert.Equal("stale_snapshot", acts[0].Reason);
        Assert.Equal(((int?)1, (int?)12345, (DateTimeOffset?)T2), (acts[0].FileId, acts[0].Fid, acts[0].When));
    }

    [Fact]
    public void StaleSnapshotDefersR3()
    {
        var acts = SStaleR3().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "stale_snapshot")], Reports(acts));
    }

    [Fact]
    public void NoDateReports()
    {
        var acts = SNoDate().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "no_date")], Reports(acts));
    }

    [Fact]
    public void ManualLinkAndUnrecognisedReportOnly()
    {
        var set = Assert.Single(SManualLink().Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, (int?)null, true, "new_watch"), (set.Kind, set.Rule, set.Fid, set.ManualLink, set.Reason));
        Assert.Equal([(ActionKind.Report, Rule.R4, "unrecognised")], SUnrecognised().Run().Select(a => (a.Kind, a.Rule, a.Reason)));
    }

    private static Scenario ManualLinkScenario(
        int[]? eids = null, int views = 1, Dictionary<string, IReadOnlyList<DateTimeOffset>>? history = null,
        List<MyListSnapshotEntry>? entries = null, DateTimeOffset? last = null) =>
        Simple(
            items: [Item("a", "/p/x.mkv", views: views, last: last ?? T2)],
            files: [Shoko(1, null, eids ?? [50], "/p/x.mkv", manual: true)],
            entries: entries,
            history: history ?? History(("a", [T2])),
            noSnapshotRow: true);

    [Fact]
    public void ManualLinkPlayedWithNoWatchedEpisodePlansR2()
    {
        var set = Assert.Single(ManualLinkScenario().Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, (int?)null, true, "new_watch"), (set.Kind, set.Rule, set.Fid, set.ManualLink, set.Reason));
    }

    [Fact]
    public void ManualLinkNeverPlayedWithAllGenericEntriesWatchedPlansR1()
    {
        var acts = ManualLinkScenario(eids: [50, 51], views: 0, history: History(),
            entries: [Entry(null, 50, T1), Entry(null, 51, T1)]).Run();
        var mark = Assert.Single(acts);
        Assert.Equal(ActionKind.MarkPlexPlayed, mark.Kind);
    }

    [Fact]
    public void ManualLinkPlayedAndAllEpisodesWatchedPlansNothing() =>
        Assert.Empty(ManualLinkScenario(entries: [Entry(null, 50, T1)]).Run());

    [Fact]
    public void ManualLinkPartiallyWatchedReportsPartialEpisode()
    {
        var acts = ManualLinkScenario(eids: [50, 51], entries: [Entry(null, 50, T1)]).Run();
        Assert.Equal([(Rule.R4, "partial_episode")], Reports(acts));
        Assert.Empty(Sets(acts));
    }

    [Fact]
    public void ManualLinkNeverPlansR3()
    {
        var acts = ManualLinkScenario(history: History(("a", [T3])), entries: [Entry(null, 50, T1)]).Run();
        Assert.Empty(Sets(acts));
    }

    [Fact]
    public void ManualLinkPendingLedgerSetCountsAsWatched()
    {
        var acts = ManualLinkScenario().Run(pending: [new PendingWatch(1, null, new[] { 50 }, T2)]);
        Assert.Empty(Sets(acts));
    }

    [Fact]
    public void ManualLinkBesideRecognisedFileReportsMultiVersion()
    {
        var sc = Simple(
            items: [Item("a", ["/p/x.mkv", "/p/x2.mkv"])],
            files: [Shoko(1, null, [50], "/p/x.mkv", manual: true), Shoko(2, 777, [50], "/p/x2.mkv")],
            entries: [Entry(777, 50, null)],
            history: History(("a", [T2])),
            noSnapshotRow: true);
        var acts = sc.Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "multi_version"), (Rule.R4, "multi_version")], Reports(acts));
    }

    [Fact]
    public void UnmatchedAndAmbiguousPathsReportOnly()
    {
        Assert.Equal([(Rule.R4, "no_shoko_match")], Reports(SNoMatch().Run()));
        Assert.Equal([(Rule.R4, "ambiguous_path")], Reports(SAmbiguous().Run()));
    }

    [Fact]
    public void MultiEpisodePartialReports()
    {
        Assert.Equal([(Rule.R4, "partial_episode")], Reports(SMultiPartialWatched().Run()));
        Assert.Equal([(Rule.R4, "partial_episode")], Reports(SMultiPartialUnwatched().Run()));
    }

    [Fact]
    public void FileWithNoEpisodesIsNeverMarkedPlayed()
    {
        var sc = Simple(items: [Item("a", "/p/x.mkv", views: 0)], files: [Shoko(1, 12345, [], "/p/x.mkv")]);
        Assert.Equal([(Rule.R4, "no_episodes")], Reports(sc.Run()));
    }

    [Fact]
    public void SameFileTwoLibrariesOneWriteEarliestDate()
    {
        var acts = STwoLibraries().Run();
        var a = Assert.Single(Sets(acts));
        Assert.Equal(((int?)1, (DateTimeOffset?)T1, "b"), (a.FileId, a.When, a.RatingKey)); // earliest item is not first in input
        Assert.Single(acts);
        Assert.Equal(new[] { "a", "b" }, a.SourceRatingKeys);
    }

    [Fact]
    public void PlexUnwatchedWithFidWatchedOnAnidbMarksPlexPlayed()
    {
        Assert.Equal([(ActionKind.MarkPlexPlayed, Rule.R1)], SR1AlreadyFidWatched().Run().Select(a => (a.Kind, a.Rule)));
    }

    // --- viewCount 0 with a history play: the user un-marked an item they did play, so it is not "unwatched" ---

    [Fact]
    public void UnmarkedItemWithHistoryIsNotMarkedPlayedAgain()
    {
        var acts = Simple(
            items: [Item("a", "/p/x.mkv", views: 0)],
            entries: [Entry(12345, 50, T1)],
            history: History(("a", [T2]))).Run();
        Assert.Empty(acts); // no R1; the file itself is watched on AniDB, so no SET either
    }

    [Fact]
    public void UnmarkedItemWithHistoryGoesThroughTheRewatchGateNotR1()
    {
        var sc = SReupload(); // episode watched on AniDB through another release at T1
        sc.History = History(("a", [T2]));
        var acts = sc.Run();
        Assert.DoesNotContain(acts, a => a.Kind == ActionKind.MarkPlexPlayed);
        var set = Assert.Single(Sets(acts));
        Assert.Equal((Rule.R3, (DateTimeOffset?)T2, (int?)0), (set.Rule, set.When, set.PlexViewCount));
    }

    [Fact]
    public void UnmarkedItemWithHistoryRecordsThePlayWhenAnidbIsUnwatched()
    {
        var acts = Simple(items: [Item("a", "/p/x.mkv", views: 0)], history: History(("a", [T2, T1]))).Run();
        var set = Assert.Single(acts);
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, (DateTimeOffset?)T1), (set.Kind, set.Rule, set.When));
    }

    [Fact]
    public void UnwatchedItemWithAnEmptyHistoryRowStillFollowsR1()
    {
        var sc = SReupload();
        sc.History = History(("a", []));
        Assert.Equal([ActionKind.MarkPlexPlayed], sc.Run().Select(a => a.Kind));
    }

    [Fact]
    public void OutputSortedByRatingKeyThenFileId()
    {
        Assert.Equal([("a", (int?)1), ("a", (int?)2)], STwoPathsOneItem().Run().Select(a => (a.RatingKey!, a.FileId)));
        var mixed = new Scenario
        {
            Items = [Item("b", "/p/y.mkv", views: 0), Item("a", "/p/x.mkv", last: T2)],
            Files = [Shoko(1, 12345, [50], "/p/x.mkv"), Shoko(2, 777, [60], "/p/y.mkv")],
            Entries = [Entry(12345, 50, null), Entry(1, 60, T1)],
        };
        Assert.Equal(["a", "b"], mixed.Run().Select(a => a.RatingKey!));
    }

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public void NeverEmitsUnwatch(string name)
    {
        var sc = AllScenarios[name]();
        var ml = sc.MyList();
        foreach (var a in sc.Run())
        {
            Assert.Contains(a.Kind, new[] { ActionKind.MarkPlexPlayed, ActionKind.SetFileWatched, ActionKind.Report });
            if (a.Kind == ActionKind.SetFileWatched)
                Assert.False(ml.FidWatched(a.Fid));
        }
    }

    [Fact]
    public void SameFidReplayedNoWrite() => Assert.Empty(SSameFidReplayed().Run());

    [Fact]
    public void MultiVersionReportsEachFileAndNeverSets()
    {
        var acts = SMultiVersion().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "multi_version", (int?)1), (Rule.R4, "multi_version", (int?)2)], acts.Select(a => (a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void AnItemWhoseTwoPartsAreLocationsOfOneShokoVideoIsReportedOnce()
    {
        // One Shoko video at two locations, and a Plex item with both as its parts. One of the video's two episodes
        // is watched, so the plan is a report row: there must be one, not one per part.
        var scenario = new Scenario
        {
            Items = [Item("a", ["/p/x.mkv", "/p2/x.mkv"], last: T3)],
            Files = [new ShokoVideoEntry(1, 12345, new[] { 50, 51 }, false, new[] { "/p/x.mkv", "/p2/x.mkv" }, T0)],
            Entries = [Entry(12345, 50, null), Entry(12345, 51, null), Entry(999, 50, T1)],
            History = History(("a", [T3])),
        };

        var report = Assert.Single(scenario.Run());

        Assert.Equal((ActionKind.Report, Reasons.PartialEpisode, (int?)1), (report.Kind, report.Reason, report.FileId));
    }

    [Fact]
    public void AnItemWhoseTwoPartsAreLocationsOfOneShokoVideoIsSetOnce()
    {
        var scenario = new Scenario
        {
            Items = [Item("a", ["/p/x.mkv", "/p2/x.mkv"], last: T2)],
            Files = [new ShokoVideoEntry(1, 12345, new[] { 50 }, false, new[] { "/p/x.mkv", "/p2/x.mkv" }, T0)],
            Entries = [Entry(12345, 50, null)],
            History = History(("a", [T2])),
        };

        var set = Assert.Single(scenario.Run());

        Assert.Equal((ActionKind.SetFileWatched, (int?)1, T2), (set.Kind, set.FileId, set.When!.Value));
    }

    [Fact]
    public void MultiVersionUnwatchedStillAllowsR1()
    {
        Assert.Equal([(ActionKind.MarkPlexPlayed, Rule.R1)], SMultiVersionUnwatched().Run().Select(a => (a.Kind, a.Rule)));
    }

    [Fact]
    public void NotInSnapshotReportsNoWrite()
    {
        var acts = SNotInSnapshot().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "not_in_snapshot")], Reports(acts));
    }

    [Fact]
    public void UnknownFileAgeBlocksR3()
    {
        var acts = SUnknownFileAge().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "unknown_file_age")], Reports(acts));
    }

    [Fact]
    public void R3PlayBeforeFileCreatedExcluded()
    {
        var acts = SR3PlayBeforeCreated().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
    }

    [Fact]
    public void R3PlayEqualToCutoffExcluded()
    {
        var acts = SR3PlayEqualsCutoff().Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
    }

    [Fact]
    public void ScenariosCoverAllActionKinds()
    {
        var kinds = AllScenarios.Values.SelectMany(b => b().Run()).Select(a => a.Kind).ToHashSet();
        // Resume positions are not planned here (PositionSync).
        Assert.True(kinds.SetEquals(Enum.GetValues<ActionKind>().Except([ActionKind.CopyPosition])));
    }

    // --- items the reconciler marked played (R1) never use lastViewedAt as an AniDB date ---

    [Fact]
    public void R1MarkedItemWithoutHistoryReportsNotSets()
    {
        var sc = Simple(items: [Item("a", "/p/x.mkv", last: T3)]);
        var acts = sc.Run(r1Marked: new HashSet<string> { "a" });
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "plex_marked_by_reconciler")], Reports(acts));
    }

    [Fact]
    public void R1MarkedItemWithHistoryUsesHistoryOnly()
    {
        var sc = Simple(items: [Item("a", "/p/x.mkv", last: T3)], history: History(("a", [T2])));
        var a = Assert.Single(Sets(sc.Run(r1Marked: new HashSet<string> { "a" })));
        Assert.Equal((Rule.R2, (DateTimeOffset?)T2), (a.Rule, a.When));
    }

    // --- applied SETs not yet in the snapshot count as watched ---

    [Fact]
    public void PendingFidIsTreatedAsWatched()
    {
        var pending = new[] { new PendingWatch(1, 12345, new[] { 50 }, T1) };
        Assert.Empty(SNewWatch().Run(pending: pending));
    }

    [Fact]
    public void PendingEidGatesNewFileThroughR3()
    {
        // file 2 (fid 777) replaced file 1 for the same episode; file 1's SET (T1) is applied but not in the snapshot yet
        var sc = Simple(
            items: [Item("a", "/p/x2.mkv", last: T2)],
            files: [Shoko(2, 777, [50], "/p/x2.mkv")],
            entries: [Entry(777, 50, null)],
            history: History(("a", [T1])));
        var pending = new[] { new PendingWatch(1, 12345, new[] { 50 }, T1) };
        var acts = sc.Run(pending: pending);
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
        // a real play after the pending date is a legitimate R3
        sc.History = History(("a", [T1, T3]));
        var a = Assert.Single(Sets(sc.Run(pending: pending)));
        Assert.Equal((Rule.R3, (int?)2, (DateTimeOffset?)T3), (a.Rule, a.FileId, a.When));
    }

    [Fact]
    public void TwoFidsSameEpisodeOneRunOnlyOneR2()
    {
        var sc = new Scenario
        {
            Items = [Item("a", "/p/x.mkv", last: T2), Item("b", "/p2/y.mkv", section: 5, last: T1)],
            Files = [Shoko(1, 11, [50], "/p/x.mkv"), Shoko(2, 22, [50], "/p2/y.mkv")],
            Entries = [Entry(11, 50, null), Entry(22, 50, null)],
            History = History(("a", [T2]), ("b", [T1])),
        };
        Assert.Equal([(Rule.R3, (int?)1, (DateTimeOffset?)T2), (Rule.R2, (int?)2, (DateTimeOffset?)T1)], Sets(sc.Run()).Select(a => (a.Rule, a.FileId, a.When)));
        // without a real play after the first file's date, the second file is not written
        sc.History = History(("b", [T1]));
        var acts = sc.Run();
        Assert.Equal([(Rule.R2, (int?)2)], Sets(acts).Select(a => (a.Rule, a.FileId)));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
    }

    // --- R4 eid_mismatch: AniDB (snapshot) and Shoko disagree about a file's episodes ---

    [Fact]
    public void EidMismatchBlocksR2()
    {
        var acts = Simple(noSnapshotRow: true, entries: [Entry(12345, 51, null)], history: History(("a", [T1]))).Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "eid_mismatch")], Reports(acts));
        Assert.Equal(((int?)1, (int?)12345), (acts[0].FileId, acts[0].Fid));
    }

    // A manual link's AniDB file id is ignored, so what the MyList holds for that id cannot make it a mismatch
    // or an incomplete snapshot.
    [Fact]
    public void AManualLinkWithAFileIdIsNeverAnEidMismatch()
    {
        var acts = Simple(
            items: [Item("a", "/p/x.mkv", views: 1, last: T2)],
            files: [Shoko(1, 12345, [50], "/p/x.mkv", manual: true)],
            entries: [Entry(12345, 51, null)],
            history: History(("a", [T2])),
            noSnapshotRow: true).Run();
        Assert.Empty(Reports(acts));
        var set = Assert.Single(Sets(acts));
        Assert.Equal((Rule.R2, true), (set.Rule, set.ManualLink));
    }

    [Fact]
    public void AManualLinkWithAFileIdIsNeverSnapshotIncomplete()
    {
        var acts = Simple(
            items: [Item("a", "/p/x.mkv", views: 1, last: T2)],
            files: [Shoko(1, 12345, [50, 51], "/p/x.mkv", manual: true)],
            entries: [Entry(12345, 51, null)],
            history: History(("a", [T2])),
            noSnapshotRow: true).Run();
        Assert.Empty(Reports(acts));
        Assert.Equal(Rule.R2, Assert.Single(Sets(acts)).Rule);
    }

    [Fact]
    public void EidMismatchBlocksR3()
    {
        var acts = Simple(noSnapshotRow: true, entries: [Entry(12345, 51, null), Entry(999, 50, T1)], history: History(("a", [T3]))).Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "eid_mismatch")], Reports(acts));
    }

    [Fact]
    public void EidSupersetInSnapshotIsMismatch()
    {
        var sc = Simple(entries: [Entry(12345, 51, null)], history: History(("a", [T1]))); // snapshot {50, 51}, Shoko {50}
        Assert.Equal([(Rule.R4, "eid_mismatch")], Reports(sc.Run()));
    }

    [Fact]
    public void SnapshotWithoutEidForFidIsNotAMismatch()
    {
        var a = Assert.Single(Simple(noSnapshotRow: true, entries: [Entry(12345, null, null)], history: History(("a", [T1]))).Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, (int?)1), (a.Kind, a.Rule, a.FileId));
    }

    [Fact]
    public void MultiEpisodeFileWithMatchingEidsSets()
    {
        var a = Assert.Single(Simple(files: [Shoko(1, 12345, [50, 51], "/p/x.mkv")], entries: [Entry(12345, 51, null)], history: History(("a", [T1]))).Run());
        Assert.Equal((Rule.R2, (EquatableArray<int>)new[] { 50, 51 }), (a.Rule, a.Eids));
    }

    // --- snapshot_incomplete_multi_episode: Shoko's MyList cache keeps one row per MyList id, so a file covering two
    // episodes can show up with only one of them ---

    [Fact]
    public void AMultiEpisodeFileTheSnapshotOnlyPartlyHoldsIsReportedNotMismatched()
    {
        // L-1, L-2: snapshot {2}, Shoko {1, 2}, and Plex has a play
        var sc = new Scenario
        {
            Items = [Item("a", "/p/x.mkv", last: T2)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv")],
            Entries = [Entry(100, 2, null)],
            History = History(("a", [T1])),
        };
        var report = Assert.Single(sc.Run());
        Assert.Equal(
            (ActionKind.Report, Rule.R4, "snapshot_incomplete_multi_episode", (int?)1, (int?)100),
            (report.Kind, report.Rule, report.Reason, report.FileId, report.Fid));
    }

    [Fact]
    public void AMultiEpisodeFileTheSnapshotOnlyPartlyHoldsGetsNoR1()
    {
        // L-3: the kept row is watched, Plex has never played the item
        var sc = new Scenario
        {
            Items = [Item("a", "/p/x.mkv", views: 0)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv")],
            Entries = [Entry(100, 2, T1), Entry(999, 1, T1)],
        };
        Assert.Equal(
            [(ActionKind.Report, Rule.R4, "snapshot_incomplete_multi_episode", (int?)1)],
            sc.Run().Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void AnotherFileOfAnEpisodeWatchedOnlyThroughTheDroppedRowIsReportOnly()
    {
        // L-3: file 1 (eids 1 and 2) is watched on AniDB, but the cache dropped its eid 1 row, so eid 1 looks
        // unwatched. File 2 (eid 1 only) has a Plex play, which must not become an R2. File 1 has no Plex item.
        var sc = new Scenario
        {
            Items = [Item("b", "/p/y.mkv", last: T2)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv"), Shoko(2, 200, [1], "/p/y.mkv")],
            Entries = [Entry(100, 2, T1), Entry(200, 1, null)],
            History = History(("b", [T2])),
        };
        var acts = sc.Run();
        Assert.Empty(Sets(acts));
        Assert.Equal(
            [(ActionKind.Report, Rule.R4, "snapshot_incomplete_multi_episode", (int?)2)],
            acts.Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void AMultiEpisodeFileTheSnapshotFullyHoldsPlansAsBefore()
    {
        // snapshot {1, 2} equal to Shoko's
        var sc = new Scenario
        {
            Items = [Item("a", "/p/x.mkv", last: T2)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv")],
            Entries = [Entry(100, 1, null), Entry(100, 2, null)],
            History = History(("a", [T1])),
        };
        var set = Assert.Single(sc.Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, "new_watch", (int?)1), (set.Kind, set.Rule, set.Reason, set.FileId));
    }

    [Fact]
    public void DisjointEpisodeSetsOfAMultiEpisodeFileStayAMismatch()
    {
        // L-2: snapshot {3}, Shoko {1, 2}
        var sc = new Scenario
        {
            Items = [Item("a", "/p/x.mkv", last: T2)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv")],
            Entries = [Entry(100, 3, null)],
            History = History(("a", [T1])),
        };
        var acts = sc.Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "eid_mismatch")], Reports(acts));
    }

    [Fact]
    public void AFullReadOfAMultiEpisodeFilePlansTheOtherFileAsBefore()
    {
        // L-4: the same library as the dropped-row case, with the eid 1 row present (a fresh fetch from AniDB). Eid 1
        // is watched through file 1 at T1, so file 2's later play is a gated re-watch.
        var sc = new Scenario
        {
            Items = [Item("b", "/p/y.mkv", last: T2)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv"), Shoko(2, 200, [1], "/p/y.mkv")],
            Entries = [Entry(100, 1, T1), Entry(100, 2, T1), Entry(200, 1, null)],
            History = History(("b", [T2])),
        };
        var set = Assert.Single(sc.Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R3, (int?)2, (DateTimeOffset?)T2), (set.Kind, set.Rule, set.FileId, set.When));
    }

    [Fact]
    public void AnItemWithSeveralPartsIsReportOnlyWhenOnePartTouchesAnUncertainEpisode()
    {
        // L-3: never played in Plex, every episode looks watched on AniDB, so without the rule this is an R1 mark.
        // Only part 1 (file 1, snapshot {2} of {1, 2}) touches an uncertain episode; part 2 (file 2, eid 5) does not.
        var sc = new Scenario
        {
            Items = [Item("a", ["/p/x1.mkv", "/p/x2.mkv"], views: 0)],
            Files = [Shoko(1, 100, [1, 2], "/p/x1.mkv"), Shoko(2, 200, [5], "/p/x2.mkv")],
            Entries = [Entry(100, 2, T1), Entry(999, 1, T1), Entry(200, 5, T1)],
        };
        Assert.Equal(
            [(ActionKind.Report, Rule.R4, "snapshot_incomplete_multi_episode", (int?)1)],
            sc.Run().Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void AFileSharingOnlySomeEpisodesWithTheUncertainSetIsReportOnly()
    {
        // File 1 (eids 1 and 2, snapshot {2}) makes eids {1, 2} uncertain. File 2 has eids {2, 3} and its snapshot
        // rows are complete, but it shares eid 2 with the uncertain set, so its play must not become a write.
        var sc = new Scenario
        {
            Items = [Item("b", "/p/y.mkv", last: T2)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv"), Shoko(2, 200, [2, 3], "/p/y.mkv")],
            Entries = [Entry(100, 2, T1), Entry(200, 2, null), Entry(200, 3, null)],
            History = History(("b", [T2])),
        };
        var acts = sc.Run();
        Assert.Empty(Sets(acts));
        Assert.Equal(
            [(ActionKind.Report, Rule.R4, "snapshot_incomplete_multi_episode", (int?)2)],
            acts.Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void AnEidMismatchOnAnItemWinsOverAnUncertainEpisodeOnTheSameItem()
    {
        // Part 1 (file 1, eid 5) is a real mismatch: AniDB links fid 100 to eid 9. Part 2 (file 2, eid 1) touches an
        // uncertain episode, because file 3 (eids 1 and 2, snapshot {2}) is snapshot incomplete. Step 7 comes first.
        var sc = new Scenario
        {
            Items = [Item("a", ["/p/x1.mkv", "/p/x2.mkv"], views: 0)],
            Files = [Shoko(1, 100, [5], "/p/x1.mkv"), Shoko(2, 200, [1], "/p/x2.mkv"), Shoko(3, 300, [1, 2], "/p/z.mkv")],
            Entries = [Entry(100, 9, T1), Entry(200, 1, T1), Entry(300, 2, T1)],
        };
        Assert.Equal(
            [(ActionKind.Report, Rule.R4, "eid_mismatch", (int?)1)],
            sc.Run().Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void ALedgerPendingWatchOfAnUncertainEpisodeDoesNotLetAWriteThrough()
    {
        // The ledger holds an applied watch of eid 1 (file 3, T1) that the snapshot does not show yet. That makes
        // eid 1 count as watched, which would gate file 2's later play as an R3; eid 1 is uncertain, so no write.
        var sc = new Scenario
        {
            Items = [Item("b", "/p/y.mkv", last: T2)],
            Files = [Shoko(1, 100, [1, 2], "/p/x.mkv"), Shoko(2, 200, [1], "/p/y.mkv")],
            Entries = [Entry(100, 2, T1), Entry(200, 1, null)],
            History = History(("b", [T2])),
        };
        var acts = sc.Run(pending: [new PendingWatch(3, 300, new[] { 1 }, T1)]);
        Assert.Empty(Sets(acts));
        Assert.Equal(
            [(ActionKind.Report, Rule.R4, "snapshot_incomplete_multi_episode", (int?)2)],
            acts.Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void UncertainEidsHoldsTheEpisodesOfPartlyHeldMultiEpisodeFilesOnly()
    {
        var files = new[]
        {
            Shoko(1, 100, [1, 2], "/p/a.mkv"), // snapshot {2}: strict subset
            Shoko(2, 200, [3, 4], "/p/b.mkv"), // snapshot {3, 4}: full
            Shoko(3, 300, [5, 6], "/p/c.mkv"), // snapshot {7}: disjoint, a mismatch
            Shoko(4, 400, [8], "/p/d.mkv"), // single episode
            Shoko(5, 500, [9, 10], "/p/e.mkv"), // fid not in the snapshot
            Shoko(6, 600, [11, 12], "/p/f.mkv"), // fid in the snapshot without an episode
        };
        var snapshot = new MyListIndex(
        [
            Entry(100, 2, null), Entry(200, 3, null), Entry(200, 4, null), Entry(300, 7, null), Entry(400, 8, null),
            Entry(600, null, null),
        ]);
        Assert.Equal([1, 2], ReconcilePlanner.UncertainEids(files, snapshot).Order());
    }

    [Fact]
    public void UncertainEidsIsEmptyForAFullRead()
    {
        var files = new[] { Shoko(1, 100, [1, 2], "/p/a.mkv"), Shoko(2, 200, [1], "/p/b.mkv") };
        var snapshot = new MyListIndex([Entry(100, 1, T1), Entry(100, 2, T1), Entry(200, 1, null)]);
        Assert.Empty(ReconcilePlanner.UncertainEids(files, snapshot));
    }

    [Fact]
    public void SetDedupeTieBreaksOnSmallestRatingKeyRegardlessOfOrder()
    {
        var files = new List<ShokoVideoEntry> { new(1, 12345, new[] { 50 }, false, new[] { "/p/x.mkv", "/p2/x.mkv" }, T0) };
        var a = Item("a", "/p/x.mkv", last: T2);
        var b = Item("b", "/p2/x.mkv", section: 5, last: T2);
        foreach (var items in new[] { new List<PlexItem> { a, b }, [b, a] })
        {
            var sc = new Scenario { Items = items, Files = files, Entries = [Entry(12345, 50, null)], History = History(("a", [T1]), ("b", [T1])) };
            var s = Assert.Single(Sets(sc.Run()));
            Assert.Equal(("a", (DateTimeOffset?)T1), (s.RatingKey, s.When));
        }
    }

    [Fact]
    public void PlanRejectsUnknownR2bPolicy()
    {
        var sc = SNewWatch();
        var ex = Assert.Throws<ArgumentException>(() =>
            ReconcilePlanner.Plan(sc.Items, sc.History, new PathMatcher(sc.Files, []), sc.MyList(), (R2bPolicy)42, true));
        Assert.Contains("r2b_policy", ex.Message);
    }

    [Fact]
    public void ManyConflictsAreSettledInOneReplanningPass()
    {
        // Replanning settles every independent same-episode conflict per pass (not one per pass).
        const int n = 1500;
        var items = new List<PlexItem>();
        var files = new List<ShokoVideoEntry>();
        var entries = new List<MyListSnapshotEntry>();
        var history = new Dictionary<string, IReadOnlyList<DateTimeOffset>>();
        for (var i = 0; i < n; i++)
        {
            var eid = 10_000 + i;
            foreach (var (k, when) in new[] { (0, T1), (1, T2) })
            {
                var fid = 2 * i + k + 1;
                var rk = $"r{i}-{k}";
                var path = $"/p/{i}/{k}.mkv";
                files.Add(Shoko(fid, fid, [eid], path));
                entries.Add(Entry(fid, eid, null));
                items.Add(Item(rk, path, last: when));
                history[rk] = [when];
            }
        }
        var sc = new Scenario { Items = items, Files = files, Entries = entries, History = history };
        var acts = ReconcilePlanner.Plan(
            sc.Items, sc.History, new PathMatcher(sc.Files, []), sc.MyList(), sc.Policy, sc.Fresh, null, null, out var passes);
        Assert.Equal(2, passes); // one pass that finds all 1500 conflicts, one that finds none left
        // per episode: the earlier file gets R2, the later one an R3 gated on the earlier date
        var expected = Enumerable.Range(0, n).SelectMany(_ => new[] { (Rule.R2, (DateTimeOffset?)T1), (Rule.R3, (DateTimeOffset?)T2) });
        Assert.Equal(expected, Sets(acts).Select(a => (a.Rule, a.When)));
        Assert.Empty(Reports(acts));
    }

    // --- R3 that relies on an R2 planned in the same run carries that dependency ---

    [Fact]
    public void R3DependsOnR2PlannedInSameRun()
    {
        var sc = new Scenario
        {
            Items = [Item("a", "/p/x.mkv", last: T2), Item("b", "/p2/y.mkv", section: 5, last: T1)],
            Files = [Shoko(1, 11, [50], "/p/x.mkv"), Shoko(2, 22, [50], "/p2/y.mkv")],
            Entries = [Entry(11, 50, null), Entry(22, 50, null)],
            History = History(("a", [T2]), ("b", [T1])),
        };
        var deps = Sets(sc.Run()).ToDictionary(a => (a.Rule, a.FileId), a => a.DependsOnFileId);
        Assert.Equal(new Dictionary<(Rule, int?), int?> { [(Rule.R3, 1)] = 2, [(Rule.R2, 2)] = null }, deps);
    }

    [Fact]
    public void R3WithSnapshotOrLedgerCutoffHasNoDependency()
    {
        var a = Assert.Single(SR3After().Run());
        Assert.Equal((Rule.R3, (int?)null), (a.Rule, a.DependsOnFileId));
        var sc = Simple(
            items: [Item("a", "/p/x2.mkv", last: T2)],
            files: [Shoko(2, 777, [50], "/p/x2.mkv")],
            entries: [Entry(777, 50, null)],
            history: History(("a", [T3])));
        var b = Assert.Single(sc.Run(pending: [new PendingWatch(1, 12345, new[] { 50 }, T1)]));
        Assert.Equal((Rule.R3, (int?)null), (b.Rule, b.DependsOnFileId));
    }

    [Fact]
    public void R3NeedingTwoPlannedR2sIsReported()
    {
        // A{50} and C{60} both get R2 this run; X{50,60} would need both to land first
        var sc = new Scenario
        {
            Items =
            [
                Item("a", "/p/a.mkv", last: T1),
                Item("c", "/p/c.mkv", last: T1),
                Item("d", "/p/d.mkv", last: T3),
                Item("x", "/p/x.mkv", last: T2),
            ],
            Files =
            [
                Shoko(1, 1, [50], "/p/a.mkv"),
                Shoko(3, 3, [60], "/p/c.mkv"),
                Shoko(4, 4, [60], "/p/d.mkv"),
                Shoko(9, 9, [50, 60], "/p/x.mkv"),
            ],
            Entries = [Entry(1, 50, null), Entry(3, 60, null), Entry(4, 60, null), Entry(9, 50, null), Entry(9, 60, null)],
            History = History(("a", [T1]), ("c", [T1]), ("d", [T3]), ("x", [T2])),
        };
        var acts = sc.Run();
        Assert.Equal(
            [(Rule.R2, (int?)1, (int?)null), (Rule.R2, (int?)3, (int?)null), (Rule.R3, (int?)4, (int?)3)],
            Sets(acts).Select(a => (a.Rule, a.FileId, a.DependsOnFileId)));
        Assert.Equal(
            [(Rule.R3, "multiple_prerequisites", (int?)9)],
            acts.Where(a => a.Kind == ActionKind.Report).Select(a => (a.Rule, a.Reason, a.FileId)));
    }

    // --- a parent-dir+filename fallback never drives a write ---

    /// <summary>Plex 'Show B' episode whose only Shoko hit is 'Show A' with the same parent dir and filename.</summary>
    private static Scenario Fallback(int views = 1, List<MyListSnapshotEntry>? entries = null, Dictionary<string, IReadOnlyList<DateTimeOffset>>? history = null) => new()
    {
        Items = [Item("a", "/plex/Show B/Season 01/01.mkv", views: views, last: T2)],
        Files = [Shoko(1, 12345, [50], "/shoko/Show A/Season 01/01.mkv")],
        Entries = entries ?? [],
        History = history ?? [],
    };

    [Fact]
    public void FallbackMatchNeverSetsOnlyReportsCandidate()
    {
        var acts = Fallback(entries: [Entry(12345, 50, null)], history: History(("a", [T1]))).Run();
        Assert.Equal([(ActionKind.Report, Rule.R4, "fallback_match", (int?)1)], acts.Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void FallbackMatchNeverMarksPlexPlayed()
    {
        var acts = Fallback(views: 0, entries: [Entry(999, 50, T1)]).Run();
        Assert.Equal([(ActionKind.Report, Rule.R4, "fallback_match", (int?)1)], acts.Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    [Fact]
    public void ExactMatchUnaffected()
    {
        var a = Assert.Single(SNewWatch().Run());
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, (int?)1), (a.Kind, a.Rule, a.FileId));
        var r1 = Assert.Single(SReupload().Run());
        Assert.Equal(ActionKind.MarkPlexPlayed, r1.Kind);
    }

    // --- SETs carry the exact Shoko path they were matched on (re-checked before the write) ---

    [Fact]
    public void SetsCarryMatchedShokoPath()
    {
        var a = Assert.Single(SNewWatch().Run());
        Assert.Equal((ActionKind.SetFileWatched, "/p/x.mkv"), (a.Kind, a.MatchedPath));
        var b = Assert.Single(Sets(SR3After().Run()));
        Assert.Equal((Rule.R3, "/p/x.mkv"), (b.Rule, b.MatchedPath));
    }

    [Fact]
    public void MatchedPathIsTheRewrittenShokoPath()
    {
        var sc = Simple(items: [Item("a", "/plex/x.mkv", last: T2)], files: [Shoko(1, 12345, [50], "/shoko/x.mkv")]);
        var a = Assert.Single(sc.Run(map: [new PathMapEntry("/plex", "/shoko")]));
        Assert.Equal((Rule.R2, "/shoko/x.mkv"), (a.Rule, a.MatchedPath));
    }

    // --- the snapshot-vs-Shoko eid check runs before R1 ---

    [Fact]
    public void EidMismatchBlocksR1()
    {
        // Shoko links file 1 to eid 50 (watched via another file); AniDB links its fid to eid 51
        var sc = Simple(items: [Item("a", "/p/x.mkv", views: 0)], noSnapshotRow: true, entries: [Entry(12345, 51, null), Entry(999, 50, T1)]);
        Assert.Equal([(ActionKind.Report, Rule.R4, "eid_mismatch", (int?)1)], sc.Run().Select(a => (a.Kind, a.Rule, a.Reason, a.FileId)));
    }

    // --- R2 file-age gate: a lastViewedAt fallback date must not predate Shoko's import of the file ---

    [Fact]
    public void R2LastViewedAfterImportIsSet()
    {
        var acts = Simple(items: [Item("a", "/p/x.mkv", last: T2)], files: [Shoko(1, 12345, [50], "/p/x.mkv", created: T1)]).Run();
        Assert.Equal([(Rule.R2, (DateTimeOffset?)T2)], Sets(acts).Select(a => (a.Rule, a.When)));
    }

    [Fact]
    public void R2LastViewedEqualToImportIsSet()
    {
        var acts = Simple(items: [Item("a", "/p/x.mkv", last: T2)], files: [Shoko(1, 12345, [50], "/p/x.mkv", created: T2)]).Run();
        Assert.Equal([(Rule.R2, (DateTimeOffset?)T2)], Sets(acts).Select(a => (a.Rule, a.When)));
    }

    [Fact]
    public void R2LastViewedBeforeImportReportsPredatesFile()
    {
        var acts = Simple(items: [Item("a", "/p/x.mkv", last: T1)], files: [Shoko(1, 12345, [50], "/p/x.mkv", created: T2)]).Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "predates_file")], Reports(acts));
        Assert.Equal(T1, acts[0].When);
    }

    [Fact]
    public void R2LastViewedWithoutImportTimeReportsUnknownFileAge()
    {
        var acts = Simple(items: [Item("a", "/p/x.mkv", last: T2)], files: [Shoko(1, 12345, [50], "/p/x.mkv", noCreated: true)]).Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R4, "unknown_file_age")], Reports(acts));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R2HistoryPlaysIgnoreTheFileAgeGate(bool unknownAge)
    {
        var file = unknownAge ? Shoko(1, 12345, [50], "/p/x.mkv", noCreated: true) : Shoko(1, 12345, [50], "/p/x.mkv", created: T3);
        var acts = Simple(history: History(("a", [T1])), files: [file]).Run();
        Assert.Equal([(Rule.R2, (DateTimeOffset?)T1)], Sets(acts).Select(a => (a.Rule, a.When)));
    }

    [Fact]
    public void R3BlockedWhenAnyWatchedEpisodeLacksViewDate()
    {
        var acts = Simple(
            entries:
            [
                Entry(998, 50, T1),
                new MyListSnapshotEntry(999, 51, 1, null, "HDD", IsViewed: true),
                Entry(12345, 51, null),
            ],
            files: [Shoko(1, 12345, [50, 51], "/p/x.mkv", created: T1)],
            history: History(("a", [T2]))).Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
    }

    [Fact]
    public void R3BlockedWhenOneEpisodeHasBothADatedAndAnUndatedWatch()
    {
        // the undated watch of episode 50 could be later than the dated one, so T1 is no safe cutoff
        var acts = Simple(
            entries: [Entry(999, 50, T1), new MyListSnapshotEntry(998, 50, 1, null, "HDD", IsViewed: true)],
            history: History(("a", [T2]))).Run();
        Assert.Empty(Sets(acts));
        Assert.Equal([(Rule.R3, "no_playback")], Reports(acts));
    }

    [Fact]
    public void WatchStateMaxWatchIsTheLatestDateOverTheEpisodes()
    {
        var state = new WatchState(new MyListIndex([Entry(1, 50, T1), Entry(2, 50, T2), Entry(3, 51, T1)]), []);
        Assert.Equal(T2, state.MaxWatch([50, 51]));
        Assert.Null(state.MaxWatch([52]));
    }

    [Fact]
    public void WatchStateMaxWatchIsNullWhenAnyWatchedEpisodeIsUndated()
    {
        var index = new MyListIndex([Entry(1, 50, T1), new MyListSnapshotEntry(2, 51, 1, null, "HDD", IsViewed: true)]);
        var state = new WatchState(index, []);
        Assert.Null(state.MaxWatch([50, 51]));
        Assert.Equal(T1, state.MaxWatch([50]));
    }

    [Fact]
    public void WatchStateMaxWatchCountsPendingWatches()
    {
        var state = new WatchState(new MyListIndex([Entry(1, 50, T1)]), [new PendingWatch(9, 900, new[] { 50 }, T3)]);
        Assert.Equal(T3, state.MaxWatch([50]));
    }

    [Fact]
    public void WatchStateMaxWatchIsNullForAnEpisodeWithADatedAndAnUndatedEntry()
    {
        var index = new MyListIndex([Entry(1, 50, T1), new MyListSnapshotEntry(2, 50, 1, null, "HDD", IsViewed: true), Entry(3, 51, T2)]);
        var state = new WatchState(index, []);
        Assert.Null(state.MaxWatch([50]));
        Assert.Null(state.MaxWatch([51, 50]));
        Assert.Equal(T2, state.MaxWatch([51]));
    }

    [Fact]
    public void WatchStatePlannedPrerequisitesMatchesOnlyPlannedWatches()
    {
        var state = new WatchState(
            new MyListIndex([]),
            pending: [new PendingWatch(10, 100, new[] { 50 }, T1)],
            planned:
            [
                new PendingWatch(20, 200, new[] { 51, 52 }, T1),
                new PendingWatch(30, 300, new[] { 52, 53 }, T2),
            ]);

        Assert.Empty(state.PlannedPrerequisites([50]));
        Assert.Empty(state.PlannedPrerequisites([999]));
        Assert.Empty(state.PlannedPrerequisites([]));
        Assert.Equal([20], state.PlannedPrerequisites([51]).Order());
        Assert.Equal([20, 30], state.PlannedPrerequisites([51, 52, 53]).Order());
    }

    [Fact]
    public void WatchStatePlannedPrerequisitesStaysUnderTenSecondsFor200000PlannedWatches()
    {
        // 200000 lookups over 200000 planned watches: indexed lookups take well under a second, a scan per lookup
        // (4 * 10^10 steps) takes minutes, so the generous bound still tells them apart
        const int n = 200_000;
        var planned = Enumerable.Range(0, n)
            .Select(i => new PendingWatch(i + 1, i + 1, new[] { 10_000 + i }, T1))
            .ToList();
        var state = new WatchState(new MyListIndex([]), [], planned);

        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < n; i++)
        {
            var prereqs = state.PlannedPrerequisites([10_000 + i]);
            Assert.Equal(i + 1, Assert.Single(prereqs));
        }
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"PlannedPrerequisites took {stopwatch.Elapsed.TotalSeconds:F1}s");
    }
}
