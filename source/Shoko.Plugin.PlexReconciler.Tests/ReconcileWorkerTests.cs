using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.Video;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ReconcileWorkerTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The harness Plex double plus two switches: fail the read on purpose, or hold it until released.</summary>
    private sealed class ControlledPlex(FakePlex inner) : IPlexClient
    {
        public Exception? Throw { get; set; }
        public Task? Hold { get; set; }

        public Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct) => inner.GetSectionsAsync(ct);

        public async Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct)
        {
            await GateAsync(ct);
            return await inner.ListEpisodesAsync(section, ct);
        }

        public async Task<IReadOnlyList<PlexItem>> ListFilmsAsync(int section, CancellationToken ct)
        {
            await GateAsync(ct);
            return await inner.ListFilmsAsync(section, ct);
        }

        private async Task GateAsync(CancellationToken ct)
        {
            if (Hold is { } hold)
                await hold.WaitAsync(ct);
            if (Throw is { } failure)
                throw failure;
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct) =>
            inner.GetHistoryAsync(section, ct);

        public Task<IReadOnlyList<PlexAccount>> GetAccountsAsync(CancellationToken ct) => inner.GetAccountsAsync(ct);

        public Task<bool> HasPlaysAsync(long accountId, CancellationToken ct) => inner.HasPlaysAsync(accountId, ct);

        public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetAccountHistoryAsync(int section, long accountId, CancellationToken ct) =>
            inner.GetAccountHistoryAsync(section, accountId, ct);

        /// <summary>The keys of every probe, in order.</summary>
        public List<string[]> Probes { get; } = [];

        public Exception? ThrowOnProbe { get; set; }

        public Task<IReadOnlyDictionary<string, int>> GetViewCountsAsync(IReadOnlyCollection<string> ratingKeys, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (Probes)
                Probes.Add([.. ratingKeys]);
            if (ThrowOnProbe is { } failure)
                throw failure;
            return inner.GetViewCountsAsync(ratingKeys, ct);
        }

        public Task MarkPlayedAsync(string ratingKey, CancellationToken ct) => inner.MarkPlayedAsync(ratingKey, ct);
    }

    private sealed class CapturingLogger : ILogger<ReconcileWorker>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, exception, formatter(state, exception)));
        }
    }

    private readonly RunnerHarness _h = new();
    private readonly TempDirectory _tmp = new();
    private readonly FakeTimeProvider _time = new(Start);
    private readonly CapturingLogger _log = new();
    private readonly ControlledPlex _plex;
    private readonly FakeSettings _settings;
    private readonly ReconcileRunner _runner;

    public ReconcileWorkerTests()
    {
        _h.Config.PlexUrl = "http://plex:32400";
        _h.Config.PlexToken = "plex-token";
        _plex = new ControlledPlex(_h.Plex);
        _settings = new FakeSettings(_h.Config, _h.Rules);
        _runner = new ReconcileRunner(
            _plex, _h.Shoko, _h.Shoko, _h.Shoko, _h.Shoko, _h.Ledger, new ReportWriter(_tmp.File("reports")), _settings, new FixedTime(Now),
            NullLogger<ReconcileRunner>.Instance);
    }

    public void Dispose()
    {
        _tmp.Dispose();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A worker whose Plex probe is unavailable, so every due re-check gets its full run: what the tests of the
    /// schedule itself count. <see cref="ProbingWorker"/> is the one with a working probe.
    /// </summary>
    private ReconcileWorker Worker() => new(_runner, _settings, _log, Unprobed(), _time);

    private ControlledPlex Unprobed() => new(_h.Plex) { ThrowOnProbe = new PlexException("no probe in this test") };

    /// <summary>A Shoko whose start-up finishes when <paramref name="startup"/> does; <c>IsStarted</c> follows it.</summary>
    private static ISystemService ShokoStarting(TaskCompletionSource startup)
    {
        var shoko = new Mock<ISystemService>();
        shoko.Setup(x => x.IsStarted).Returns(() => startup.Task.IsCompletedSuccessfully);
        shoko.Setup(x => x.WaitForStartupAsync()).Returns(() => startup.Task);
        return shoko.Object;
    }

    private ReconcileWorker WorkerWaitingFor(TaskCompletionSource startup) => new(_runner, _settings, _log, Unprobed(), _time, ShokoStarting(startup));

    private static TaskCompletionSource NewStartup() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes as soon as the worker's status satisfies <paramref name="condition"/>; no polling, no sleeping.</summary>
    private static async Task Until(ReconcileWorker worker, Func<WorkerStatus, bool> condition)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(WorkerStatus status)
        {
            if (condition(status))
                reached.TrySetResult();
        }

        worker.StatusChanged += Check;
        try
        {
            Check(worker.Status);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        finally
        {
            worker.StatusChanged -= Check;
        }
    }

    private static List<string> Keys(int from, int count) =>
        Enumerable.Range(from, count).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();

    private static TriggerRequest Dequeue(ReconcileWorker worker)
    {
        Assert.True(worker.TryDequeue(out var request));
        return request!;
    }

    // ---- queue -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFullRunCoalescesIntoAWaitingFullRunOfTheSameMode(bool apply)
    {
        var worker = Worker(); // not started: nothing drains the queue
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(null, apply, "first")));
        Assert.Equal(EnqueueOutcome.Coalesced, worker.TryEnqueue(new TriggerRequest(null, apply, "second")));
        Assert.Equal(EnqueueOutcome.Coalesced, worker.TryEnqueue(new TriggerRequest([], apply, "third")));

        Assert.Equal(1, worker.Status.QueuedRequests);
        Assert.Equal("first", Dequeue(worker).Source);
        Assert.False(worker.TryDequeue(out _));
    }

    [Fact]
    public void FullRunsOfDifferentModesBothWait()
    {
        var worker = Worker();
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(null, true, "apply")));
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(null, false, "dry")));
        Assert.Equal(2, worker.Status.QueuedRequests);
    }

    [Fact]
    public void AFullRunCanBeQueuedAgainOnceTheWaitingOneWasTaken()
    {
        var worker = Worker();
        worker.TryEnqueue(new TriggerRequest(null, true, "first"));
        Dequeue(worker);
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(null, true, "second")));
    }

    [Fact]
    public void AScopedRequestMergesIntoAWaitingScopedRequestOfTheSameMode()
    {
        var worker = Worker();
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(["1", "1"], true, "plex_webhook")));
        Assert.Equal(EnqueueOutcome.Coalesced, worker.TryEnqueue(new TriggerRequest(["2", "1"], true, "trigger_token")));
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(["3"], false, "trigger_token")));

        Assert.Equal(2, worker.Status.QueuedRequests);
        var merged = Dequeue(worker);
        Assert.Equal(["1", "2"], merged.RatingKeys);
        Assert.True(merged.Apply);
        Assert.Equal("plex_webhook", merged.Source);
        Assert.Equal(new TriggerRequest(["3"], false, "trigger_token"), Dequeue(worker), TriggerRequestComparer.Instance);
    }

    [Fact]
    public void AScopedRequestIsNotMergedIntoAFullRun()
    {
        var worker = Worker();
        worker.TryEnqueue(new TriggerRequest(null, true, "poll"));
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(["1"], true, "plex_webhook")));
        Assert.Null(Dequeue(worker).RatingKeys);
        Assert.Equal(["1"], Dequeue(worker).RatingKeys);
    }

    [Fact]
    public void ARequestWithTooManyRatingKeysIsRejected()
    {
        var worker = Worker();
        var atLimit = Keys(1, ReconcileWorker.MaxRatingKeysPerRequest);
        Assert.Equal(EnqueueOutcome.Rejected, worker.TryEnqueue(new TriggerRequest([.. atLimit, "999999"], true, "t")));
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(atLimit, true, "t")));
    }

    [Fact]
    public void AMergeThatWouldPassTheKeyLimitTakesANewPlace()
    {
        var worker = Worker();
        worker.TryEnqueue(new TriggerRequest(Keys(1, ReconcileWorker.MaxRatingKeysPerRequest), true, "t"));
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(["999999"], true, "t")));
        Assert.Equal(ReconcileWorker.MaxRatingKeysPerRequest, Dequeue(worker).RatingKeys!.Count);
        Assert.Equal(["999999"], Dequeue(worker).RatingKeys);
    }

    [Fact]
    public void TheQueueIsBoundedButAFullRunAlwaysFits()
    {
        var worker = Worker();
        var size = ReconcileWorker.MaxRatingKeysPerRequest;
        for (var i = 0; i < ReconcileWorker.MaxQueuedScopedRequests; i++)
            Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(Keys(i * size, size), true, "t")));

        Assert.Equal(EnqueueOutcome.Rejected, worker.TryEnqueue(new TriggerRequest(["99999999"], true, "t")));
        Assert.Equal(EnqueueOutcome.Rejected, worker.TryEnqueue(new TriggerRequest(["99999999"], false, "t")));
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(null, true, "poll")));
        Assert.Equal(ReconcileWorker.MaxQueuedScopedRequests + 1, worker.Status.QueuedRequests);
    }

    [Fact]
    public void EnqueueReturnsTrueOnlyForANewQueueEntry()
    {
        var worker = Worker();
        Assert.True(worker.Enqueue(new TriggerRequest(null, true, "shoko_event")));
        Assert.False(worker.Enqueue(new TriggerRequest(null, true, "shoko_event")));
        Assert.True(worker.Enqueue(new TriggerRequest(["1"], true, "plex_webhook")));
        Assert.False(worker.Enqueue(new TriggerRequest(["1"], true, "plex_webhook")));
        Assert.False(worker.Enqueue(new TriggerRequest(Keys(1, ReconcileWorker.MaxRatingKeysPerRequest + 1), true, "t")));
    }

    // ---- the run turn for other work ----------------------------------------------------------------------------

    [Fact]
    public async Task ExclusiveWorkWaitsForARunToEnd()
    {
        _h.NewWatch();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _plex.Hold = release.Task;
        var worker = Worker();
        var run = worker.RunAndRecordAsync(true, RunScope.Full, "scheduled", Ct);
        var during = new List<DateTimeOffset?>();

        var work = worker.RunExclusiveAsync(_ => { during.Add(worker.Status.RunStartedAt); return Task.CompletedTask; }, Ct);
        Assert.False(work.IsCompleted);
        Assert.Empty(during);

        release.SetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // The run gives up the turn before its own task completes.
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Null(Assert.Single(during));
    }

    [Fact]
    public async Task ARunWaitsForExclusiveWork()
    {
        _h.NewWatch();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = Worker();
        var work = worker.RunExclusiveAsync(_ => release.Task, Ct);

        var run = worker.RunAndRecordAsync(true, RunScope.Full, "scheduled", Ct);
        Assert.False(run.IsCompleted);
        Assert.Null(worker.Status.RunStartedAt);
        Assert.Equal(0, _h.Plex.Reads);

        release.SetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(_h.Plex.Reads > 0);
    }

    [Fact]
    public async Task ExclusiveWorkWaitsForShokosStart()
    {
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);
        var ran = false;

        var work = worker.RunExclusiveAsync(_ => { ran = true; return Task.CompletedTask; }, Ct);
        Assert.False(work.IsCompleted);
        Assert.False(ran);

        startup.SetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(ran);
    }

    [Fact]
    public async Task AFailureReleasesTheTurnAndLeavesTheStatus()
    {
        _h.NewWatch();
        var worker = Worker();
        var before = worker.Status;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.RunExclusiveAsync(_ => Task.FromException(new InvalidOperationException("boom")), Ct));

        Assert.Same(before, worker.Status);
        await worker.RunAndRecordAsync(true, RunScope.Full, "scheduled", Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(WorkerStatus.Ok, worker.Status.LastStatus);
    }

    // ---- loop --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task QueuedTriggersRunOneAfterAnotherAndShutdownStopsTheLoop()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _plex.Hold = release.Task;
        var worker = Worker();
        await worker.StartAsync(Ct);

        Assert.True(worker.Enqueue(new TriggerRequest(["rk1"], true, "plex_webhook")));
        await Until(worker, s => s.RunStartedAt is not null);
        Assert.True(worker.Enqueue(new TriggerRequest(["rk2"], true, "plex_webhook")));
        Assert.Equal(1, worker.Status.QueuedRequests);
        Assert.Empty(_h.Shoko.Writes);

        release.SetResult();
        await Until(worker, s => s is { QueuedRequests: 0, RunStartedAt: null } && _h.Shoko.Writes.Count == 2);

        Assert.Equal([1, 2], _h.Shoko.Writes.Select(w => w.FileId));
        await worker.StopAsync(Ct);
        Assert.False(worker.Status.LoopRunning);
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.NotNull(worker.LastRun);
    }

    [Fact]
    public async Task AnActiveRunShowsItsModeAndSourceAndWhatWaitsBehindIt()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _plex.Hold = release.Task;
        var worker = Worker();
        await worker.StartAsync(Ct);
        Assert.Null(worker.Status.ActiveApply);
        Assert.Null(worker.Status.ActiveSource);

        worker.Enqueue(new TriggerRequest(null, false, "web_ui"));
        await Until(worker, s => s.RunStartedAt is not null);
        worker.Enqueue(new TriggerRequest(null, true, "poll"));

        var active = worker.Status;
        Assert.Equal(Start, active.RunStartedAt);
        Assert.False(active.ActiveApply);
        Assert.Equal("web_ui", active.ActiveSource);
        Assert.Equal(1, active.QueuedRequests);

        release.SetResult();
        await Until(worker, s => s is { QueuedRequests: 0, RunStartedAt: null, LastStatus: "ok" } && _h.Plex.Reads == 2); // both ran
        Assert.Null(worker.Status.ActiveApply);
        Assert.Null(worker.Status.ActiveSource);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task PollingRunsOnStartupAndAgainEveryInterval()
    {
        _h.Config.PollMinutes = 15;
        _h.NewWatch();
        var worker = Worker();
        await worker.StartAsync(Ct);
        await Until(worker, s => s is { LoopRunning: true, LastStatus: "ok" });

        Assert.Equal(15, worker.Status.EffectivePollMinutes);
        Assert.Equal(Start + TimeSpan.FromMinutes(15), worker.Status.NextPollAt);
        Assert.Equal(Start, worker.Status.LastRunAt);
        Assert.Single(_h.Shoko.Writes);
        var readsAfterStartup = _h.Plex.Reads;

        _time.Advance(TimeSpan.FromMinutes(15));
        await Until(worker, s => s.LastRunAt == Start + TimeSpan.FromMinutes(15));

        Assert.Equal(Start + TimeSpan.FromMinutes(30), worker.Status.NextPollAt);
        Assert.Equal(readsAfterStartup * 2, _h.Plex.Reads);
        await worker.StopAsync(Ct);
    }

    // ---- waiting for Shoko to start ------------------------------------------------------------------------------

    [Fact]
    public async Task RunsWaitUntilShokoHasStarted()
    {
        _h.Config.PollMinutes = 15;
        _h.NewWatch(1, 1001, 51, "rk1");
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);

        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.True(worker.Status.LoopRunning);
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(["rk1"], true, "plex_webhook")));
        Assert.Equal(0, _h.Plex.Reads);

        startup.SetResult();
        var sections = _h.Rules.PlexSections!.Count;
        await Until(worker, s => s is { QueuedRequests: 0, RunStartedAt: null, LastStatus: "ok" } && _h.Plex.Reads == 2 * sections);

        Assert.Equal(0, worker.ConsecutiveFailures);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task StartupFailureIsRecordedAndNothingRuns()
    {
        _h.Config.PollMinutes = 15;
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);

        startup.SetException(new StartupFailedException("database is broken", new InvalidOperationException("inner")));
        await Until(worker, s => s.LastStatus == "error:StartupFailedException");

        Assert.Equal(1, worker.ConsecutiveFailures);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error);
        await worker.StopAsync(Ct);
        Assert.False(worker.Status.LoopRunning);
        Assert.Equal(0, _h.Plex.Reads);
    }

    private ReconcileWorker WorkerWhoseStartupThrowsSynchronously()
    {
        var shoko = new Mock<ISystemService>();
        shoko.Setup(x => x.IsStarted).Returns(false);
        shoko.Setup(x => x.WaitForStartupAsync()).Throws(new InvalidOperationException("boom"));
        return new ReconcileWorker(_runner, _settings, _log, Unprobed(), _time, shoko.Object);
    }

    private async Task AssertUnexpectedStartupFailureIsOneFailedRun(ReconcileWorker worker)
    {
        _h.Config.PollMinutes = 15;
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == "error:InvalidOperationException");

        Assert.Equal(1, worker.ConsecutiveFailures);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(EnqueueOutcome.Rejected, worker.TryEnqueue(new TriggerRequest(null, true, "trigger")));
        await worker.StopAsync(Ct);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.False(worker.Status.LoopRunning);
        Assert.Equal("error:InvalidOperationException", worker.Status.LastStatus);
        Assert.Equal(1, worker.ConsecutiveFailures);
        Assert.Equal(0, _h.Plex.Reads);
    }

    [Fact]
    public async Task AStartupWaitThatThrowsSynchronouslyIsOneFailedRun() =>
        await AssertUnexpectedStartupFailureIsOneFailedRun(WorkerWhoseStartupThrowsSynchronously());

    [Fact]
    public async Task AStartupWaitThatFaultsWithAnyOtherErrorIsOneFailedRun()
    {
        var startup = NewStartup();
        startup.SetException(new InvalidOperationException("boom"));
        await AssertUnexpectedStartupFailureIsOneFailedRun(WorkerWaitingFor(startup));
    }

    [Fact]
    public async Task AStartupFailureRefusesFurtherRequests()
    {
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);

        startup.SetException(new StartupFailedException("database is broken", new InvalidOperationException("inner")));
        await Until(worker, s => s.LastStatus == "error:StartupFailedException");

        Assert.Equal(EnqueueOutcome.Rejected, worker.TryEnqueue(new TriggerRequest(null, true, "trigger")));
        await worker.StopAsync(Ct);
    }

    // Emptying the queue and closing it used to be two steps, and a request that arrived between them stayed queued
    // for good. The caller here arrives at exactly that point: when the emptied queue is published.
    [Fact]
    public async Task AStartupFailureEmptiesAndClosesTheQueueInOneStep()
    {
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);
        Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(["rk1"], true, "plex_webhook")));
        var answers = new List<EnqueueOutcome>();
        worker.StatusChanged += s =>
        {
            if (s is { StartupFailed: true, QueuedRequests: 0 } && answers.Count == 0)
                answers.Add(worker.TryEnqueue(new TriggerRequest(null, true, "trigger")));
        };

        startup.SetException(new StartupFailedException("database is broken", new InvalidOperationException("inner")));
        await Until(worker, _ => answers.Count == 1);
        await worker.StopAsync(Ct);

        Assert.Equal([EnqueueOutcome.Rejected], answers);
        Assert.Equal(0, worker.Status.QueuedRequests);
        Assert.False(worker.TryDequeue(out _));
        Assert.Equal(EnqueueOutcome.Rejected, worker.TryEnqueue(new TriggerRequest(["rk2"], true, "plex_webhook")));
        Assert.Equal(0, worker.Status.QueuedRequests);
    }

    [Fact]
    public async Task AStartupFailureMakesHealthzUnhealthyAtOnce()
    {
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);

        startup.SetException(new StartupFailedException("database is broken", new InvalidOperationException("inner")));
        await Until(worker, s => s.StartupFailed);

        var health = PxarHealth.Evaluate(worker.Status, 0, worker.Status.Heartbeat!.Value);
        Assert.Equal(1, health.FailedRuns);
        Assert.Equal("ok", health.Loop);
        Assert.False(health.Ok);
        Assert.Equal("Shoko failed to start; the plugin does not run", health.Unhealthy);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task AScheduledRunThatFindsShokoNotReadyStaysWaitingAfterStartUp()
    {
        _h.Config.PollMinutes = 0;
        // Continuations run inline and in order: the scheduled run resumes and fails before the loop resumes.
        var startup = new TaskCompletionSource();
        var worker = WorkerWaitingFor(startup);
        var run = worker.RunAndRecordAsync(true, RunScope.Full, "scheduled", Ct);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);
        _plex.Throw = NotReady();

        startup.SetResult();
        await Assert.ThrowsAnyAsync<Exception>(() => run);
        await Until(worker, s => s.EffectivePollMinutes is not null); // the loop is past its start-up wait

        Assert.Equal(WorkerStatus.Waiting, worker.Status.LastStatus);
        Assert.Equal(0, worker.ConsecutiveFailures);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task AStartupTaskCancelledByShokoWhileRunningIsOneFailedRun()
    {
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);

        startup.SetCanceled(Ct);
        await Until(worker, s => s.LastStatus == "error:TaskCanceledException");

        Assert.Equal(1, worker.ConsecutiveFailures);
        await worker.StopAsync(Ct);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public void WaitingKeepsAnExistingFailureStreak()
    {
        var worker = Worker();
        worker.Update(s => s with { ConsecutiveFailures = 2, LastStatus = "error:PlexException" });

        worker.MarkWaiting();

        Assert.Equal(WorkerStatus.Waiting, worker.Status.LastStatus);
        Assert.Equal(2, worker.ConsecutiveFailures);
    }

    [Fact]
    public async Task AlreadyStartedShokoRunsAtOnce()
    {
        _h.Config.PollMinutes = 15;
        _h.NewWatch();
        var startup = NewStartup();
        startup.SetResult();
        var seen = new List<string?>();
        var worker = WorkerWaitingFor(startup);
        worker.StatusChanged += s => { lock (seen) seen.Add(s.LastStatus); };
        await worker.StartAsync(Ct);
        await Until(worker, s => s is { LoopRunning: true, LastStatus: "ok" });

        lock (seen)
            Assert.DoesNotContain(WorkerStatus.Waiting, seen);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task StopWhileWaitingExitsCleanly()
    {
        _h.Config.PollMinutes = 15;
        var worker = WorkerWaitingFor(NewStartup());
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);

        await worker.StopAsync(Ct);

        Assert.False(worker.Status.LoopRunning);
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.Equal(0, _h.Plex.Reads);
    }

    // ---- Shoko's database not ready during a run -----------------------------------------------------------------

    private static Exception NotReady() => new global::Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException("not ready");

    /// <summary>Wraps a FakeTimeProvider and reports each one-shot timer (a <c>Task.Delay</c>) as it is created.</summary>
    internal sealed class DelayRecordingTime(FakeTimeProvider inner) : TimeProvider
    {
        private readonly SemaphoreSlim _created = new(0);
        private readonly Queue<TimeSpan> _dues = new();

        public FakeTimeProvider Inner => inner;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (period == Timeout.InfiniteTimeSpan)
            {
                lock (_dues)
                    _dues.Enqueue(dueTime);
                _created.Release();
            }
            return timer;
        }

        /// <summary>Waits for the next delay to be registered and returns how long it is.</summary>
        public async Task<TimeSpan> NextDelayAsync()
        {
            Assert.True(await _created.WaitAsync(TimeSpan.FromSeconds(30), Ct));
            lock (_dues)
                return _dues.Dequeue();
        }
    }

    private ReconcileWorker WorkerOn(TimeProvider clock) => new(_runner, _settings, _log, Unprobed(), clock);

    [Fact]
    public async Task NotReadyRunIsRetriedWithBackOff()
    {
        _h.NewWatch();
        var attempts = new SemaphoreSlim(0);
        var count = 0;
        _h.Plex.OnList = () =>
        {
            var n = Interlocked.Increment(ref count);
            attempts.Release();
            if (n <= 3)
                throw NotReady();
        };
        Assert.Single(_h.Rules.PlexSections!);
        var clock = new DelayRecordingTime(_time);
        var worker = WorkerOn(clock);
        await worker.StartAsync(Ct);
        worker.Update(s => s with { LastError = "stale" });
        worker.TryEnqueue(new TriggerRequest(null, true, "test"));

        foreach (var (attempt, seconds) in new[] { (1, 15), (2, 30), (3, 60) })
        {
            Assert.True(await attempts.WaitAsync(TimeSpan.FromSeconds(30), Ct));
            Assert.Equal(TimeSpan.FromSeconds(seconds), await clock.NextDelayAsync());
            await Until(worker, s => s.LastStatus == WorkerStatus.Waiting && s.RunStartedAt is null);
            Assert.Equal(attempt, Volatile.Read(ref count));
            Assert.Equal(0, worker.ConsecutiveFailures);
            Assert.Null(worker.Status.LastError);
            Assert.DoesNotContain(WorkerStatus.ErrorPrefix, worker.Status.LastStatus);

            _time.Advance(TimeSpan.FromSeconds(seconds - 1));
            Assert.Equal(attempt, Volatile.Read(ref count));

            _time.Advance(TimeSpan.FromSeconds(1));
        }

        await Until(worker, s => s is { LastStatus: "ok", QueuedRequests: 0, RunStartedAt: null });
        Assert.Equal(4, Volatile.Read(ref count));
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.Single(Directory.GetFiles(_tmp.File("reports"), "*.json"));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task NotReadyRunLogsOneInformationLinePerWait()
    {
        _h.NewWatch();
        _h.Plex.OnList = () => throw NotReady();
        var clock = new DelayRecordingTime(_time);
        var worker = WorkerOn(clock);
        await worker.StartAsync(Ct);
        worker.TryEnqueue(new TriggerRequest(null, true, "test"));
        await clock.NextDelayAsync();
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);

        Assert.Single(_log.Entries, e => e.Message.Contains("Shoko is still starting"));
        Assert.All(_log.Entries, e => Assert.Null(e.Exception));
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task ARunScopedToEpisodesAppliesOnlyThoseEpisodesAndRecordsTheQuickActionSource()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        var worker = Worker();

        var result = await worker.RunScopedAsync(new HashSet<int> { 52 }, RunSources.QuickAction, Ct);

        Assert.Equal([2], _h.Shoko.Writes.Select(w => w.FileId));
        var meta = Meta(result)!;
        Assert.Equal("quick_action", meta.Source);
        Assert.Equal("apply", meta.Mode);
        Assert.False(meta.Full);
        Assert.Same(result, worker.LastRun);
    }

    [Fact]
    public async Task ARunScopedToEpisodesDoesNotTakePartInTheRecheckBookkeeping()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        var worker = Worker();

        var result = await worker.RunScopedAsync(new HashSet<int> { 99 }, RunSources.QuickAction, Ct);

        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(result.UnplayedRequested);
        Assert.False(Meta(result)!.Full);
    }

    [Fact]
    public async Task ARunScopedToEpisodesLeavesAWaitingKeyPendingAndUntaken()
    {
        // rk1 is a waiting key whose item Plex has not played. A quick action must neither look at it (no
        // PendingRechecks in its scope) nor use up one of its attempts.
        _h.AddFile(1, 1001, 51, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 0);
        _h.Shoko.MyList.Add(RunnerHarness.Ml(1001, 51));
        var worker = Worker();
        worker.Rechecks.Owner.Defer("rk1");

        var result = await worker.RunScopedAsync(new HashSet<int> { 99 }, RunSources.QuickAction, Ct);

        Assert.Empty(result.UnplayedRequested);
        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.Equal(0, worker.Rechecks.Owner.Attempt("rk1"));
        _time.Advance(RecheckSchedule.Delays[0]);
        Assert.Equal(["rk1"], worker.Rechecks.Owner.TakeDue());
    }

    [Fact]
    public async Task ADirectNotReadyRunLogsOnceAndWaits()
    {
        _h.NewWatch();
        _h.Plex.OnList = () => throw NotReady();
        var worker = Worker();
        worker.Update(s => s with { LastError = "stale" });

        await Assert.ThrowsAsync<global::Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException>(
            () => worker.RunAndRecordAsync(true, RunScope.Full, "scheduled_action", Ct));

        Assert.Single(_log.Entries, e => e is { Level: LogLevel.Information, Exception: null } && e.Message.Contains("Shoko is still starting"));
        Assert.Equal(WorkerStatus.Waiting, worker.Status.LastStatus);
        Assert.Null(worker.Status.LastError);
        Assert.Equal(0, worker.ConsecutiveFailures);
    }

    [Fact]
    public async Task NotReadyFromSettingsReadIsWaiting()
    {
        _h.NewWatch();
        var clock = new DelayRecordingTime(_time);
        var worker = WorkerOn(clock);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.EffectivePollMinutes is not null);
        var reads = 0;
        _settings.Throw = NotReady();
        _settings.OnRead = () =>
        {
            if (Interlocked.Increment(ref reads) > 1)
                _settings.Throw = null;
        };
        worker.TryEnqueue(new TriggerRequest(null, true, "test"));

        Assert.Equal(TimeSpan.FromSeconds(15), await clock.NextDelayAsync());
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting);
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.Equal(0, _h.Plex.Reads);

        _time.Advance(TimeSpan.FromSeconds(15));
        await Until(worker, s => s is { LastStatus: "ok", QueuedRequests: 0, RunStartedAt: null });

        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task StopDuringBackOffExitsCleanly()
    {
        _h.NewWatch();
        _h.Plex.OnList = () => throw NotReady();
        var clock = new DelayRecordingTime(_time);
        var worker = WorkerOn(clock);
        await worker.StartAsync(Ct);
        worker.TryEnqueue(new TriggerRequest(null, true, "test"));
        await clock.NextDelayAsync();
        await Until(worker, s => s.LastStatus == WorkerStatus.Waiting && s.RunStartedAt is null);

        await worker.StopAsync(Ct);

        Assert.False(worker.Status.LoopRunning);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task ScheduledRunWaitsForStartup()
    {
        var startup = NewStartup();
        var worker = WorkerWaitingFor(startup);

        var run = worker.RunAndRecordAsync(true, RunScope.Full, "scheduled", Ct);
        Assert.False(run.IsCompleted);
        Assert.Equal(0, _h.Plex.Reads);

        startup.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(_h.Plex.Reads > 0);
        Assert.Equal(WorkerStatus.Ok, worker.Status.LastStatus);
    }

    [Fact]
    public async Task PollMinutesZeroNeverPolls()
    {
        _h.Config.PollMinutes = 0;
        _h.NewWatch();
        var worker = Worker();
        await worker.StartAsync(Ct);
        // Not LoopRunning: that is set before the loop decides whether to poll, and the heartbeat does not wait for it.
        await Until(worker, s => s.EffectivePollMinutes == 0);

        _time.Advance(TimeSpan.FromDays(2));
        await Until(worker, s => s.Heartbeat == Start + TimeSpan.FromDays(2)); // the timers were serviced

        Assert.Equal(0, worker.Status.EffectivePollMinutes);
        Assert.Null(worker.Status.NextPollAt);
        Assert.Equal(0, worker.Status.QueuedRequests);
        await worker.StopAsync(Ct);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Null(worker.Status.LastRunAt);
    }

    [Fact]
    public async Task TheIdleLoopBeatsEveryMinute()
    {
        var worker = Worker();
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LoopRunning);
        Assert.Equal(Start, worker.Status.Heartbeat);

        _time.Advance(ReconcileWorker.HeartbeatInterval);
        await Until(worker, s => s.Heartbeat == Start + ReconcileWorker.HeartbeatInterval);
        _time.Advance(ReconcileWorker.HeartbeatInterval);
        await Until(worker, s => s.Heartbeat == Start + 2 * ReconcileWorker.HeartbeatInterval);

        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task AStoredPollIntervalAboveTheCeilingIsClampedNotFatal()
    {
        _h.Config.PollMinutes = int.MaxValue;
        var worker = Worker();
        await worker.StartAsync(Ct);
        await Until(worker, s => s is { LoopRunning: true, LastStatus: "ok" });

        Assert.Equal(PlexReconcilerConfig.MaxPollMinutes, worker.Status.EffectivePollMinutes);
        Assert.Equal(Start + TimeSpan.FromMinutes(PlexReconcilerConfig.MaxPollMinutes), worker.Status.NextPollAt);
        await worker.StopAsync(Ct);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    // ---- unloadable settings ------------------------------------------------------------------------------------

    private sealed class ConfigurationValidationFailure() : Exception("PathMap: secret-detail");

    [Fact]
    public async Task UnloadableSettingsAtStartLeaveTheLoopRunningWithPollingOff()
    {
        _settings.Throw = new ConfigurationValidationFailure();
        var worker = Worker();
        await worker.StartAsync(Ct);
        await Until(worker, s => s is { LoopRunning: true, EffectivePollMinutes: not null });

        var status = worker.Status;
        Assert.Equal(0, status.EffectivePollMinutes);
        Assert.Equal("error:ConfigurationValidationFailure", status.LastStatus);
        Assert.StartsWith("The plugin settings could not be loaded (ConfigurationValidationFailure)", status.LastError);
        Assert.DoesNotContain("secret-detail", status.LastError);
        Assert.False(worker.ExecuteTask!.IsCompleted);
        await worker.StopAsync(Ct);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ARequestThatFindsTheSettingsUnloadableIsReportedAndTheNextOneRuns()
    {
        _h.NewWatch();
        var worker = Worker();
        await worker.StartAsync(Ct);
        // Past the start-up read of the poll interval: that read would fail too and count a second failure.
        await Until(worker, s => s.EffectivePollMinutes is not null);

        _settings.Throw = new ConfigurationValidationFailure();
        Assert.True(worker.Enqueue(new TriggerRequest(null, true, "web_ui")));
        await Until(worker, s => s.LastStatus == "error:ConfigurationValidationFailure");

        var failed = worker.Status;
        Assert.True(failed.LoopRunning);
        Assert.StartsWith("The plugin settings could not be loaded (ConfigurationValidationFailure)", failed.LastError);
        Assert.Contains("reconcile rules file", failed.LastError);
        Assert.Equal(1, failed.ConsecutiveFailures);
        Assert.Null(failed.RunStartedAt);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error && e.Exception is ConfigurationValidationFailure);

        _settings.Throw = null;
        Assert.True(worker.Enqueue(new TriggerRequest(null, true, "web_ui")));
        await Until(worker, s => s.LastStatus == "ok");

        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.Single(_h.Shoko.Writes);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task SettingsThatStopLoadingMidRunAreReportedTheSameWay()
    {
        var worker = Worker();
        _plex.Throw = null;
        _h.NewWatch();
        // The worker's own check (settings, then rules) succeeds; the runner's first read fails.
        var reads = 0;
        _settings.OnRead = () =>
        {
            if (++reads > 2)
                throw new ConfigurationValidationFailure();
        };

        await worker.RunOneAsync(new TriggerRequest(null, true, "poll"), Ct);

        Assert.Equal("error:ConfigurationValidationFailure", worker.Status.LastStatus);
        Assert.Equal("ConfigurationValidationFailure", worker.Status.LastError);
        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public void AWatchedEventWithUnloadableSettingsQueuesNothingAndDoesNotThrow()
    {
        var worker = Worker();
        _h.Config.EnableR1EventTrigger = true;
        _settings.Throw = new ConfigurationValidationFailure();
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.PlaybackEnd, true), worker, _settings, _ => false);
        Assert.False(worker.TryDequeue(out _));
    }

    [Fact]
    public async Task AHugeStoredSnapshotAgeAndBlankPathMapRowsDoNotStopARun()
    {
        _h.Config.SnapshotMaxAgeHours = int.MaxValue;
        _h.Rules.PathMap = [new PathMapEntry("", ""), null!, new PathMapEntry("/plex", "/shoko"), new PathMapEntry(" ", "/x")];
        _h.NewWatch();
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, true, "poll"), Ct);

        Assert.Equal("ok", worker.Status.LastStatus);
        Assert.Single(_h.Shoko.Writes);
    }

    [Fact]
    public async Task ShutdownMidRunLeavesNoPendingRow()
    {
        _h.Shoko.MyList.Add(Ml(12345, 50, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv");
        var worker = Worker();
        var stopping = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        // cancels the token, then waits for this run
        _h.Plex.OnScrobble = _ => stopping.TrySetResult(worker.StopAsync(CancellationToken.None));
        await worker.StartAsync(Ct);
        worker.Enqueue(new TriggerRequest(null, true, "test"));
        await await stopping.Task.WaitAsync(Ct);
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Empty(_h.Ledger.R1MarkedKeys().Except(["rk1"]));
        Assert.True(_h.Ledger.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"));
    }

    [Fact]
    public async Task ConsumerLoopExitMakesTheWorkerStale()
    {
        var worker = Worker();
        await worker.StartAsync(Ct);
        await Until(worker, s => s.LoopRunning);

        worker.CompleteQueue();
        await Until(worker, s => !s.LoopRunning);

        var report = Web.PxarHealth.Evaluate(worker.Status, 15, _time.GetUtcNow());
        Assert.Equal("stale", report.Loop);
        Assert.Equal(EnqueueOutcome.Rejected, worker.TryEnqueue(new TriggerRequest(null, true, "late")));
        await worker.StopAsync(Ct);
    }

    // ---- outcomes ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task APlexFailureIsCountedLoggedWithTheExceptionAndKeepsItsMessage()
    {
        var failure = new PlexException("Plex answered 503 for /library/sections/4/all", kind: PlexFailureKind.NoAnswer);
        _plex.Throw = failure;
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, false, "test"), Ct);

        var status = worker.Status;
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.Equal("error:PlexException", status.LastStatus);
        Assert.Equal("Plex answered 503 for /library/sections/4/all", status.LastError);
        Assert.Equal(PlexFailureKind.NoAnswer, status.LastPlexFailure);
        Assert.Null(status.RunStartedAt);
        var entry = Assert.Single(_log.Entries, e => e.Level == LogLevel.Error);
        Assert.Same(failure, entry.Exception);
        Assert.Contains("test", entry.Message);
    }

    [Fact]
    public async Task AnUnexpectedFailureShowsOnlyItsTypeName()
    {
        _plex.Throw = new InvalidOperationException("connection string with a password");
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, false, "test"), Ct);

        Assert.Equal("error:InvalidOperationException", worker.Status.LastStatus);
        Assert.Equal("InvalidOperationException", worker.Status.LastError);
        Assert.Null(worker.Status.LastPlexFailure);
    }

    [Fact]
    public async Task AnUnavailableLedgerSaysWhyWithoutNamingThePath()
    {
        File.WriteAllText(_h.LedgerPath, new string('x', 4096));
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, true, "test"), Ct);

        Assert.Equal("error:LedgerUnavailableException", worker.Status.LastStatus);
        Assert.StartsWith("the ledger is unavailable: corrupt", worker.Status.LastError);
        Assert.DoesNotContain(_h.LedgerPath, worker.Status.LastError);
        Assert.Equal(1, worker.ConsecutiveFailures);
    }

    [Fact]
    public async Task AnUnreadableLedgerRowFailsTheRunAndNamesTheRow()
    {
        _h.NewWatch();
        var worker = Worker();
        await worker.RunOneAsync(new TriggerRequest(null, true, "poll"), Ct);
        Assert.Equal("ok", worker.Status.LastStatus);
        _h.ExecLedger("UPDATE actions SET when_ts = 'yesterday' WHERE id = 1");

        await worker.RunOneAsync(new TriggerRequest(null, true, "poll"), Ct);

        var status = worker.Status;
        Assert.Equal(WorkerStatus.LedgerUnreadable, status.LastStatus);
        Assert.Equal("ledger_unreadable", status.LastStatus);
        Assert.StartsWith("Ledger row 1 cannot be read", status.LastError);
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.NotNull(status.LastRun);
        Assert.DoesNotContain(_h.LedgerPath, status.LastError);
    }

    [Theory]
    [InlineData(null, "library_unavailable", true)]
    [InlineData("artist", "library_unsupported", true)]
    [InlineData("artist", "library_unsupported", false)]
    public async Task ARunThatReadNoLibraryFailsAndKeepsItsRow(string? type, string reason, bool apply)
    {
        _h.Plex.Sections = type is null ? [] : [new PlexSection(4, "Secret title", type)];
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, apply, RunSources.Poll), Ct);
        await worker.RunOneAsync(new TriggerRequest(null, apply, RunSources.Poll), Ct);

        var status = worker.Status;
        Assert.Equal(WorkerStatus.NoLibraryRead, status.LastStatus);
        Assert.Equal("no_library_read", status.LastStatus);
        Assert.StartsWith("None of the selected Plex libraries could be read", status.LastError);
        Assert.Contains("\"Choose libraries\"", status.LastError);
        Assert.DoesNotContain("Secret title", status.LastError);
        Assert.Equal(2, status.ConsecutiveFailures);
        Assert.Equal(reason, Assert.Single(Rows(status.LastRun!))["reason"]);
    }

    [Fact]
    public async Task ARunThatReadOneOfItsLibrariesIsOk()
    {
        _h.Rules.PlexSections = [4, 7];
        _h.Plex.Sections = [new PlexSection(4, "Anime", "show")]; // the library is empty, but it was read
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);

        Assert.Equal("ok", worker.Status.LastStatus);
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.Equal("library_unavailable", Assert.Single(Rows(worker.LastRun!))["reason"]);
    }

    [Fact]
    public async Task AnUnreadableLedgerRowIsNamedBeforeTheLibraries()
    {
        _h.NewWatch();
        await _h.Run();
        _h.ExecLedger("UPDATE actions SET when_ts = 'yesterday' WHERE id = 1");
        _h.Plex.Sections = [];
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);
        Assert.Equal(WorkerStatus.LedgerUnreadable, worker.Status.LastStatus);

        _h.Shoko.Unavailable = true;
        await worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);
        Assert.Equal(WorkerStatus.SnapshotUnavailable, worker.Status.LastStatus);
    }

    [Theory]
    [InlineData("web_ui")]
    [InlineData("poll")]
    public async Task TheRunRecordsWhatAskedForIt(string source)
    {
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, false, source), Ct);

        Assert.Equal(source, Meta(worker.LastRun!)!.Source);
    }

    [Fact]
    public async Task AThrownRunLeavesNoResultBesideItsFailureTime()
    {
        var worker = Worker();
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), Ct);
        Assert.NotNull(worker.LastRun);

        _time.Advance(TimeSpan.FromMinutes(3));
        _plex.Throw = new PlexException("boom");
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), Ct);

        Assert.Null(worker.LastRun);
        Assert.Equal(Start + TimeSpan.FromMinutes(3), worker.LastRunAt);
    }

    [Fact]
    public async Task AnUnavailableSnapshotIsCountedWithItsReason()
    {
        _h.Shoko.Unavailable = true;
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), Ct);

        Assert.Equal("snapshot_unavailable", worker.Status.LastStatus);
        Assert.Equal("MyList unavailable", worker.Status.LastError);
        Assert.Equal(1, worker.ConsecutiveFailures);
        Assert.NotNull(worker.LastRun);
    }

    [Fact]
    public async Task AFailedWriteIsCounted()
    {
        _h.Shoko.MyList.Add(Ml(12345, 50, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv");
        _h.Plex.FailFor.Add("rk1");
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(null, true, "t"), Ct);

        Assert.Equal("failed", worker.Status.LastStatus);
        Assert.StartsWith("1 write(s) failed", worker.Status.LastError);
        Assert.Equal(1, worker.ConsecutiveFailures);
    }

    [Fact]
    public async Task FailuresAddUpAndACleanRunResetsThem()
    {
        var worker = Worker();
        _h.Shoko.Unavailable = true;
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), Ct);
        _h.Shoko.Unavailable = false;
        _plex.Throw = new PlexException("boom");
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), Ct);
        Assert.Equal(2, worker.ConsecutiveFailures);

        _plex.Throw = null;
        await worker.RunOneAsync(new TriggerRequest(null, false, "t"), Ct);

        Assert.Equal("ok", worker.Status.LastStatus);
        Assert.Null(worker.Status.LastError);
        Assert.Equal(0, worker.ConsecutiveFailures);
        Assert.NotNull(worker.LastRun);
    }

    [Theory]
    [InlineData("token", "Plex token")]
    [InlineData("url", "Plex URL")]
    [InlineData("sections", "Plex libraries")]
    public async Task ARunWithoutPlexSetUpIsSkippedAndSaysWhatIsMissing(string unset, string named)
    {
        _h.NewWatch();
        var worker = Worker();
        _plex.Throw = new PlexException("boom");
        await worker.RunOneAsync(new TriggerRequest(null, true, "t"), Ct);
        Assert.Equal(1, worker.ConsecutiveFailures);
        _plex.Throw = null;
        if (unset == "token")
            _h.Config.PlexToken = "";
        else if (unset == "url")
            _h.Config.PlexUrl = " ";
        else
            _h.Rules.PlexSections = [];

        await worker.RunOneAsync(new TriggerRequest(null, true, "poll"), Ct);

        var status = worker.Status;
        Assert.Equal(WorkerStatus.NotConfigured, status.LastStatus);
        Assert.Equal("not_configured", status.LastStatus);
        Assert.Equal("Not configured: missing " + named, status.LastError);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Null(status.LastRun);
        Assert.Equal(Start, status.LastRunAt);
        Assert.Null(status.RunStartedAt);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Empty(_h.Shoko.Writes);
        Assert.True(Web.PxarHealth.Evaluate(status with { LoopRunning = true, Heartbeat = Start }, 0, Start).Ok);
    }

    [Fact]
    public void EverythingMissingIsListedTogether() =>
        Assert.Equal(
            ["Plex token", "Plex URL", "Plex libraries"],
            ReconcileWorker.MissingSettings(new PlexReconcilerConfig(), new ReconcileRules()));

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
    public void AWatchedEventQueuesNothingWhileTheTriggerIsOff()
    {
        var worker = Worker();
        _h.Config.EnableR1EventTrigger = false;
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.PlaybackEnd, true), worker, _settings, _ => false);
        Assert.False(worker.TryDequeue(out _));
    }

    [Fact]
    public void AnUnwatchedEventQueuesNothing()
    {
        var worker = Worker();
        _h.Config.EnableR1EventTrigger = true;
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.PlaybackEnd, false), worker, _settings, _ => false);
        Assert.False(worker.TryDequeue(out _));
    }

    [Fact]
    public void AWatchedEventQueuesOneFullApplyRun()
    {
        var worker = Worker();
        _h.Config.EnableR1EventTrigger = true;
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.UserInteraction, true), worker, _settings, _ => false);
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.UserInteraction, true, videoId: 2), worker, _settings, _ => false);

        Assert.Equal(new TriggerRequest(null, true, "shoko_event"), Dequeue(worker));
        Assert.False(worker.TryDequeue(out _));
    }

    [Fact]
    public void TheReconcilersOwnWritesDoNotRetrigger()
    {
        var worker = Worker();
        _h.Config.EnableR1EventTrigger = true;
        Plugin.OnVideoUserDataSaved(Saved(VideoUserDataSaveReason.None, true, videoId: 5), worker, _settings, id => id == 5);
        Assert.False(worker.TryDequeue(out _));
    }

    // ---- re-check of an item Plex has not played yet (D-3 to D-6) ------------------------------------------------

    /// <summary>What asked for each run, in order: the active source as each run starts listing Plex.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<string?> _runSources = new();

    /// <summary>A started worker whose loop is past its start-up; every run's source lands in <see cref="_runSources"/>.</summary>
    private async Task<ReconcileWorker> StartedTracking()
    {
        var worker = Worker();
        _h.Plex.OnList = () => _runSources.Enqueue(worker.Status.ActiveSource);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.EffectivePollMinutes is not null);
        return worker;
    }

    /// <summary>Completes once <paramref name="runs"/> runs have started and the last of them has finished.</summary>
    private Task RunsDone(ReconcileWorker worker, int runs) =>
        Until(worker, s => s is { RunStartedAt: null, QueuedRequests: 0 } && _runSources.Count == runs);

    /// <summary>A Plex item that was never played, for a Shoko file AniDB does not have watched: no action.</summary>
    private void Unplayed(int shokoId, string key)
    {
        _h.Shoko.MyList.Add(Ml(1000 + shokoId, 50 + shokoId));
        _h.AddFile(shokoId, 1000 + shokoId, 50 + shokoId, $"/shoko/a/e{shokoId}.mkv");
        _h.AddItem(key, $"/plex/a/e{shokoId}.mkv");
    }

    /// <summary>Plex records the play late, the way it does once the viewer passes its own threshold.</summary>
    private void PlexRecordsThePlay(string key)
    {
        const string when = "2026-03-01T11:59:00+00:00";
        var index = _h.Plex.Items.FindIndex(i => i.RatingKey == key);
        _h.Plex.Items[index] = _h.Plex.Items[index] with { ViewCount = 1, LastViewedAt = Ts(when) };
        _h.AddPlay(key, when);
    }

    [Fact]
    public async Task AWebhookItemPlexPlaysLaterIsWrittenByItsReCheckWithoutAPoll()
    {
        Unplayed(1, "rk1");
        var worker = await StartedTracking();

        worker.Enqueue(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook));
        await RunsDone(worker, 1);
        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.Equal(Start + RecheckSchedule.Delays[0], worker.Rechecks.Owner.NextDueAt);
        Assert.Empty(_h.Shoko.Writes);

        PlexRecordsThePlay("rk1");
        _time.Advance(RecheckSchedule.Delays[0]);
        await RunsDone(worker, 2);

        Assert.Equal([RunSources.PlexWebhook, RunSources.Recheck], _runSources);
        Assert.Equal(1, Assert.Single(_h.Shoko.Writes).FileId);
        Assert.Equal(Start + RecheckSchedule.Delays[0], worker.LastRunAt);
        Assert.Equal(RunSources.Recheck, Meta(worker.LastRun!)!.Source);
        Assert.False(worker.Rechecks.Owner.IsPending("rk1"));
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task AnItemPlexNeverPlaysIsReCheckedAfterEachDelayAndThenGivenUp()
    {
        Unplayed(1, "rk1");
        var worker = await StartedTracking();
        worker.Enqueue(new TriggerRequest(["rk1"], true, RunSources.TriggerToken));
        await RunsDone(worker, 1);

        var at = Start;
        var delays = RecheckSchedule.Delays;
        for (var i = 0; i < delays.Count; i++)
        {
            at += delays[i];
            Assert.Equal(at, worker.Rechecks.Owner.NextDueAt);
            _time.Advance(delays[i]);
            await RunsDone(worker, i + 2);
            Assert.Equal(at, worker.LastRunAt);
        }

        Assert.False(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.Equal(0, worker.Rechecks.Owner.Count);
        Assert.Equal([RunSources.TriggerToken, RunSources.Recheck, RunSources.Recheck, RunSources.Recheck], _runSources);
        Assert.Single(_log.Entries, e => e.Message.Contains("gave up", StringComparison.Ordinal) && e.Message.Contains("rk1", StringComparison.Ordinal));
        foreach (var n in new[] { 1, 2, 3 })
            Assert.Single(_log.Entries, e => e.Message.Contains("deferred", StringComparison.Ordinal) && e.Message.Contains($"(attempt {n}/3)", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("attempt 4/3", StringComparison.Ordinal));

        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(4, _runSources.Count);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task ABurstOfTriggersForOneItemKeepsOnePendingCheckAndAtMostThreeReCheckRuns()
    {
        Unplayed(1, "rk1");
        var worker = await StartedTracking();
        string[] burst = [RunSources.PlexWebhook, RunSources.PlexWebhook, RunSources.TriggerToken];
        for (var i = 0; i < burst.Length; i++)
        {
            worker.Enqueue(new TriggerRequest(["rk1"], true, burst[i]));
            await RunsDone(worker, i + 1);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, worker.Rechecks.Owner.Count);
        Assert.Equal(Start + RecheckSchedule.Delays[0], worker.Rechecks.Owner.NextDueAt); // the first trigger's time is kept

        _time.Advance(RecheckSchedule.Delays[0] - TimeSpan.FromSeconds(30));
        await RunsDone(worker, 4);
        _time.Advance(RecheckSchedule.Delays[1]);
        await RunsDone(worker, 5);
        _time.Advance(RecheckSchedule.Delays[2]);
        await RunsDone(worker, 6);
        Assert.Equal(0, worker.Rechecks.Owner.Count);
        Assert.Equal(3, _runSources.Count(s => s == RunSources.Recheck));
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task StoppingTheWorkerCancelsAPendingReCheckWithoutThrowing()
    {
        Unplayed(1, "rk1");
        var worker = await StartedTracking();
        worker.Enqueue(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook));
        await RunsDone(worker, 1);
        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));

        await worker.StopAsync(Ct);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Error);
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, worker.Status.QueuedRequests);
        Assert.Single(_runSources);
    }

    [Fact]
    public async Task AFullRunResolvesEveryPendingKeyItSeesPlayedAndKeepsTheOthers()
    {
        Unplayed(1, "rk1");
        Unplayed(2, "rk2");
        var worker = await StartedTracking();
        worker.Enqueue(new TriggerRequest(["rk1", "rk2"], true, RunSources.PlexWebhook));
        await RunsDone(worker, 1);
        Assert.Equal(2, worker.Rechecks.Owner.Count);

        PlexRecordsThePlay("rk1");
        worker.Enqueue(new TriggerRequest(null, true, RunSources.Poll));
        await RunsDone(worker, 2);

        Assert.Equal(1, Assert.Single(_h.Shoko.Writes).FileId);
        Assert.False(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.True(worker.Rechecks.Owner.IsPending("rk2"));
        Assert.Equal(Start + RecheckSchedule.Delays[0], worker.Rechecks.Owner.NextDueAt);
        await worker.StopAsync(Ct);
    }

    [Theory]
    [InlineData(RunSources.PlexWebhook, true, true)]
    [InlineData(RunSources.TriggerToken, true, true)]
    [InlineData(RunSources.PlexWebhook, false, false)] // a dry run never leads to a write
    [InlineData(RunSources.TriggerToken, false, false)]
    [InlineData("quick_action", true, false)]
    [InlineData(RunSources.Poll, true, false)]
    [InlineData(RunSources.TriggerApiKey, true, false)]
    [InlineData(RunSources.WebUi, true, false)]
    [InlineData(RunSources.Recheck, true, false)] // a re-check only continues the keys it took
    public async Task OnlyAWebhookOrTokenTriggerStartsAReCheck(string source, bool apply, bool deferred)
    {
        Unplayed(1, "rk1");
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(["rk1"], apply, source), Ct);

        Assert.Equal(deferred, worker.Rechecks.Owner.IsPending("rk1"));
    }

    [Fact]
    public async Task AWebhookForAPlayedItemOrOneNotInPlexStartsNoReCheck()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        var worker = Worker();

        await worker.RunOneAsync(new TriggerRequest(["rk1", "missing"], true, RunSources.PlexWebhook), Ct);

        Assert.Equal(0, worker.Rechecks.Owner.Count);
        Assert.Single(_h.Shoko.Writes);
    }

    [Fact]
    public async Task AWebhookForAPendingItemNowPlayedResolvesIt()
    {
        Unplayed(1, "rk1");
        var worker = Worker();
        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook), Ct);
        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));

        PlexRecordsThePlay("rk1");
        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook), Ct);

        Assert.False(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.Single(_h.Shoko.Writes);
    }

    // ---- the probe before a re-check (P-2 to P-5) ----

    private ReconcileWorker ProbingWorker(TimeProvider? clock = null) => new(_runner, _settings, _log, _plex, clock ?? _time);

    /// <summary>Defers the keys and takes them for their <paramref name="attempt"/>th re-check, as the loop would.</summary>
    private IReadOnlyList<string> TakenFor(ReconcileWorker worker, int attempt, params string[] keys)
    {
        foreach (var key in keys)
            worker.Rechecks.Owner.Defer(key);
        IReadOnlyList<string> due = [];
        for (var i = 0; i < attempt; i++)
        {
            foreach (var key in due)
                worker.Rechecks.Owner.Miss(key);
            _time.Advance(RecheckSchedule.Delays[i]);
            due = worker.Rechecks.Owner.TakeDue();
        }
        return due;
    }

    [Fact]
    public async Task TheProbeMissesAnUnplayedKeyWithoutARun()
    {
        Unplayed(1, "100");
        var worker = ProbingWorker();
        var due = TakenFor(worker, 1, "100");

        var toRun = await worker.Rechecks.ProbeDueAsync(due, Ct);

        Assert.Empty(toRun);
        Assert.Equal(["100"], Assert.Single(_plex.Probes));
        Assert.True(worker.Rechecks.Owner.IsPending("100"));
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.Owner.NextDueAt);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("(attempt 2/3)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheProbeSendsAPlayedKeyAndAKeyPlexDoesNotHaveToTheRun()
    {
        Unplayed(1, "100");
        Unplayed(2, "101");
        PlexRecordsThePlay("101");
        var worker = ProbingWorker();
        var due = TakenFor(worker, 1, "100", "101", "999");

        var toRun = await worker.Rechecks.ProbeDueAsync(due, Ct);

        Assert.Equal(["101", "999"], toRun);
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.Owner.NextDueAt); // only the missed 100 waits for the clock
        Assert.Equal(1, worker.Rechecks.Owner.Attempt("101")); // still taken: its run reports back
        Assert.Equal(1, worker.Rechecks.Owner.Attempt("999"));
    }

    [Fact]
    public async Task TheLastReCheckIsNeverProbed()
    {
        Unplayed(1, "100");
        var worker = ProbingWorker();
        var due = TakenFor(worker, RecheckSchedule.Delays.Count, "100");

        var toRun = await worker.Rechecks.ProbeDueAsync(due, Ct);

        Assert.Equal(["100"], toRun);
        Assert.Empty(_plex.Probes);
        Assert.Equal(RecheckSchedule.Delays.Count, worker.Rechecks.Owner.Attempt("100"));
    }

    [Fact]
    public async Task AFailedProbeSendsEveryDueKeyToTheRunAndLogsTheTypeOnly()
    {
        Unplayed(1, "100");
        var worker = ProbingWorker();
        var due = TakenFor(worker, 1, "100");
        _plex.ThrowOnProbe = new PlexException("probe failed with plex-token in it");

        var toRun = await worker.Rechecks.ProbeDueAsync(due, Ct);

        Assert.Equal(["100"], toRun);
        Assert.Equal(1, worker.Rechecks.Owner.Attempt("100"));
        Assert.Null(worker.Rechecks.Owner.NextDueAt);
        var line = Assert.Single(_log.Entries, e => e.Message.Contains("probe", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Contains(nameof(PlexException), line.Message);
        Assert.DoesNotContain("plex-token", line.Message);
        Assert.Null(line.Exception);
    }

    [Fact]
    public async Task AProbeStoppedByShutdownIsCancelledNotSwallowed()
    {
        Unplayed(1, "100");
        var worker = ProbingWorker();
        var due = TakenFor(worker, 1, "100");
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.Rechecks.ProbeDueAsync(due, stopped.Token));
    }

    [Fact]
    public async Task AWorkerWhoseProbeIsUnavailableSendsEveryDueKeyToTheRun()
    {
        var worker = Worker();
        var due = TakenFor(worker, 1, "100");

        Assert.Equal(["100"], await worker.Rechecks.ProbeDueAsync(due, Ct));
        Assert.Equal(1, worker.Rechecks.Owner.Attempt("100")); // still taken: its run reports back
    }

    // End to end: the trigger run, two probes that cost no run, and the last re-check in full with its gave-up row.
    [Fact]
    public async Task AnItemPlexNeverPlaysCostsOneRunForItsThreeReChecksWhenProbed()
    {
        Unplayed(1, "100");
        var clock = new DelayRecordingTime(_time);
        var worker = ProbingWorker(clock);
        _h.Plex.OnList = () => _runSources.Enqueue(worker.Status.ActiveSource);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.EffectivePollMinutes is not null);

        worker.Enqueue(new TriggerRequest(["100"], true, RunSources.PlexWebhook));
        await RunsDone(worker, 1);

        var delays = RecheckSchedule.Delays;
        for (var i = 0; i < delays.Count; i++)
        {
            Assert.Equal(delays[i], await clock.NextDelayAsync());
            _time.Advance(delays[i]);
        }
        await RunsDone(worker, 2);

        Assert.Equal([RunSources.PlexWebhook, RunSources.Recheck], _runSources);
        Assert.Equal(2, _plex.Probes.Count);
        Assert.False(worker.Rechecks.Owner.IsPending("100"));
        Assert.Single(_log.Entries, e => e.Message.Contains("gave up", StringComparison.Ordinal) && e.Message.Contains("100", StringComparison.Ordinal));
        Assert.Contains(Reasons.RecheckGaveUp, File.ReadAllText(worker.LastRun!.ReportPath));
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task AProbedKeyPlexPlayedMeanwhileIsWrittenByItsReCheckRun()
    {
        Unplayed(1, "100");
        var worker = ProbingWorker();
        _h.Plex.OnList = () => _runSources.Enqueue(worker.Status.ActiveSource);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.EffectivePollMinutes is not null);
        worker.Enqueue(new TriggerRequest(["100"], true, RunSources.PlexWebhook));
        await RunsDone(worker, 1);

        PlexRecordsThePlay("100");
        _time.Advance(RecheckSchedule.Delays[0]);
        await RunsDone(worker, 2);

        Assert.Equal(1, Assert.Single(_h.Shoko.Writes).FileId);
        Assert.Equal(["100"], Assert.Single(_plex.Probes));
        Assert.False(worker.Rechecks.Owner.IsPending("100"));
        await worker.StopAsync(Ct);
    }

    // A re-check the queue has no place for must not drop its keys: with polling off nothing else would look again.
    [Fact]
    public void AReCheckTheQueueRefusesCountsAsAMissAndKeepsItsLaterChecks()
    {
        var worker = Worker();
        worker.Rechecks.Owner.Defer("rk1");
        _time.Advance(RecheckSchedule.Delays[0]);
        var due = worker.Rechecks.Owner.TakeDue();
        var size = ReconcileWorker.MaxRatingKeysPerRequest;
        for (var i = 0; i < ReconcileWorker.MaxQueuedScopedRequests; i++)
            Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(Keys(i * size, size), true, "t")));

        worker.Rechecks.EnqueueRecheck(due);

        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.Equal(1, worker.Rechecks.Owner.Attempt("rk1"));
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.Owner.NextDueAt);
        Assert.Equal(ReconcileWorker.MaxQueuedScopedRequests, worker.Status.QueuedRequests);
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("refused the re-check of 1 item", StringComparison.Ordinal));
    }

    [Fact]
    public void AReCheckTheQueueRefusesIsMissedOnTheScheduleOfItsAccount()
    {
        var worker = Worker();
        worker.Rechecks.Owner.Defer("rk1");
        worker.Rechecks.For(20).Defer("rk1");
        _time.Advance(RecheckSchedule.Delays[0]);
        var due = worker.Rechecks.For(20).TakeDue();
        var size = ReconcileWorker.MaxRatingKeysPerRequest;
        for (var i = 0; i < ReconcileWorker.MaxQueuedScopedRequests; i++)
            Assert.Equal(EnqueueOutcome.Queued, worker.TryEnqueue(new TriggerRequest(Keys(i * size, size), true, "t")));

        worker.Rechecks.EnqueueRecheck(due, 20);

        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.For(20).NextDueAt);
        // The owner's check of the same key was not taken, so it is still the first one and still due.
        Assert.Equal(_time.GetUtcNow(), worker.Rechecks.Owner.NextDueAt);
        Assert.Equal(["rk1"], worker.Rechecks.Owner.TakeDue());
        Assert.Equal(1, worker.Rechecks.Owner.Attempt("rk1"));
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("refused the re-check of 1 item(s) for Plex account 20", StringComparison.Ordinal));
    }

    [Fact]
    public void AReCheckRunCarriesEachKeysAttemptAndOtherRunsCarryNone()
    {
        var worker = Worker();
        worker.Rechecks.Owner.Defer("rk1");
        _time.Advance(RecheckSchedule.Delays[0]);
        Assert.Equal(["rk1"], worker.Rechecks.Owner.TakeDue());

        var recheck = worker.ScopeFor(new TriggerRequest(["rk1"], true, RunSources.Recheck));
        Assert.Equal(new Dictionary<string, int> { ["rk1"] = 1 }, recheck.RecheckAttempts);
        Assert.Equal(["rk1"], recheck.RatingKeys);

        Assert.Null(worker.ScopeFor(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook)).RecheckAttempts);
        var full = worker.ScopeFor(new TriggerRequest(null, true, RunSources.Poll));
        Assert.Null(full.RatingKeys);
        Assert.Null(full.RecheckAttempts);
    }

    [Fact]
    public async Task AReCheckStoppedByAPlexServerChangeIsAFailedRunAndUsesOneAttempt()
    {
        Unplayed(1, "rk1");
        var worker = Worker();
        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook), Ct);
        _time.Advance(RecheckSchedule.Delays[0]);
        Assert.Equal(["rk1"], worker.Rechecks.Owner.TakeDue());

        PlexRecordsThePlay("rk1"); // seen by this run, but it cannot be trusted
        _h.Plex.OnHistory = () => _h.Config.PlexToken = "other-token";
        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.Recheck), Ct);

        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal("error:PlexException", worker.Status.LastStatus);
        Assert.StartsWith("The Plex address or token changed while the run was reading.", worker.Status.LastError);
        Assert.Equal(PlexFailureKind.ServerChanged, worker.Status.LastPlexFailure);
        Assert.Equal(1, worker.Status.ConsecutiveFailures);
        Assert.Equal(1, worker.Rechecks.Owner.Attempt("rk1"));
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.Owner.NextDueAt);
    }

    [Fact]
    public async Task AReCheckRunThatFailsCountsAsAMiss()
    {
        Unplayed(1, "rk1");
        var worker = Worker();
        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook), Ct);
        _time.Advance(RecheckSchedule.Delays[0]);
        Assert.Equal(["rk1"], worker.Rechecks.Owner.TakeDue());

        _plex.Throw = new PlexException("boom");
        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.Recheck), Ct);

        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.Owner.NextDueAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(20L)]
    public async Task AReCheckRunThatReadNoLibraryCountsAsAMiss(long? account)
    {
        _h.MapUser();
        var worker = Worker();
        var waiting = worker.Rechecks.For(account);
        waiting.Defer("rk1");
        _time.Advance(RecheckSchedule.Delays[0]);
        Assert.Equal(["rk1"], waiting.TakeDue());
        _h.Plex.Sections = [];

        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.Recheck, account), Ct);

        Assert.True(waiting.IsPending("rk1"));
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], waiting.NextDueAt);
    }

    [Fact]
    public async Task AFullRunThatReadNoLibraryResolvesNoWaitingKey()
    {
        _h.MapUser();
        var worker = Worker();
        worker.Rechecks.Owner.Defer("rk1");
        worker.Rechecks.For(20).Defer("rk1");
        _h.Plex.Sections = [];

        await worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);

        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.True(worker.Rechecks.For(20).IsPending("rk1"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unreadable")]
    public async Task AReCheckRunSkippedBeforeItStartsCountsAsAMissAndDoesNotStrandItsKey(string why)
    {
        var worker = Worker();
        worker.Rechecks.Owner.Defer("rk1");
        _time.Advance(RecheckSchedule.Delays[0]);
        Assert.Equal(["rk1"], worker.Rechecks.Owner.TakeDue());
        Assert.Null(worker.Rechecks.Owner.NextDueAt); // taken: only its run's report-back can move it
        if (why == "missing")
            _h.Config.PlexToken = "";
        else
            _settings.Throw = new ConfigurationValidationFailure();

        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.Recheck), Ct);

        Assert.Equal(0, _h.Plex.Reads); // the run was skipped
        Assert.True(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.Owner.NextDueAt);
    }

    [Fact]
    public async Task WithMaxPendingKeysWaitingANewKeyIsDroppedWithOneLogLine()
    {
        Unplayed(1, "rk1");
        Unplayed(2, "rk2");
        var worker = Worker();
        for (var i = 0; i < RecheckSchedule.MaxPending; i++)
            worker.Rechecks.Owner.Defer($"k{i}");

        await worker.RunOneAsync(new TriggerRequest(["rk1"], true, RunSources.PlexWebhook), Ct);
        await worker.RunOneAsync(new TriggerRequest(["rk2"], true, RunSources.PlexWebhook), Ct);

        Assert.False(worker.Rechecks.Owner.IsPending("rk1"));
        Assert.False(worker.Rechecks.Owner.IsPending("rk2"));
        Assert.Equal(RecheckSchedule.MaxPending, worker.Rechecks.Owner.Count);
        Assert.Single(_log.Entries, e => e.Message.Contains("wait for a re-check", StringComparison.Ordinal));
    }

    // ---- re-checks per account -----------------------------------------------------------------------------------

    private const string UserPlay = "2026-03-01T11:59:00+00:00";

    private static TriggerRequest Webhook(long? account, params string[] keys) => new(keys, true, RunSources.PlexWebhook, account);

    /// <summary>Runs a webhook for the account, then takes the key for its first re-check, as the loop would.</summary>
    private async Task<ReconcileWorker> WithTakenKeyFor(long account)
    {
        var worker = Worker();
        await worker.RunOneAsync(Webhook(account, "rk1"), Ct);
        _time.Advance(RecheckSchedule.Delays[0]);
        Assert.Equal(["rk1"], worker.Rechecks.For(account).TakeDue());
        return worker;
    }

    private static TriggerRequest RecheckOf(long account) => new(["rk1"], true, RunSources.Recheck, account);

    [Fact]
    public async Task AMappedAccountsItemWaitsForThatAccountAndIsWrittenByItsReCheck()
    {
        _h.NewWatch(); // the owner has played it, which says nothing about account 20
        _h.MapUser();
        var worker = await StartedTracking();

        worker.Enqueue(Webhook(20, "rk1"));
        await RunsDone(worker, 1);
        Assert.Equal(Start + RecheckSchedule.Delays[0], worker.Rechecks.For(20).NextDueAt);
        Assert.Equal(0, worker.Rechecks.Owner.Count);
        Assert.Same(worker.Rechecks.Owner, worker.Rechecks.For(null));

        _h.AddUserPlay("rk1", UserPlay);
        _time.Advance(RecheckSchedule.Delays[0]);
        await RunsDone(worker, 2);

        Assert.Equal([RunSources.PlexWebhook, RunSources.Recheck], _runSources);
        Assert.Equal([(2, 1, Ts(UserPlay))], _h.Shoko.UserWrites);
        Assert.Equal(0, worker.Rechecks.For(20).Count);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task AnItemAMappedAccountNeverPlaysIsReCheckedAfterEachDelayAndThenGivenUp()
    {
        _h.NewWatch();
        _h.MapUser();
        var worker = await StartedTracking();
        worker.Enqueue(Webhook(20, "rk1"));
        await RunsDone(worker, 1);

        var at = Start;
        for (var i = 0; i < RecheckSchedule.Delays.Count; i++)
        {
            at += RecheckSchedule.Delays[i];
            Assert.Equal(at, worker.Rechecks.For(20).NextDueAt);
            _time.Advance(RecheckSchedule.Delays[i]);
            await RunsDone(worker, i + 2);
            Assert.Equal(at, worker.LastRunAt);
        }

        Assert.Equal(0, worker.Rechecks.For(20).Count);
        var row = Assert.Single(Rows(worker.LastRun!), r => r["reason"] == Reasons.RecheckGaveUp);
        Assert.Equal(("rk1", "partner"), (row["rating_key"], row["user"]));
        Assert.Single(_log.Entries, e => e.Message.Contains("gave up: item rk1 for Plex account 20", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("partner", StringComparison.Ordinal));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(4, _runSources.Count);
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task OneItemCanWaitForTheOwnerAndAMappedAccountAndResolvingOneLeavesTheOther()
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        var worker = Worker();
        await worker.RunOneAsync(Webhook(null, "rk1"), Ct);
        await worker.RunOneAsync(Webhook(20, "rk1"), Ct);
        Assert.Equal((1, 1), (worker.Rechecks.Owner.Count, worker.Rechecks.For(20).Count));

        _h.AddUserPlay("rk1", UserPlay);
        await worker.RunOneAsync(Webhook(20, "rk1"), Ct);
        Assert.Equal((1, 0), (worker.Rechecks.Owner.Count, worker.Rechecks.For(20).Count));

        _h.Plex.AccountHistory.Clear();
        await worker.RunOneAsync(Webhook(20, "rk1"), Ct);
        PlexRecordsThePlay("rk1");
        await worker.RunOneAsync(Webhook(null, "rk1"), Ct);
        Assert.Equal((0, 1), (worker.Rechecks.Owner.Count, worker.Rechecks.For(20).Count));
    }

    [Fact]
    public async Task AnItemDueForTheOwnerAndAMappedAccountAtOnceQueuesARunForEach()
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        var worker = await StartedTracking();
        worker.Enqueue(Webhook(null, "rk1"));
        worker.Enqueue(Webhook(20, "rk1"));
        await RunsDone(worker, 2);
        Assert.Equal((1, 1), (worker.Rechecks.Owner.Count, worker.Rechecks.For(20).Count));

        _time.Advance(RecheckSchedule.Delays[0]);
        await RunsDone(worker, 4);

        Assert.Equal((1, 1), (worker.Rechecks.Owner.Attempt("rk1"), worker.Rechecks.For(20).Attempt("rk1")));
        var next = _time.GetUtcNow() + RecheckSchedule.Delays[1];
        Assert.Equal((next, next), (worker.Rechecks.Owner.NextDueAt, worker.Rechecks.For(20).NextDueAt));
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task TheLoopWaitsForTheEarliestDueTimeOfAllAccounts()
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        _h.MapUser(30, "kid", 3);
        var worker = await StartedTracking();
        worker.Enqueue(Webhook(20, "rk1"));
        await RunsDone(worker, 1);
        _time.Advance(TimeSpan.FromSeconds(30));
        worker.Enqueue(Webhook(30, "rk1"));
        await RunsDone(worker, 2);

        _time.Advance(TimeSpan.FromSeconds(60)); // account 20 is due, account 30 is not
        await RunsDone(worker, 3);
        Assert.Equal((1, 0), (worker.Rechecks.For(20).Attempt("rk1"), worker.Rechecks.For(30).Attempt("rk1")));

        _time.Advance(TimeSpan.FromSeconds(30));
        await RunsDone(worker, 4);
        Assert.Equal((1, 1), (worker.Rechecks.For(20).Attempt("rk1"), worker.Rechecks.For(30).Attempt("rk1")));
        await worker.StopAsync(Ct);
    }

    [Theory]
    [InlineData("left out")]
    [InlineData("run failed")]
    [InlineData("server changed")]
    [InlineData("no snapshot")]
    [InlineData("not configured")]
    public async Task AReCheckThatDidNotSeeTheMappedAccountUsesOneAttempt(string why)
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        var worker = await WithTakenKeyFor(20);
        if (why == "left out")
            _h.Plex.FailForAccount.Add(20);
        else if (why == "run failed")
            _plex.Throw = new PlexException("boom");
        else if (why == "server changed")
            _h.Plex.OnAccountRead = _ => _h.Config.PlexUrl = "http://other-plex:32400";
        else if (why == "no snapshot")
            _h.Shoko.Unavailable = true;
        else
            _h.Config.PlexToken = "";

        await worker.RunOneAsync(RecheckOf(20), Ct);

        if (why is "run failed" or "server changed")
            Assert.Equal("error:PlexException", worker.Status.LastStatus);
        Assert.Equal(1, worker.Rechecks.For(20).Attempt("rk1"));
        Assert.Equal(_time.GetUtcNow() + RecheckSchedule.Delays[1], worker.Rechecks.For(20).NextDueAt);
        Assert.Equal(0, worker.Rechecks.Owner.Count);
    }

    [Fact]
    public async Task ACancelledReCheckLeavesAMappedAccountsKeyTakenLikeTheOwners()
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        var worker = await WithTakenKeyFor(20);
        using var stopped = new CancellationTokenSource();
        _h.Plex.OnAccountRead = _ => stopped.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.RunOneAsync(RecheckOf(20), stopped.Token));

        Assert.Equal(1, worker.Rechecks.For(20).Attempt("rk1"));
        Assert.Null(worker.Rechecks.For(20).NextDueAt);
    }

    [Fact]
    public async Task AFirstTriggerWhoseAccountIsLeftOutStartsNothing()
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        _h.Plex.FailForAccount.Add(20);
        var worker = Worker();

        await worker.RunOneAsync(Webhook(20, "rk1"), Ct);

        Assert.Equal((0, 0), (worker.Rechecks.Owner.Count, worker.Rechecks.For(20).Count));
    }

    [Fact]
    public async Task AFullRunChangesNothingForALeftOutAccountAndResolvesAPlayedKeyOfAnother()
    {
        Unplayed(1, "rk1");
        Unplayed(2, "rk2");
        _h.MapUser();
        _h.MapUser(30, "kid", 3);
        var worker = Worker();
        await worker.RunOneAsync(Webhook(20, "rk1", "rk2"), Ct);
        await worker.RunOneAsync(Webhook(30, "rk1", "rk2"), Ct);
        _h.AddUserPlay("rk1", UserPlay);
        _h.AddUserPlay("rk1", UserPlay, 30);
        _h.Plex.FailForAccount.Add(20);

        await worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);

        Assert.Equal(["rk1", "rk2"], worker.Rechecks.For(20).PendingKeys().Order());
        Assert.Equal(["rk2"], worker.Rechecks.For(30).PendingKeys());
        Assert.Equal(Start + RecheckSchedule.Delays[0], worker.Rechecks.For(20).NextDueAt);

        _h.Plex.FailForAccount.Clear();
        await worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);

        Assert.Equal(["rk2"], worker.Rechecks.For(20).PendingKeys());
        Assert.Contains((2, 1, Ts(UserPlay)), _h.Shoko.UserWrites);
    }

    [Fact]
    public async Task ADueKeyOfAMappedAccountIsNeverProbed()
    {
        Unplayed(1, "100");
        _h.MapUser();
        var worker = ProbingWorker();
        _h.Plex.OnList = () => _runSources.Enqueue(worker.Status.ActiveSource);
        await worker.StartAsync(Ct);
        await Until(worker, s => s.EffectivePollMinutes is not null);
        worker.Enqueue(Webhook(20, "100"));
        await RunsDone(worker, 1);

        _time.Advance(RecheckSchedule.Delays[0]);
        await RunsDone(worker, 2);

        Assert.Empty(_plex.Probes);
        await worker.StopAsync(Ct);
    }

    [Theory]
    [InlineData(RunSources.Recheck)]
    [InlineData(RunSources.Poll)]
    public async Task AWaitingKeyWhosePairWasRemovedIsDroppedAfterItsNextRun(string source)
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        var worker = await WithTakenKeyFor(20);
        _h.Rules.UserMappings.Clear();

        await worker.RunOneAsync(source == RunSources.Recheck ? RecheckOf(20) : new TriggerRequest(null, true, source), Ct);

        Assert.Equal(0, worker.Rechecks.For(20).Count);
        Assert.Null(worker.Rechecks.For(20).NextDueAt);
    }

    [Fact]
    public void AMappedAccountsReCheckCarriesItsOwnAttemptsAndAccount()
    {
        var worker = Worker();
        worker.Rechecks.Owner.Defer("rk1");
        worker.Rechecks.For(20).Defer("rk1");
        _time.Advance(RecheckSchedule.Delays[0]);

        worker.Rechecks.EnqueueRecheck(worker.Rechecks.For(20).TakeDue(), 20);

        var request = Dequeue(worker);
        Assert.Equal((RunSources.Recheck, 20L), (request.Source, request.PlexAccountId));
        var scope = worker.ScopeFor(request);
        Assert.Equal(20L, scope.PlexAccountId);
        Assert.Equal(new Dictionary<string, int> { ["rk1"] = 1 }, scope.RecheckAttempts);
        Assert.Empty(worker.ScopeFor(new TriggerRequest(["rk1"], true, RunSources.Recheck)).RecheckAttempts!);
        Assert.Same(RunScope.Full, worker.ScopeFor(new TriggerRequest(null, true, RunSources.Poll, 20)));
    }

    [Fact]
    public async Task EachAccountHasItsOwnLimitOfWaitingKeysAndItsOwnLogLine()
    {
        Unplayed(1, "rk1");
        _h.MapUser();
        var worker = Worker();
        for (var i = 0; i < RecheckSchedule.MaxPending; i++)
        {
            worker.Rechecks.Owner.Defer($"k{i}");
            worker.Rechecks.For(20).Defer($"k{i}");
        }

        for (var i = 0; i < 2; i++)
        {
            await worker.RunOneAsync(Webhook(null, "rk1"), Ct);
            await worker.RunOneAsync(Webhook(20, "rk1"), Ct);
        }

        var refused = _log.Entries.Where(e => e.Message.Contains("wait for a re-check", StringComparison.Ordinal)).Select(e => e.Message).ToList();
        Assert.Equal(2, refused.Count);
        Assert.Single(refused, m => m.Contains("Plex account 20", StringComparison.Ordinal));
    }

    /// <summary>Record equality compares the key lists by reference; this compares their contents.</summary>
    private sealed class TriggerRequestComparer : IEqualityComparer<TriggerRequest>
    {
        public static readonly TriggerRequestComparer Instance = new();

        public bool Equals(TriggerRequest? x, TriggerRequest? y) =>
            x is not null && y is not null && x.Apply == y.Apply && x.Source == y.Source
            && x.PlexAccountId == y.PlexAccountId
            && (x.RatingKeys ?? []).SequenceEqual(y.RatingKeys ?? []);

        public int GetHashCode(TriggerRequest obj) => HashCode.Combine(obj.Apply, obj.Source, obj.PlexAccountId);
    }
}
