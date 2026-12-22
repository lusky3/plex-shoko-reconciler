using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Tests;

public class MappedUserPlannerTests
{
    private static readonly SyncUser Partner = new(20, "partner", 2);

    private static DateTimeOffset Day(int day) => new(2026, 1, day, 0, 0, 0, TimeSpan.Zero);

    private static ShokoVideoEntry File(int videoId, int? fid, int[] eids, string path, int importedOn = 1, bool manual = false) =>
        Plans.Shoko(videoId, fid, eids, path, manual, Day(importedOn));

    private static ShokoUserWatches Watches(
        (int VideoId, ShokoUserStats Stats)[]? files = null, params EpisodeWatch[] episodes) =>
        new((files ?? []).ToDictionary(f => f.VideoId, f => f.Stats), episodes);

    private static ShokoUserStats WatchedOn(int day) => new(1, Day(day));

    private static IReadOnlyList<ReconcileAction> Plan(
        PlexItem[] items,
        ShokoVideoEntry[] files,
        ShokoUserWatches watches,
        Dictionary<string, IReadOnlyList<DateTimeOffset>> history,
        R2bPolicy policy = R2bPolicy.Record)
    {
        var actions = MappedUserPlanner.Plan(Partner, items, history, new PathMatcher(files, []), watches, policy);
        Assert.All(actions, a => Assert.Equal(Partner, a.User));
        return actions;
    }

    /// <summary>One item (rk 'a') backed by file 1 (fid 100, eid 50), with plays on the given days.</summary>
    private static IReadOnlyList<ReconcileAction> PlanOne(
        ShokoUserWatches watches, int[] playedOn, int importedOn = 1, R2bPolicy policy = R2bPolicy.Record) =>
        Plan(
            [Plans.Item("a", "/p/x.mkv")],
            [File(1, 100, [50], "/p/x.mkv", importedOn), File(2, 200, [50], "/p/old.mkv")],
            watches,
            Plans.History(("a", playedOn.Select(Day).ToArray())),
            policy);

