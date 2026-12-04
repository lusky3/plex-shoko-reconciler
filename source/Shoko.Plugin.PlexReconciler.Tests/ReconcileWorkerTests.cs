using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.Video;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ReconcileWorkerTests : IDisposable
{
    private readonly RunnerHarness _h = new();

    public void Dispose() => _h.Dispose();

    private ReconcileWorker Worker() =>
        new(_h.Runner, new FakeSettings(_h.Config), NullLogger<ReconcileWorker>.Instance);

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(condition());
    }

    [Fact]
    public async Task QueuedTriggersRunSerializedAndShutdownStopsTheLoop()
    {
        _h.Config.PollMinutes = 0;
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        var worker = Worker();
        await worker.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(worker.Enqueue(new TriggerRequest(["rk1"], true, "plex_webhook")));
        Assert.True(worker.Enqueue(new TriggerRequest(["rk2"], true, "plex_webhook")));
        await Eventually(() => _h.Shoko.Writes.Count == 2);

        Assert.Equal([1, 2], _h.Shoko.Writes.Select(w => w.FileId));
        await worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.NotNull(worker.LastRun);
    }

    [Fact]
    public async Task FullRunTriggersCoalesceWhileOneIsWaiting()
    {
        var worker = Worker(); // not started: nothing drains the queue
        Assert.True(worker.Enqueue(new TriggerRequest(null, true, "shoko_event")));
        Assert.False(worker.Enqueue(new TriggerRequest(null, true, "shoko_event")));
        Assert.True(worker.Enqueue(new TriggerRequest(["rk1"], true, "plex_webhook"))); // scoped ones are never dropped
        await Task.CompletedTask;
    }

    [Fact]
    public async Task PollingRunsOnStartupWhenEnabled()
    {
        _h.Config.PollMinutes = 15;
        _h.NewWatch();
        var worker = Worker();
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _h.Shoko.Writes.Count == 1);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PollMinutesZeroNeverPolls()
    {
        _h.Config.PollMinutes = 0;
        _h.NewWatch();
        var worker = Worker();
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Null(worker.LastRun);
    }

    [Fact]
    public async Task AFailingRunIsCountedNotThrown()
    {
        _h.Config.PollMinutes = 0;
        _h.Plex.Items.Add(null!); // the Plex double throws while planning
        var worker = Worker();
        await worker.RunOneAsync(new TriggerRequest(null, false, "test"), TestContext.Current.CancellationToken);
        Assert.Equal(1, worker.ConsecutiveFailures);
    }

    [Fact]
    public async Task ShutdownMidRunLeavesNoPendingRow()
    {
        _h.Config.PollMinutes = 0;
        _h.Shoko.MyList.Add(Ml(12345, 50, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv");
        var worker = Worker();
        Task? stopping = null;
        _h.Plex.OnScrobble = _ => stopping = worker.StopAsync(CancellationToken.None); // cancels the token, then waits for this run
        await worker.StartAsync(TestContext.Current.CancellationToken);
        worker.Enqueue(new TriggerRequest(null, true, "test"));
        await Eventually(() => Volatile.Read(ref stopping) is not null);
        await stopping!;
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Empty(_h.Ledger.R1MarkedKeys().Except(["rk1"]));
        Assert.True(_h.Ledger.SeenSuccess(Domain.ActionKind.MarkPlexPlayed, "rk1"));
    }

    [Fact]
    public async Task SnapshotUnavailableFailedWriteAndThrownRunsAreCountedAndRecoveryResets()
    {
        _h.Config.PollMinutes = 0;
        var worker = Worker();
        var ct = TestContext.Current.CancellationToken;

        _h.Shoko.Unavailable = true;
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), ct);
        Assert.Equal("snapshot_unavailable", worker.Status.LastStatus);
        Assert.Equal(1, worker.ConsecutiveFailures);

        _h.Shoko.Unavailable = false;
        _h.Shoko.MyList.Add(Ml(12345, 50, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv");
        _h.Plex.FailFor.Add("rk1");
        await worker.RunOneAsync(new TriggerRequest(null, true, "t"), ct);
        Assert.Equal("failed", worker.Status.LastStatus);
        Assert.Equal(2, worker.ConsecutiveFailures);

        var lastRun = worker.LastRun;
        Assert.NotNull(lastRun);
        _h.Plex.Items.Add(null!);
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), ct);
        Assert.StartsWith("error:", worker.Status.LastStatus);
        Assert.Equal(3, worker.ConsecutiveFailures);
        Assert.Same(lastRun, worker.LastRun);

        _h.Plex.Items.Clear();
        _h.Plex.FailFor.Clear();
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), ct);
        Assert.Equal("ok", worker.Status.LastStatus);
        Assert.Equal(0, worker.ConsecutiveFailures);
    }

    [Fact]
    public async Task ConsumerLoopExitMakesTheWorkerStale()
    {
        _h.Config.PollMinutes = 15;
        _h.NewWatch();
        var worker = Worker();
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await Eventually(() => worker.Status.LoopRunning);

        worker.CompleteQueue();
        await Eventually(() => !worker.Status.LoopRunning);

        var report = Web.PxarHealth.Evaluate(worker.Status, 15, DateTimeOffset.UtcNow);
        Assert.Equal("stale", report.Loop);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    // Shoko event hook ------------------------------------------------------------------------------------------
    private static VideoUserDataSavedEventArgs Saved(VideoUserDataSaveReason reason, bool watched, int videoId = 1)
    {
        var data = new Mock<IVideoUserData>();
        data.SetupGet(d => d.IsWatched).Returns(watched);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(videoId);
        return new VideoUserDataSavedEventArgs(reason, new Mock<IUser>().Object, video.Object, data.Object, null!);
    }

    [Fact]
    public void WatchedEventQueuesAFullRunButOnlyWhenEnabled()
    {
        var worker = Worker();
        var settings = new FakeSettings(_h.Config);
        _h.Config.EnableR1EventTrigger = false;
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.PlaybackEnd, true), worker, settings, _ => false);
        _h.Config.EnableR1EventTrigger = true;
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.PlaybackEnd, false), worker, settings, _ => false);
        Assert.True(worker.Enqueue(new TriggerRequest(null, true, "probe"))); // nothing was queued before this

        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.UserInteraction, true), worker, settings, _ => false);
        Assert.False(worker.Enqueue(new TriggerRequest(null, true, "probe"))); // the event queued one (coalesced)
    }

    [Fact]
    public void TheReconcilersOwnWritesDoNotRetrigger()
    {
        var worker = Worker();
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.None, true, videoId: 5), worker, new FakeSettings(_h.Config), id => id == 5);
        Assert.True(worker.Enqueue(new TriggerRequest(null, true, "probe")));
    }
}
