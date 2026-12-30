using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Enums;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>The container Shoko builds from <see cref="Plugin.RegisterServices(IServiceCollection, IApplicationPaths)"/>, with doubles for what Shoko supplies.</summary>
public sealed class PluginRegistrationTests : IDisposable
{
    private readonly TempDirectory _tmp = new();
    private readonly PlexReconcilerConfig _config = new() { PlexUrl = "http://plex:32400", PlexToken = "plex-token" };
    private readonly ReconcileRules _rules = new() { PlexSections = [4] };
    private readonly Mock<IUserDataService> _userData = new();
    private readonly Mock<IUserService> _users = new();
    private readonly Mock<ISystemService> _system = new();
    private readonly ServiceProvider _provider;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly WatchedMyList _myList = new();

    public PluginRegistrationTests()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(_tmp.Path);
        var configuration = new Mock<IConfigurationService>();
        var visible = TestConfigurationInfo.For<PlexReconcilerConfig>(configuration.Object, null);
        var rules = TestConfigurationInfo.For<ReconcileRules>(configuration.Object, null);
        configuration.Setup(c => c.GetConfigurationInfo<PlexReconcilerConfig>()).Returns(visible);
        configuration.Setup(c => c.GetConfigurationInfo<ReconcileRules>()).Returns(rules);
        configuration.Setup(c => c.Load<PlexReconcilerConfig>(It.IsAny<bool>())).Returns(_config);
        configuration.Setup(c => c.Load(visible, It.IsAny<bool>())).Returns(_config);
        configuration.Setup(c => c.Load<ReconcileRules>(It.IsAny<bool>())).Returns(_rules);
        configuration.Setup(c => c.Load(rules, It.IsAny<bool>())).Returns(_rules);
        configuration.Setup(c => c.CreateProvider<PlexReconcilerConfig>())
            .Returns(() => new ConfigurationProvider<PlexReconcilerConfig>(configuration.Object));
        configuration.Setup(c => c.CreateProvider<ReconcileRules>())
            .Returns(() => new ConfigurationProvider<ReconcileRules>(configuration.Object));

        _system.SetupGet(x => x.IsStarted).Returns(false);
        _system.Setup(x => x.WaitForStartupAsync()).Returns(new TaskCompletionSource().Task);

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddLogging();
        services.AddSingleton(configuration.Object);
        services.AddSingleton(Mock.Of<IVideoService>());
        services.AddSingleton(Mock.Of<IMylistService>());
        services.AddSingleton(_users.Object);
        services.AddSingleton(_userData.Object);
        services.AddSingleton(_system.Object);
        Plugin.RegisterServices(services, paths.Object);
        services.AddSingleton<IMyListCache>(_myList);
        services.AddSingleton<IShokoSnapshotReader>(_myList);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    public void Dispose()
    {
        _provider.Dispose();
        _tmp.Dispose();
    }

    public static TheoryData<Type> RegisteredServices =>
    [
        typeof(TimeProvider),
        typeof(IReconcileSettings),
        typeof(IPlexClient),
        typeof(IPlexPositions),
        typeof(IPlexOAuthClient),
        typeof(LedgerStore),
        typeof(PositionStore),
        typeof(PxarLedgerDropIn),
        typeof(ReportWriter),
        typeof(ReportReader),
        typeof(IShokoSnapshotReader),
        typeof(IShokoWatchWriter),
        typeof(IShokoUserReader),
        typeof(ShokoWatchWriter),
        typeof(IShokoPositions),
        typeof(ShokoPositions),
        typeof(IShokoGenericSync),
        typeof(ShokoGenericSync),
        typeof(PositionLookup),
        typeof(SeenShokoPositions),
        typeof(PairedCopies),
        typeof(PairedPositions),
        typeof(PositionSync),
        typeof(PositionQueue),
        typeof(PositionLoop),
        typeof(ReconcileRunner),
        typeof(ReconcileWorker),
        typeof(PlexLinkService),
        typeof(IPlexServerProbe),
    ];

    [Theory]
    [MemberData(nameof(RegisteredServices))]
    public void EveryRegisteredServiceResolves(Type service) => Assert.NotNull(_provider.GetRequiredService(service));

