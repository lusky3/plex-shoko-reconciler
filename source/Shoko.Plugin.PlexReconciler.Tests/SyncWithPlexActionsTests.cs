using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using Shoko.Plugin.PlexReconciler.Actions;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Xunit;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>The Sync with Plex quick actions on a series, an episode and a file.</summary>
public sealed class SyncWithPlexActionsTests : IDisposable
{
    private readonly RunnerHarness _h = new();
    private readonly FakeSettings _settings;
    /// <summary>What the three actions log, in one list: each action has a logger of its own type.</summary>
    private sealed class ActionLog
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger<T> For<T>() => new Sink<T>(Entries);

        private sealed class Sink<T>(List<(LogLevel Level, string Message)> entries) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private readonly ActionLog _log = new();
    private readonly CapturingLogger<ReconcileWorker> _workerLog = new();
    private readonly ReconcileWorker _worker;

    public SyncWithPlexActionsTests()
    {
        _h.Config.PlexToken = "token";
        _h.Config.PlexUrl = "http://plex:32400";
        _h.Rules.PlexSections = [4];
        _settings = new FakeSettings(_h.Config, _h.Rules);
        _worker = new ReconcileWorker(_h.Runner, _settings, _workerLog, _h.Plex);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<Type> QuickActions() =>
        typeof(Plugin).Assembly.GetTypes().Where(t => t is { IsPublic: true, IsAbstract: false } && typeof(IExecutableAction).IsAssignableFrom(t));

    private static IShokoEpisode Episode(int anidbEpisodeId, int localId = 1)
    {
        var episode = new Mock<IShokoEpisode>();
        episode.SetupGet(e => e.AnidbEpisodeID).Returns(anidbEpisodeId);
        episode.SetupGet(e => e.LocalID).Returns(localId);
        return episode.Object;
    }

    private static T WithContext<T>(T action, string property, object context)
        where T : class
    {
        typeof(T).BaseType!.GetProperty(property, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(action, context);
        return action;
    }

    private SyncSeriesWithPlexAction ForSeries(params int[] eids) => ForSeries(7, eids);

    private SyncSeriesWithPlexAction ForSeries(int localId, int[] eids)
    {
        var series = new Mock<IShokoSeries>();
        series.SetupGet(s => s.LocalID).Returns(localId);
        series.SetupGet(s => s.Episodes).Returns(eids.Select(e => Episode(e)).ToList());
        return WithContext(new SyncSeriesWithPlexAction(_worker, _settings, _log.For<SyncSeriesWithPlexAction>()), "Series", series.Object);
    }

    private SyncEpisodeWithPlexAction ForEpisode(int eid, int localId = 9) =>
        WithContext(new SyncEpisodeWithPlexAction(_worker, _settings, _log.For<SyncEpisodeWithPlexAction>()), "Episode", Episode(eid, localId));

    private SyncVideoWithPlexAction ForVideo(int localId, params int[] eids)
    {
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(localId);
        video.SetupGet(v => v.Episodes).Returns(eids.Select(e => Episode(e)).ToList());
        return WithContext(new SyncVideoWithPlexAction(_worker, _settings, _log.For<SyncVideoWithPlexAction>()), "Video", video.Object);
    }

    /// <summary>Two watched files: file 1 is AniDB episode 50, file 2 is episode 51.</summary>
    private void TwoWatches()
    {
        _h.NewWatch(shokoId: 1, fid: 12345, eid: 50, key: "rk1");
        _h.NewWatch(shokoId: 2, fid: 12346, eid: 51, key: "rk2");
    }

    private void AssertWritten(params int[] shokoFileIds) =>
        Assert.Equal(shokoFileIds.Order(), _h.Shoko.Writes.Select(w => w.FileId).Order());

    [Fact]
    public async Task Series_SyncsTheEpisodesOfTheSeriesOnlyAndOnce()
    {
        TwoWatches();

        await ForSeries(50, 50).Execute(Ct);

        AssertWritten(1);
    }

    [Fact]
    public async Task ASyncThatCouldReadNoLibraryFails()
    {
        TwoWatches();
        _h.Plex.Sections = [];

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ForSeries(50).Execute(Ct));

        Assert.Contains("None of the selected Plex libraries could be read", failure.Message);
        Assert.Equal(WorkerStatus.NoLibraryRead, _worker.Status.LastStatus);
        Assert.Empty(RunnerHarness.Rows(_worker.LastRun!)); // a quick action has no rows about libraries
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("nothing to change", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Series_ReachesEveryEpisode()
    {
        TwoWatches();

        await ForSeries(50, 51).Execute(Ct);

        AssertWritten(1, 2);
    }

    [Fact]
    public async Task Episode_SyncsThatEpisodeOnly()
    {
        TwoWatches();

        await ForEpisode(51).Execute(Ct);

        AssertWritten(2);
    }

    [Fact]
    public async Task Video_SyncsTheEpisodesTheFileIsLinkedTo()
    {
        TwoWatches();

        await ForVideo(1, 51, 51).Execute(Ct);

        AssertWritten(2);
    }

    [Fact]
    public async Task ARunIsRecordedAsAQuickAction()
    {
        TwoWatches();

        await ForEpisode(50).Execute(Ct);

        var path = Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.json"));
        Assert.Equal("quick_action", ReportWriter_Meta(path).Source);
        Assert.Equal("apply", ReportWriter_Meta(path).Mode);
    }

    private static Domain.RunMeta ReportWriter_Meta(string path) =>
        Storage.ReportWriter.LoadRunMeta(path) ?? throw new InvalidOperationException("no meta at " + path);

    [Fact]
    public async Task SeriesWithNoEpisodes_RunsNothingAndLogsOneLine()
    {
        TwoWatches();

        await ForSeries(7, []).Execute(Ct);

        AssertNoRun();
        var entry = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("series", entry.Message);
        Assert.Contains("7", entry.Message);
    }

    [Fact]
    public async Task FileLinkedToNoEpisode_RunsNothingAndLogsOneLine()
    {
        TwoWatches();

        await ForVideo(33).Execute(Ct);

        AssertNoRun();
        var entry = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("file", entry.Message);
        Assert.Contains("33", entry.Message);
    }

    // AniDB episode id 0 is what Shoko holds for an episode with no AniDB link; it names no episode.
    [Fact]
    public async Task AnEpisodeWithoutAnAnidbId_RunsNothing()
    {
        TwoWatches();

        await ForEpisode(0, localId: 9).Execute(Ct);

        AssertNoRun();
        var entry = Assert.Single(_log.Entries);
        Assert.Contains("episode", entry.Message);
        Assert.Contains("9", entry.Message);
    }

    private void AssertNoRun()
    {
        Assert.Empty(_h.Shoko.Writes);
        if (Directory.Exists(_h.ReportsPath))
            Assert.Empty(Directory.GetFiles(_h.ReportsPath, "*.json"));
        Assert.Null(_worker.Status.LastRun);
    }

    [Fact]
    public async Task Validate_RefusesWhenNotLinkedWithTheScheduledActionsMessage()
    {
        _h.Config.PlexToken = "";

        var series = await ForSeries(50).Validate(Ct);
        var episode = await ForEpisode(50).Validate(Ct);
        var video = await ForVideo(1, 50).Validate(Ct);
        var scheduled = await new ApplyChangesAction(_worker, _settings).Validate(Ct);

        Assert.NotNull(scheduled);
        Assert.Equal(scheduled.Reason, series?.Reason);
        Assert.Equal(scheduled.Reason, episode?.Reason);
        Assert.Equal(scheduled.Reason, video?.Reason);
    }

    [Fact]
    public async Task Validate_NamesTheProblemWhenTheSettingsCannotBeRead()
    {
        _settings.Throw = new InvalidOperationException("stored value 'hunter2' is invalid");

        var refusal = await ForEpisode(50).Validate(Ct);

        Assert.NotNull(refusal);
        Assert.StartsWith(ReconcileWorker.SettingsNotLoaded + " (InvalidOperationException).", refusal.Reason);
        Assert.DoesNotContain("hunter2", refusal.Reason);
    }

    [Fact]
    public async Task Validate_AllowsWhenConfigured()
    {
        Assert.Null(await ForSeries(50).Validate(Ct));
        Assert.Null(await ForEpisode(50).Validate(Ct));
        Assert.Null(await ForVideo(1, 50).Validate(Ct));
    }

    [Fact]
    public async Task ARunThatCouldNotReadShoko_FailsTheJobNamingTheRun()
    {
        _h.Shoko.Unavailable = true;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ForEpisode(50).Execute(Ct));

        var meta = ReportWriter_Meta(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.json")));
        Assert.Contains(meta.RunId, failure.Message);
        Assert.Contains("MyList unavailable", failure.Message);
    }

    [Fact]
    public async Task ARunWithAFailedWrite_FailsTheJobWithTheWorkersReason()
    {
        TwoWatches();
        _h.Shoko.ThrowOnWrite[1] = new Shoko.ShokoException("save failed");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ForSeries(50).Execute(Ct));

        Assert.Equal(WorkerStatus.Failed, _worker.Status.LastStatus);
        Assert.EndsWith(_worker.Status.LastError!, failure.Message);
        Assert.Contains(_worker.Status.LastRun!.RunId, failure.Message);
    }

    [Fact]
    public async Task ShokoNotReady_FailsTheJobWithAPlainMessage()
    {
        TwoWatches();
        _h.Plex.OnList = () => throw new global::Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException("not ready");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ForEpisode(50).Execute(Ct));

        Assert.Contains("Shoko is still starting", failure.Message);
    }

    [Fact]
    public async Task ACancelledToken_ThrowsOperationCanceled()
    {
        TwoWatches();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ForEpisode(50).Execute(cts.Token));

        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public async Task ACancelWhileTheRunFinishes_ThrowsOperationCanceled()
    {
        TwoWatches();
        using var cts = new CancellationTokenSource();
        _h.Shoko.OnWrite = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ForEpisode(50).Execute(cts.Token));
    }