    [Fact]
    public void APlayOfAnUnwatchedFileIsANewWatch()
    {
        var actions = Plan(
            [Plans.Item("a", "/p/x.mkv", views: 7, last: Day(20))],
            [File(1, 100, [50], "/p/x.mkv")],
            Watches(),
            Plans.History(("a", [Day(9), Day(4)])));

        var set = Assert.Single(actions);
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, Reasons.NewWatch), (set.Kind, set.Rule, set.Reason));
        Assert.Equal((1, Day(4)), (set.FileId, set.When));
        Assert.Equal(2, set.PlexViewCount);
    }

    [Fact]
    public void OnlyItemsWithAPlayArePlanned()
    {
        var actions = Plan(
            [
                Plans.Item("a", "/p/x.mkv", views: 3, last: Day(9)),
                Plans.Item("b", "/p/y.mkv", views: 3, last: Day(9)),
                Plans.Item("c", "/p/z.mkv", views: 3, last: Day(9)),
            ],
            [File(1, 100, [50], "/p/x.mkv"), File(2, 200, [51], "/p/y.mkv"), File(3, 300, [52], "/p/z.mkv")],
            Watches(),
            Plans.History(("b", []), ("c", [Day(5)])));

        Assert.Equal("c", Assert.Single(actions).RatingKey);
    }

    [Fact]
    public void NoR1IsEverPlanned()
    {
        var actions = Plan(
            [Plans.Item("a", "/p/x.mkv", views: 0), Plans.Item("b", "/p/y.mkv", views: 0)],
            [File(1, 100, [50], "/p/x.mkv"), File(2, 200, [51], "/p/y.mkv")],
            Watches([(1, WatchedOn(3))], new EpisodeWatch(50, Day(3)), new EpisodeWatch(51, Day(3))),
            Plans.History(("b", [])));

        Assert.Empty(actions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWatchedFileIsLeftAlone(bool dated)
    {
        var stats = dated ? new ShokoUserStats(0, Day(3)) : new ShokoUserStats(1, null);

        Assert.Empty(PlanOne(Watches([(1, stats)]), playedOn: [8]));
    }

    [Fact]
    public void AFileRecordThatIsNotAWatchDoesNotCount()
    {
        var set = Assert.Single(PlanOne(Watches([(1, new ShokoUserStats(0, null))]), playedOn: [8]));

        Assert.Equal((Rule.R2, Day(8)), (set.Rule, set.When));
    }

    [Fact]
    public void AnEpisodeRecordAloneMakesANewFileARewatch()
    {
        var watches = Watches(null, new EpisodeWatch(50, Day(1)));

        var early = Assert.Single(PlanOne(watches, playedOn: [2], importedOn: 5));
        Assert.Equal((ActionKind.Report, Rule.R3, Reasons.NoPlayback), (early.Kind, early.Rule, early.Reason));

        var late = Assert.Single(PlanOne(watches, playedOn: [2, 6], importedOn: 5));
        Assert.Equal((ActionKind.SetFileWatched, Rule.R3, Day(6)), (late.Kind, late.Rule, late.When));
    }

    [Theory]
    [InlineData(3, 7)]
    [InlineData(7, 3)]
    public void TheLatestOfAllRecordsIsTheCutoff(int otherFileOn, int episodeOn)
    {
        var watches = Watches([(2, WatchedOn(otherFileOn))], new EpisodeWatch(50, Day(episodeOn)));

        var before = Assert.Single(PlanOne(watches, playedOn: [6]));
        Assert.Equal((ActionKind.Report, Reasons.NoPlayback), (before.Kind, before.Reason));

        var after = Assert.Single(PlanOne(watches, playedOn: [6, 8]));
        Assert.Equal((ActionKind.SetFileWatched, Rule.R3, Day(8)), (after.Kind, after.Rule, after.When));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUndatedWatchBlocksR3(bool undatedFile)
    {
        var watches = undatedFile
            ? Watches([(2, new ShokoUserStats(1, null))], new EpisodeWatch(50, Day(3)))
            : Watches([(2, WatchedOn(3))], new EpisodeWatch(50, null));

        var report = Assert.Single(PlanOne(watches, playedOn: [8]));

        Assert.Equal((ActionKind.Report, Rule.R3, Reasons.NoPlayback), (report.Kind, report.Rule, report.Reason));
    }

    [Fact]
    public void TheIgnorePolicyReportsARewatch()
    {
        var report = Assert.Single(PlanOne(Watches([(2, WatchedOn(3))]), playedOn: [8], policy: R2bPolicy.Ignore));

        Assert.Equal((ActionKind.Report, Rule.R3, Reasons.IgnorePolicy), (report.Kind, report.Rule, report.Reason));
    }

    [Fact]
    public void TwoFilesOfOneEpisodeGetOneNewWatch()
    {
        var actions = Plan(
            [Plans.Item("a", "/p/x.mkv"), Plans.Item("b", "/p/y.mkv")],
            [File(1, 100, [50], "/p/x.mkv"), File(2, 200, [50], "/p/y.mkv")],
            Watches(),
            Plans.History(("a", [Day(6)]), ("b", [Day(4)])));

        var first = Assert.Single(actions, a => a.Rule == Rule.R2);
        Assert.Equal((2, Day(4)), (first.FileId, first.When));
        var other = Assert.Single(actions, a => a.FileId == 1);
        Assert.Equal((Rule.R3, Day(6), 2), (other.Rule, other.When, other.DependsOnFileId));
    }

    [Fact]
    public void AManualLinkIsPlannedToo()
    {
        var actions = Plan(
            [Plans.Item("a", "/p/x.mkv")],
            [File(1, null, [50], "/p/x.mkv", manual: true)],
            Watches(),
            Plans.History(("a", [Day(4)])));

        var set = Assert.Single(actions);
        Assert.Equal((ActionKind.SetFileWatched, Rule.R2, true), (set.Kind, set.Rule, set.ManualLink));
    }

    [Fact]
    public void AWatchedManualLinkGetsNoActionForALaterPlay()
    {
        var actions = Plan(
            [Plans.Item("a", "/p/x.mkv")],
            [File(1, null, [50], "/p/x.mkv", manual: true)],
            Watches([(1, WatchedOn(3))]),
            Plans.History(("a", [Day(8)])));

        Assert.Empty(actions);
    }

    [Theory]
    [InlineData(8, ActionKind.SetFileWatched, Reasons.RewatchNewRelease)]
    [InlineData(2, ActionKind.Report, Reasons.NoPlayback)]
    public void AWatchedMultiEpisodeFileCountsForEachOfItsEpisodes(int playedOn, ActionKind kind, string reason)
    {
        var actions = Plan(
            [Plans.Item("b", "/p/y.mkv")],
            [File(1, 100, [50, 51], "/p/x.mkv"), File(2, 200, [51], "/p/y.mkv")],
            Watches([(1, WatchedOn(3))]),
            Plans.History(("b", [Day(playedOn)])));

        var action = Assert.Single(actions);
        Assert.Equal((kind, Rule.R3, reason, 2), (action.Kind, action.Rule, action.Reason, action.FileId));
    }

    [Fact]
    public void MyListReasonsNeverAppear()
    {
        var actions = Plan(
            [
                Plans.Item("unknown", "/p/unknown.mkv"),
                Plans.Item("multi", "/p/multi.mkv"),
                Plans.Item("twin1", "/p/twin1.mkv"),
                Plans.Item("twin2", "/p/twin2.mkv"),
            ],
            [
                File(1, 100, [50], "/p/unknown.mkv"),
                File(2, 200, [51, 52], "/p/multi.mkv"),
                File(3, 300, [53], "/p/twin1.mkv"),
                File(4, 300, [54], "/p/twin2.mkv"),
            ],
            Watches(null, new EpisodeWatch(51, Day(2))),
            Plans.History(("unknown", [Day(4)]), ("multi", [Day(4)]), ("twin1", [Day(4)]), ("twin2", [Day(4)])));

        string[] myListReasons =
            [Reasons.NotInSnapshot, Reasons.EidMismatch, Reasons.SnapshotIncompleteMultiEpisode, Reasons.StaleSnapshot];
        Assert.DoesNotContain(actions, a => myListReasons.Contains(a.Reason));
        Assert.Equal([1, 3, 4], actions.Where(a => a.Rule == Rule.R2).Select(a => a.FileId!.Value).Order());
        Assert.Equal(Reasons.PartialEpisode, Assert.Single(actions, a => a.FileId == 2).Reason);
    }
}