    [Fact]
    public void ShokosUsersAreReadThroughTheShokoUserReader() =>
        Assert.IsType<ShokoUserReader>(_provider.GetRequiredService<IShokoUserReader>());

    // Positions use the connection settings and the redirect refusal of every other Plex request.
    [Fact]
    public void PlexPositionsComeFromTheOneClient() =>
        Assert.Same(_provider.GetRequiredService<IPlexClient>(), _provider.GetRequiredService<IPlexPositions>());

    [Fact]
    public void Pages_AreStatusRunsReportedLedgerUsers()
    {
        var pages = new Plugin().GetPages();

        Assert.Equal(["Status", "Runs", "Reported", "Ledger", "Users"], pages.Select(p => p.Name));
        Assert.Equal(
            ["/pxar/session?to=status", "/pxar/session?to=runs", "/pxar/session?to=reported", "/pxar/session?to=ledger", "/pxar/session?to=users"],
            pages.Select(p => p.Url));
        Assert.All(pages, p => Assert.True(p.CanEmbed));
        Assert.All(pages, p => Assert.Equal(PluginPageVisibility.Admin, p.Visibility));
    }

    [Fact]
    public void TheHostedServicesAreTheWorkerTheRoutesUseThePositionLoopAndTheWatchTriggerLoop() =>
        Assert.Equal(
            [_provider.GetRequiredService<ReconcileWorker>(), _provider.GetRequiredService<PositionLoop>(), _provider.GetServices<IHostedService>().OfType<ShokoWatchTriggerLoop>().Single()],
            _provider.GetServices<IHostedService>());