    [Fact]
    public void TheActionsKeepTheirPermanentTypeNamesAndSettings()
    {
        Assert.Equal(
            [
                "Shoko.Plugin.PlexReconciler.Actions.SyncEpisodeWithPlexAction",
                "Shoko.Plugin.PlexReconciler.Actions.SyncSeriesWithPlexAction",
                "Shoko.Plugin.PlexReconciler.Actions.SyncVideoWithPlexAction",
            ],
            QuickActions().Select(t => t.FullName).Order());

        Assert.All(QuickActions(), type =>
        {
            var action = (IExecutableAction)RuntimeHelpers.GetUninitializedObject(type);
            Assert.Equal("Sync with Plex", action.Name);
            Assert.False(string.IsNullOrWhiteSpace(action.Description));
            Assert.Equal(ActionPermission.Admin, action.Permission);
            Assert.Equal(ActionCategory.PluginInferred, action.Category);
            Assert.True(action.IsPrimaryAction);
            Assert.False(action.RequiresConfirmation);

            // Shoko rejects an action whose permission is not declared on the type itself.
            Assert.NotNull(type.GetProperty(nameof(IExecutableAction.Permission), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
            Assert.True(type.IsSealed);
        });
    }

    [Fact]
    public void ThereIsNoGroupAction() =>
        Assert.DoesNotContain(typeof(Plugin).Assembly.GetTypes(), t => typeof(GroupAction).IsAssignableFrom(t));

    // Shoko's ActionService requires the direct base type, so an intermediate class would break the plugin load.
    [Fact]
    public void TheScopesAreSeriesEpisodeAndVideoAsDirectBases()
    {
        Assert.Equal(typeof(SeriesAction), typeof(SyncSeriesWithPlexAction).BaseType);
        Assert.Equal(typeof(EpisodeAction), typeof(SyncEpisodeWithPlexAction).BaseType);
        Assert.Equal(typeof(VideoAction), typeof(SyncVideoWithPlexAction).BaseType);
    }

    [Fact]
    public async Task ARunThatMatchesNothing_FinishesAndSaysSoInOneLogLine()
    {
        TwoWatches();

        await ForEpisode(99, localId: 9).Execute(Ct);

        Assert.Empty(_h.Shoko.Writes);
        var meta = ReportWriter_Meta(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.json")));
        var entry = Assert.Single(_log.Entries, e => e.Message.Contains("Sync with Plex"));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("episode 9:", entry.Message);
        Assert.Contains("already in sync", entry.Message);
        Assert.Contains(meta.RunId, entry.Message);
        Assert.DoesNotContain("/", entry.Message);
    }

    // The planner makes no row for an episode that is already watched on both sides, so this run matches nothing too.
    [Fact]
    public async Task AnEpisodeAlreadyInSync_FinishesAndLogsTheSameSingleLine()
    {
        _h.Shoko.MyList.Add(RunnerHarness.Ml(12345, 50, "2026-02-10T20:00:00+00:00"));
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: "2026-02-10T20:00:00+00:00");
        _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");

        await ForEpisode(50, localId: 9).Execute(Ct);

        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
        var meta = ReportWriter_Meta(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.json")));
        var entry = Assert.Single(_log.Entries, e => e.Message.Contains("Sync with Plex"));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("episode 9:", entry.Message);
        Assert.Contains("1 AniDB episode(s)", entry.Message);
        Assert.Contains("already in sync", entry.Message);
        Assert.Contains(meta.RunId, entry.Message);
    }

    // The MyList cache holds only eid 52 of file 1 (eids 51 and 52), so a play of eid 51 on another file is report-only.
    // Shoko's actions report by logging, so a run whose only rows are reports must still leave one line.
    [Fact]
    public async Task ARunWhoseOnlyRowsAreReports_LogsOneLineWithTheCount()
    {
        _h.Shoko.MyList.Add(RunnerHarness.Ml(1001, 52, "2026-01-01T00:00:00+00:00"));
        _h.Shoko.Files[1] = new ShokoVideoEntry(
            1, 1001, new[] { 51, 52 }, false, new[] { "/shoko/a/e1.mkv" }, RunnerHarness.Ts("2025-01-01T00:00:00+00:00"), 700, "G1001");
        _h.NewWatch(2, 1002, 51, "rk2");

        await ForEpisode(51, localId: 9).Execute(Ct);

        Assert.Empty(_h.Shoko.Writes);
        var meta = ReportWriter_Meta(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.json")));
        var entry = Assert.Single(_log.Entries, e => e.Message.Contains("Sync with Plex"));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("episode 9:", entry.Message);
        Assert.Contains("nothing was written (1 reported)", entry.Message);
        Assert.Contains(meta.RunId, entry.Message);
        Assert.DoesNotContain("/", entry.Message);
        Assert.DoesNotContain("token", entry.Message);
    }

    // MaxWrites 0 is a supported setting: the planned write becomes a capped row and nothing is written. The line
    // must name the target and say what the rows were, not that the episode is in sync.
    [Fact]
    public async Task ARunWhoseOnlyRowsAreCapped_LogsOneLineWithWhatTheRowsWere()
    {
        _h.Config.MaxWrites = 0;
        TwoWatches();

        await ForEpisode(50, localId: 9).Execute(Ct);

        Assert.Empty(_h.Shoko.Writes);
        var meta = ReportWriter_Meta(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.json")));
        var entry = Assert.Single(_log.Entries, e => e.Message.Contains("Sync with Plex"));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("episode 9:", entry.Message);
        Assert.Contains("nothing was written (1 capped)", entry.Message);
        Assert.DoesNotContain("already in sync", entry.Message);
        Assert.Contains(meta.RunId, entry.Message);
        Assert.DoesNotContain("/", entry.Message);
    }

    // Shoko's contract for a cancelled action is an OperationCanceledException, also when there is nothing to run.
    [Fact]
    public async Task AnEmptyTargetWithACancelledToken_IsCancelledNotFinished()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ForSeries(7, []).Execute(cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ForVideo(33).Execute(cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ForEpisode(0).Execute(cancelled.Token));

        AssertNoRun();
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task ARunThatChangedSomething_LogsNoNothingChangedLine()
    {
        TwoWatches();

        await ForEpisode(50).Execute(Ct);

        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("Sync with Plex"));
    }
}
