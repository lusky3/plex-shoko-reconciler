using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Models;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Shoko;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ShokoGenericSyncTests
{
    private const int VideoId = 9;
    private const int EpisodeId = 50;

    private readonly Mock<IMylistService> _mylist = new();
    private readonly Mock<IVideoService> _videos = new();
    private readonly Mock<IUserService> _users = new();
    private readonly FakeTimeProvider _time = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly Mock<IUser> _user = new();
    private readonly List<IShokoEpisode> _episodes = [new Mock<IShokoEpisode>().Object];

    public ShokoGenericSyncTests()
    {
        _user.SetupGet(u => u.IsAnidbUser).Returns(true);
        _user.SetupGet(u => u.IsAdmin).Returns(true);
        _users.Setup(u => u.GetUsers()).Returns([_user.Object]);
        var xref = new Mock<IVideoCrossReference>();
        xref.SetupGet(x => x.AnidbEpisodeID).Returns(EpisodeId);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.Episodes).Returns(_episodes);
        video.SetupGet(v => v.CrossReferences).Returns([xref.Object]);
        _videos.Setup(v => v.GetVideoByID(VideoId)).Returns(video.Object);
    }

    private ShokoGenericSync Sync() =>
        new(_videos.Object, _mylist.Object, _users.Object, new FakeSettings(new PlexReconcilerConfig()), _time, NullLogger<ShokoGenericSync>.Instance);

    private static global::Shoko.Abstractions.Metadata.Anidb.IAnidbEpisode Episode(int id)
    {
        var episode = new Mock<global::Shoko.Abstractions.Metadata.Anidb.IAnidbEpisode>();
        episode.SetupGet(e => e.AnidbID).Returns(id);
        return episode.Object;
    }

    private static MylistSyncAction Step(MylistSyncActionKind kind, int? anidbEpisode = EpisodeId, bool video = false, bool watched = true)
    {
        return new MylistSyncAction
        {
            Kind = kind,
            Description = "step",
            Video = video ? new Mock<IVideo>().Object : null,
            AnidbEpisode = anidbEpisode is { } id ? Episode(id) : null,
            WatchedAt = watched ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
        };
    }

    private static MylistSyncResult Result(params MylistSyncAction[] actions) =>
        new() { Plan = new MylistSyncPlan { Actions = actions, CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) } };

    private static readonly IReadOnlySet<int> Linked = new HashSet<int> { EpisodeId };

    [Fact]
    public void KeepRetainsGenericAdditionAndExportForLinkedEpisodes()
    {
        var addition = Step(MylistSyncActionKind.ExportEntryAddition);
        var export = Step(MylistSyncActionKind.ExportWatchedState);

        Assert.Equal([addition, export], ShokoGenericSync.Keep([addition, export], Linked));
    }

    [Fact]
    public void KeepDropsImportsRemovalsAndNoOps()
    {
        var kept = ShokoGenericSync.Keep(
        [
            Step(MylistSyncActionKind.ImportWatchedState),
            Step(MylistSyncActionKind.ExportEntryRemoval),
            Step(MylistSyncActionKind.NoOperation),
        ], Linked);

        Assert.Empty(kept);
    }

    [Fact]
    public void KeepDropsFileEntrySteps() =>
        Assert.Empty(ShokoGenericSync.Keep([Step(MylistSyncActionKind.ExportEntryAddition, video: true)], Linked));

    [Fact]
    public void KeepDropsOtherEpisodes() =>
        Assert.Empty(ShokoGenericSync.Keep([Step(MylistSyncActionKind.ExportWatchedState, anidbEpisode: EpisodeId + 1)], Linked));

    [Fact]
    public void KeepDropsStepsWithoutWatchedDate() =>
        Assert.Empty(ShokoGenericSync.Keep([Step(MylistSyncActionKind.ExportWatchedState, watched: false)], Linked));

    [Fact]
    public async Task SyncPassesExactOptionsAndAppliesKeptSteps()
    {
        var keep = Step(MylistSyncActionKind.ExportWatchedState);
        var drop = Step(MylistSyncActionKind.ExportWatchedState, anidbEpisode: EpisodeId + 1);
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(keep, drop));
        MylistSyncPlan? applied = null;
        _mylist.Setup(m => m.ApplySyncPlanAsync(It.IsAny<MylistSyncPlan>(), It.IsAny<CancellationToken>()))
            .Callback<MylistSyncPlan, CancellationToken>((p, _) => applied = p)
            .ReturnsAsync(Result(keep));

        var detail = await Sync().SyncAsync(VideoId, _ct);

        Assert.Equal(Reasons.AnidbGenericQueued, detail);
        _mylist.Verify(m => m.SyncAsync(
            It.Is<IEnumerable<IShokoEpisode>>(e => e.SequenceEqual(_episodes)),
            It.Is<MylistSyncOptions?>(o => o != null
                && o.PlanOnly == true
                && o.Targets == MylistSyncTargets.Episodes
                && o.ReadWatched == false
                && o.ReadUnwatched == false
                && o.SetWatched == true
                && o.SetUnwatched == false
                && o.WatchedSyncMode == MylistWatchedSyncMode.TrustLocal
                && o.UpdateStates == false
                && o.DeleteType == MylistDeleteType.DeleteLocalOnly
                && o.FetchMode == null),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(applied);
        Assert.Equal([keep], applied.Actions);
    }

    [Fact]
    public async Task SyncWithNothingKeptReturnsNothingPlanned()
    {
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(Step(MylistSyncActionKind.NoOperation)));

        Assert.Equal(Reasons.AnidbNothingPlanned, await Sync().SyncAsync(VideoId, _ct));
        _mylist.Verify(m => m.ApplySyncPlanAsync(It.IsAny<MylistSyncPlan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<string> RunAdvancingTime(Task<string> task)
    {
        while (!task.IsCompleted)
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            await Task.Yield();
        }
        return await task;
    }

    // ---- the shape of Shoko's sync types ----
    // The sync passes Shoko's plan back with only its steps replaced, keeps steps by a few of their properties, and
    // sets some of the options. A property this plugin version does not know would travel or default unseen.

    public static TheoryData<Type, string[]> KnownShapes => new()
    {
        { typeof(MylistSyncPlan), ["Actions", "CreatedAt"] },
        {
            typeof(MylistSyncAction),
            [
                "AnidbEpisode", "DeleteType", "Description", "Direction", "Entry", "EpisodeUserData", "HasEntry", "HasEpisode",
                "HasLocalEpisode", "HasVideo", "IsEntryConsistent", "Kind", "ShokoEpisode", "State", "Video", "VideoUserData", "WatchedAt",
            ]
        },
        {
            typeof(MylistSyncOptions),
            [
                "DeleteType", "FetchMode", "IncludeNoOperations", "PlanOnly", "ReadUnwatched", "ReadWatched", "SetUnwatched", "SetWatched",
                "StorageState", "Targets", "UpdateStates", "WatchedEpisodeMode", "WatchedSyncMode",
            ]
        },
    };

    // Build time: fails when the Shoko.Abstractions package the plugin is built against changes one of the types.
    // Decide then whether the new property may pass, and update ShokoSyncShape.Known and the spec with it.
    [Theory]
    [MemberData(nameof(KnownShapes))]
    public void TheSyncTypesOfThePackageHaveExactlyTheKnownProperties(Type type, string[] expected)
    {
        Assert.Equal(expected, ShokoSyncShape.PropertyNames(type).Order(StringComparer.Ordinal));
        Assert.Equal(expected, ShokoSyncShape.Known[type].Order(StringComparer.Ordinal));
    }

    [Fact]
    public void NoPropertyOfTheSyncTypesIsUnknownOnThePackageVersion() => Assert.Empty(ShokoSyncShape.Unknown);

    private sealed class PlanWithMore
    {
        public int Actions { get; set; }
        public int CreatedAt { get; set; }
        public bool ApplyDeletes { get; set; }
        internal int NotPublic { get; set; }
    }

    private sealed class PlanWithLess
    {
        public int Actions { get; set; }
    }

    // Run time: the same question asked of the types of the Shoko the plugin runs in.
    [Fact]
    public void APropertyTheRunningShokoAddedIsReportedByTypeAndName()
    {
        var known = new Dictionary<Type, IReadOnlySet<string>>
        {
            [typeof(PlanWithMore)] = new HashSet<string> { "Actions", "CreatedAt" },
            [typeof(PlanWithLess)] = new HashSet<string> { "Actions", "CreatedAt" }, // a removed one is not unknown
        };

        Assert.Equal(["PlanWithMore.ApplyDeletes"], ShokoSyncShape.FindUnknown(known));
    }

    [Fact]
    public async Task WithAnUnknownPropertyNothingIsAskedOfShokoAndTheLogSaysWhyOnce()
    {
        var log = new CapturingLogger<ShokoGenericSync>();
        var sync = new ShokoGenericSync(_videos.Object, _mylist.Object, _users.Object, new FakeSettings(new PlexReconcilerConfig()), _time, log)
        {
            UnknownShape = ["MylistSyncPlan.ApplyDeletes"],
        };

        Assert.Equal(Reasons.AnidbSyncFailed, await sync.SyncAsync(VideoId, _ct));
        Assert.Equal(Reasons.AnidbSyncFailed, await sync.SyncAsync(VideoId, _ct));

        _mylist.Verify(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()), Times.Never);
        _mylist.Verify(m => m.ApplySyncPlanAsync(It.IsAny<MylistSyncPlan>(), It.IsAny<CancellationToken>()), Times.Never);
        var line = Assert.Single(log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, line.Level);
        Assert.Contains("MylistSyncPlan.ApplyDeletes", line.Message);
    }

    // The runner asks for this once a sync of the same run was busy: one look, no waiting.
    [Fact]
    public async Task SyncToldNotToRetryAsksOnceAndReportsBusyWithoutWaiting()
    {
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MylistSyncResult?)null);

        var detail = await Sync().SyncAsync(VideoId, _ct, retryWhenBusy: false); // completes without the clock moving

        Assert.Equal(Reasons.AnidbSyncBusy, detail);
        _mylist.Verify(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncRetriesBusyThreeTimesThenReportsBusy()
    {
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MylistSyncResult?)null);

        var detail = await RunAdvancingTime(Sync().SyncAsync(VideoId, _ct));

        Assert.Equal(Reasons.AnidbSyncBusy, detail);
        _mylist.Verify(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task SyncWaitsTwoSecondsBetweenBusyAttempts()
    {
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MylistSyncResult?)null);

        var task = Sync().SyncAsync(VideoId, _ct);
        await Task.Yield();
        _time.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromTicks(1));
        await Task.Yield();
        _mylist.Verify(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()), Times.Once);

        _time.Advance(TimeSpan.FromTicks(1));
        while (_mylist.Invocations.Count < 2)
            await Task.Yield();
        _mylist.Verify(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        await RunAdvancingTime(task);
    }

    [Fact]
    public async Task SyncRetriesWhenApplyIsBusy()
    {
        var keep = Step(MylistSyncActionKind.ExportWatchedState);
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(keep));
        _mylist.SetupSequence(m => m.ApplySyncPlanAsync(It.IsAny<MylistSyncPlan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MylistSyncResult?)null)
            .ReturnsAsync(Result(keep));

        Assert.Equal(Reasons.AnidbGenericQueued, await RunAdvancingTime(Sync().SyncAsync(VideoId, _ct)));
        _mylist.Verify(m => m.ApplySyncPlanAsync(It.IsAny<MylistSyncPlan>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task SyncExceptionReportsFailed()
    {
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        Assert.Equal(Reasons.AnidbSyncFailed, await Sync().SyncAsync(VideoId, _ct));
    }

    [Fact]
    public async Task MissingVideoReportsFailed() =>
        Assert.Equal(Reasons.AnidbSyncFailed, await Sync().SyncAsync(VideoId + 1, _ct));

    [Fact]
    public async Task CancelDuringBusyWaitReportsFailed()
    {
        using var cts = new CancellationTokenSource();
        _mylist.Setup(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()))
            .Callback(() => cts.Cancel())
            .ReturnsAsync((MylistSyncResult?)null);

        Assert.Equal(Reasons.AnidbSyncFailed, await Sync().SyncAsync(VideoId, cts.Token));
        _mylist.Verify(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NonAnidbUserSkipsWithoutCallingShoko()
    {
        _user.SetupGet(u => u.IsAnidbUser).Returns(false);

        Assert.Equal(Reasons.AnidbNotAnidbUser, await Sync().SyncAsync(VideoId, _ct));
        _mylist.Verify(m => m.SyncAsync(It.IsAny<IEnumerable<IShokoEpisode>>(), It.IsAny<MylistSyncOptions?>(), It.IsAny<CancellationToken>()), Times.Never);
        _mylist.Verify(m => m.ApplySyncPlanAsync(It.IsAny<MylistSyncPlan>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