    [Fact]
    public async Task TheWorkerWaitsOnShokosSystemService()
    {
        var worker = _provider.GetRequiredService<ReconcileWorker>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.StatusChanged += s =>
        {
            if (s.LastStatus == WorkerStatus.Waiting)
                waiting.TrySetResult();
        };

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(WorkerStatus.Waiting, worker.Status.LastStatus);
        _system.Verify(x => x.WaitForStartupAsync(), Times.Once());
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void SettingsComeFromShokosConfigurationProvider() =>
        Assert.Same(_config, _provider.GetRequiredService<IReconcileSettings>().Current);

    [Fact]
    public void RulesComeFromTheirOwnShokoConfigurationProvider() =>
        Assert.Same(_rules, _provider.GetRequiredService<IReconcileSettings>().Rules);

    [Fact]
    public void DataFilesLiveUnderThePluginsOwnDirectory()
    {
        var directory = Path.Combine(_tmp.Path, "plugins", Plugin.PluginId.ToString());
        Assert.True(Directory.Exists(directory));
        Assert.Equal(Path.Combine(directory, "reports"), _provider.GetRequiredService<ReportWriter>().ReportsDirectory);
    }

    [Fact]
    public void SetupSubscribesToShokosWatchEvents()
    {
        new Plugin().Setup(_provider);

        _userData.VerifyAdd(u => u.VideoUserDataSaved += It.IsAny<EventHandler<VideoUserDataSavedEventArgs>>(), Times.Once());
    }

    // ---- a position saved in Shoko (specs/resume-position.md, T-3) ----------------------------------------------

    /// <summary>What Shoko does inside its own save, once Setup has subscribed.</summary>
    private void Raise(int user = 1, bool watched = false, Action<Mock<IVideoUserData>>? change = null)
    {
        var data = new Mock<IVideoUserData>();
        data.SetupGet(d => d.IsWatched).Returns(watched);
        data.SetupGet(d => d.LastPlayedAt).Returns(DateTime.Now);
        data.SetupGet(d => d.PlaybackCount).Returns(1);
        data.SetupGet(d => d.ProgressPosition).Returns(TimeSpan.FromMinutes(10));
        change?.Invoke(data);
        var owner = new Mock<IUser>();
        owner.SetupGet(u => u.LocalID).Returns(user);
        owner.SetupGet(u => u.IsAnidbUser).Returns(true);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(7);
        _userData.Raise(
            u => u.VideoUserDataSaved += null,
            new VideoUserDataSavedEventArgs(VideoUserDataSaveReason.PlaybackProgress, owner.Object, video.Object, data.Object, null!));
    }

    /// <summary>A MyList that shows file 501 (episode 11) as watched, and a Shoko that has video 7 as that file.</summary>
    private sealed class WatchedMyList : IMyListCache, IShokoSnapshotReader
    {
        public Task<MyListIndex> ReadCachedAsync(CancellationToken ct) =>
            Task.FromResult(new MyListIndex([new MyListSnapshotEntry(501, 11, 1, DateTimeOffset.UtcNow, "Normal", true)]));

        public Task<ShokoSnapshot> ReadAsync(CancellationToken ct) => throw new InvalidOperationException("not read by the trigger");

        public ShokoVideoEntry? GetVideo(int videoId) =>
            videoId == 7 ? new ShokoVideoEntry(7, 501, new EquatableArray<int>([11]), false, new EquatableArray<string>([])) : null;
    }

    [Fact]
    public async Task AWatchGoesFromTheEventThroughTheTriggerToOneApplyRunOnTheWorker()
    {
        SetUpWithPositions();
        _config.EnableR1EventTrigger = true;
        var trigger = _provider.GetRequiredService<ShokoWatchTrigger>();

        Raise(watched: true);
        Assert.Equal(1, trigger.Waiting);
        _time.Advance(TimeSpan.FromSeconds(15));
        await trigger.CheckDueAsync(TestContext.Current.CancellationToken);

        var worker = _provider.GetRequiredService<ReconcileWorker>();
        Assert.True(worker.TryDequeue(out var request));
        Assert.Equal(new TriggerRequest(null, true, Domain.RunSources.ShokoEvent), request);
        Assert.False(worker.TryDequeue(out _));
        Assert.Equal(0, trigger.Waiting);
    }

    [Fact]
    public async Task TheEventOfTheWatchWritersOwnSaveLeavesNothingWaiting()
    {
        SetUpWithPositions();
        _config.EnableR1EventTrigger = true;
        var user = new Mock<IUser>();
        user.SetupGet(u => u.LocalID).Returns(1);
        _users.Setup(u => u.GetUserByID(1)).Returns(user.Object);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(7);
        Mock.Get(_provider.GetRequiredService<IVideoService>()).Setup(v => v.GetVideoByID(7)).Returns(video.Object);
        _userData.Setup(u => u.SaveVideoUserData(
                It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<global::Shoko.Abstractions.User.Update.VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()))
            .Returns(() =>
            {
                Raise(watched: true);
                return Task.FromResult(Mock.Of<IVideoUserData>());
            });

        await _provider.GetRequiredService<IShokoWatchWriter>().WriteWatchedAsync(7, _time.GetUtcNow(), TestContext.Current.CancellationToken);

        var trigger = _provider.GetRequiredService<ShokoWatchTrigger>();
        Assert.Equal(0, trigger.Waiting);
        Assert.Null(trigger.NextDueAt);
        Assert.False(RunQueued);
    }

    private void SetUpWithPositions()
    {
        _config.SyncResumePositions = true;
        _config.ShokoUserId = 1;
        new Plugin().Setup(_provider);
    }

    private bool PositionQueued => _provider.GetRequiredService<PositionQueue>().NextDueAt is not null;

    private bool RunQueued => _provider.GetRequiredService<ReconcileWorker>().TryDequeue(out _);

    [Fact]
    public async Task ASaveOfTheOwnersPositionQueuesItsFile()
    {
        SetUpWithPositions();

        Raise();

        Assert.True(PositionQueued);
        var request = await _provider.GetRequiredService<PositionQueue>().NextAsync(TestContext.Current.CancellationToken);
        Assert.Equal((null, 7, null, null), (request.RatingKey, request.FileId, request.User, request.PositionMs));
        Assert.False(RunQueued);
        _userData.Verify(u => u.GetVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>()), Times.Never());
    }

    [Fact]
    public void WithTheSettingOffASaveQueuesNothing()
    {
        SetUpWithPositions();
        _config.SyncResumePositions = false;

        Raise();

        Assert.False(PositionQueued);
        // Not even remembered: the next save with the setting on is the first sight.
        Assert.True(_provider.GetRequiredService<SeenShokoPositions>().Observe(1, 7, 600_000, DateTimeOffset.UtcNow, own: false));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(null, 2)] // the first admin is the owner's
    public void AnotherUsersSaveQueuesNothing(int? configured, int user)
    {
        SetUpWithPositions();
        _config.ShokoUserId = configured;
        var admin = new Mock<IUser>();
        admin.SetupGet(u => u.LocalID).Returns(1);
        admin.SetupGet(u => u.IsAdmin).Returns(true);
        _users.Setup(u => u.GetUsers()).Returns([admin.Object]);

        Raise(user);
        Assert.False(PositionQueued);

        Raise(1);
        Assert.True(PositionQueued);
    }

    [Fact]
    public void AWatchedSaveQueuesNoPosition()
    {
        SetUpWithPositions();
        _config.EnableR1EventTrigger = true;

        Raise(watched: true);

        Assert.False(PositionQueued);
        // The run waits for the MyList to show the watch (specs/shoko-watch-trigger.md), so none is queued yet.
        Assert.False(RunQueued);
        Assert.Equal(1, _provider.GetRequiredService<ShokoWatchTrigger>().Waiting);
    }

    [Fact]
    public async Task TheEventOfOurOwnSaveQueuesNothing()
    {
        SetUpWithPositions();
        var user = new Mock<IUser>();
        user.SetupGet(u => u.LocalID).Returns(1);
        _users.Setup(u => u.GetUserByID(1)).Returns(user.Object);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(7);
        Mock.Get(_provider.GetRequiredService<IVideoService>()).Setup(v => v.GetVideoByID(7)).Returns(video.Object);
        _userData.Setup(u => u.SaveVideoUserData(
                It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<global::Shoko.Abstractions.User.Update.VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()))
            .Returns(() =>
            {
                Raise();
                return Task.FromResult(Mock.Of<IVideoUserData>());
            });

        await _provider.GetRequiredService<IShokoPositions>().ForOwner().SaveAsync(7, 600_000);

        Assert.False(PositionQueued);
    }

    [Fact]
    public void TheEventHandlerNeverThrowsIntoShokosSave()
    {
        SetUpWithPositions();
        _config.EnableR1EventTrigger = true;

        // The watched trigger does not look at the position, so it still gets its run.
        Raise(watched: true, change: data => data.SetupGet(d => d.ProgressPosition).Throws(new InvalidOperationException("boom")));

        Assert.False(PositionQueued);
        Assert.False(RunQueued);
        Assert.Equal(1, _provider.GetRequiredService<ShokoWatchTrigger>().Waiting);
    }

    [Fact]
    public void SetupImportsAPxarLedgerDroppedIntoThePluginsDirectory()
    {
        var directory = Path.Combine(_tmp.Path, "plugins", Plugin.PluginId.ToString());
        var dropped = Path.Combine(directory, PxarLedgerDropIn.FileName);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dropped, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE actions (
                    id INTEGER PRIMARY KEY, run_id TEXT, rule TEXT, kind TEXT, rating_key TEXT, file_id INT, fid INT,
                    eids TEXT, when_ts TEXT, status TEXT, detail TEXT, created_at TEXT, before TEXT, after TEXT
                );
                INSERT INTO actions (run_id, rule, kind, rating_key, eids, status, detail, created_at)
                VALUES ('r', 'R1', 'mark_plex_played', '22620', '11189', 'applied', '', 'x');
                """;
            command.ExecuteNonQuery();
        }

        new Plugin().Setup(_provider);

        Assert.True(_provider.GetRequiredService<LedgerStore>().R1MarkedKeys().SetEquals(["22620"]));
        Assert.True(File.Exists(dropped + ".imported"));
    }

    [Fact]
    public void SetupStillFinishesWhenTheDroppedInPxarLedgerIsBroken()
    {
        var dropped = Path.Combine(_tmp.Path, "plugins", Plugin.PluginId.ToString(), PxarLedgerDropIn.FileName);
        File.WriteAllText(dropped, "not a database");

        new Plugin().Setup(_provider);

        Assert.True(File.Exists(dropped));
        _userData.VerifyAdd(u => u.VideoUserDataSaved += It.IsAny<EventHandler<VideoUserDataSavedEventArgs>>(), Times.Once());
    }
}
