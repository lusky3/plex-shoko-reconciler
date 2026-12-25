using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Abstractions.Core.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Background loop: a <see cref="PeriodicTimer"/> (<c>PollMinutes</c>, 0 disables it) and event/webhook triggers feed one
/// bounded queue that a single reader drains, so runs never overlap. A shutdown cancels the token the runner treats as
/// its graceful-stop signal.
/// </summary>
public sealed class ReconcileWorker(
    ReconcileRunner runner,
    IReconcileSettings settings,
    ILogger<ReconcileWorker> logger,
    IPlexClient plex,
    TimeProvider? clock = null,
    ISystemService? shoko = null) : BackgroundService
{
    /// <summary>Most scoped requests that wait at once. Webhook callers feed the queue, so it must not grow without limit.</summary>
    public const int MaxQueuedScopedRequests = TriggerQueue.MaxScopedRequests;

    /// <summary>Most rating keys one request, or one merged waiting request, may name.</summary>
    public const int MaxRatingKeysPerRequest = TriggerQueue.MaxRatingKeysPerRequest;

    /// <summary>How often the idle loop beats, so a live loop always has a recent heartbeat.</summary>
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The waiting requests. Every change of its length reaches the status through <see cref="PublishQueueLength"/>.</summary>
    private readonly TriggerQueue _queue = new();

    /// <summary>How many runs have found Shoko's database not ready; the start-up wait reads it to keep their status.</summary>
    private int _runWaits;

    /// <summary>
    /// Held for the whole of <see cref="RunAndRecordAsync"/>, so the active-run fields describe one run, and by
    /// <see cref="RunExclusiveAsync"/>.
    /// </summary>
    private readonly SemaphoreSlim _runTurn = new(1, 1);

    private WorkerStatus _status = WorkerStatus.Initial;

    /// <summary>Completes when Shoko has finished starting, or faults with <see cref="StartupFailedException"/>. Shared by the loop and scheduled runs.</summary>
    private readonly Lazy<Task> _startup = new(() => shoko is null || shoko.IsStarted ? Task.CompletedTask : shoko.WaitForStartupAsync());

    /// <summary>One consistent snapshot of the health fields; safe to read from any thread.</summary>
    public WorkerStatus Status => Volatile.Read(ref _status);

    /// <summary>Result of the last attempt, for health reporting; <c>null</c> when that attempt produced none.</summary>
    public RunResult? LastRun => Status.LastRun;

    public DateTimeOffset? LastRunAt => Status.LastRunAt;

    /// <summary>Runs in a row that threw or that <see cref="Classify"/> gave a status other than <see cref="WorkerStatus.Ok"/>.</summary>
    public int ConsecutiveFailures => Status.ConsecutiveFailures;

    /// <summary>Raised after every status change with the new status (test seam: lets tests wait without sleeping).</summary>
    internal event Action<WorkerStatus>? StatusChanged;

    /// <summary>Queues a run; true only when a new queue entry was added. <see cref="TryEnqueue"/> tells the cases apart.</summary>
    public bool Enqueue(TriggerRequest request) => TryEnqueue(request) == EnqueueOutcome.Queued;

    /// <summary>
    /// Queues a run. A full run is coalesced into a waiting full run of the same mode (apply or dry run), so a burst of
    /// Shoko events costs one run and a full run always fits. A scoped request is merged into a waiting scoped request
    /// of the same mode and Plex account while that stays within <see cref="MaxRatingKeysPerRequest"/>; otherwise it takes one of
    /// <see cref="MaxQueuedScopedRequests"/> places or is rejected.
    /// </summary>
    public EnqueueOutcome TryEnqueue(TriggerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _queue.TryEnqueue(request, PublishQueueLength);
    }

    /// <summary>The queue calls this with its lock held, so the published lengths keep the order of the changes.</summary>
    private void PublishQueueLength(int count) => Update(s => s with { QueuedRequests = count });

    /// <summary>Ends the consumer loop once the waiting requests have run, and refuses new ones (test seam).</summary>
    internal void CompleteQueue() => _queue.Close(discardWaiting: false, PublishQueueLength);

    /// <summary>
    /// The keys waiting for a re-check, and the loop that runs them. Created on first use, because a field initializer
    /// cannot pass <see cref="TryEnqueue"/>; every caller gets the same instance.
    /// </summary>
    internal RecheckCoordinator Rechecks =>
        LazyInitializer.EnsureInitialized(ref field, () => new RecheckCoordinator(plex, logger, _clock, TryEnqueue));

    /// <summary>
    /// The scope a queued request runs with. A re-check carries the attempt number of each of its keys that still
    /// waits; every other request carries none. A full run is about no account in particular.
    /// </summary>
    internal RunScope ScopeFor(TriggerRequest request)
    {
        if (TriggerQueue.IsFullRun(request))
            return RunScope.Full;
        var keys = new HashSet<string>(request.RatingKeys!, StringComparer.Ordinal);
        if (request.Source != RunSources.Recheck)
            return new RunScope(RatingKeys: keys, PlexAccountId: request.PlexAccountId);
        var attempts = Rechecks.Attempts(keys, request.PlexAccountId);
        return new RunScope(RatingKeys: keys, RecheckAttempts: attempts, PlexAccountId: request.PlexAccountId);
    }

    /// <summary>Takes the next queued request without running it (test seam for an unstarted worker).</summary>
    internal bool TryDequeue(out TriggerRequest? request) => _queue.TryDequeue(out request, PublishQueueLength);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var beat = BeatAsync(loopCts.Token);
        var timer = Task.CompletedTask;
        var rechecks = Task.CompletedTask;
        Update(s => s with { LoopRunning = true, Heartbeat = _clock.GetUtcNow() });
        try
        {
            if (!await WaitForShokoAsync(stoppingToken).ConfigureAwait(false))
            {
                // Shoko failed to start: nothing may run, so idle until shutdown.
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
                return;
            }

            var poll = StartupPollMinutes();
            timer = poll > 0 ? PollAsync(TimeSpan.FromMinutes(poll), loopCts.Token) : Task.CompletedTask;
            rechecks = Rechecks.RunAsync(loopCts.Token);
            Update(s => s with { EffectivePollMinutes = poll });
            while (await _queue.NextAsync(PublishQueueLength, stoppingToken).ConfigureAwait(false) is { } request)
                await RunOneAsync(request, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // graceful shutdown
        }
        finally
        {
            Update(s => s with { LoopRunning = false });
            await loopCts.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(timer, beat, rechecks).ConfigureAwait(false);
        }
    }

    /// <summary>Records that the worker is waiting for Shoko; the last error is cleared, a failure streak and the last run are kept.</summary>
    internal void MarkWaiting() => Update(s => s with { LastStatus = WorkerStatus.Waiting, LastError = null });

    /// <summary>
    /// Waits until Shoko has started. False when Shoko failed to start or its wait failed in any other way (recorded
    /// as one failed attempt, and the queue stops taking requests); a shutdown during the wait throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task<bool> WaitForShokoAsync(CancellationToken ct)
    {
        var runWaitsBefore = Volatile.Read(ref _runWaits);
        try
        {
            var startup = _startup.Value;
            if (!startup.IsCompletedSuccessfully)
                MarkWaiting();
            await startup.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (StartupFailedException ex)
        {
            logger.LogError(ex, "Shoko failed to start; the reconcile worker will not run");
            StopAfterStartupFailure(nameof(StartupFailedException), StartupFailed);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Not a shutdown: Shoko's own wait threw. The loop must not fault, or the host could stop with it.
            logger.LogError(ex, "waiting for Shoko to start failed; the reconcile worker will not run");
            var type = ex.GetType().Name;
            StopAfterStartupFailure(type, $"Waiting for Shoko to start failed ({type}), so the plugin does not run. Shoko's log has the details.");
            return false;
        }
        // Clear only this wait's own status: a run that found Shoko not ready meanwhile keeps its "waiting".
        Update(s => s.LastStatus == WorkerStatus.Waiting && Volatile.Read(ref _runWaits) == runWaitsBefore ? s with { LastStatus = null } : s);
        return true;
    }

    /// <summary>Records the failed start-up as one failed attempt and refuses further requests, which could never run.</summary>
    private void StopAfterStartupFailure(string exceptionType, string error)
    {
        // Close first: whoever sees the error status can then rely on the queue already refusing requests.
        _queue.Close(discardWaiting: true, PublishQueueLength);
        Finish(null, WorkerStatus.ErrorPrefix + exceptionType, error, failed: true, endsRun: false);
        Update(s => s with { StartupFailed = true });
    }

    /// <summary>How <see cref="WorkerStatus.LastError"/> reads when Shoko failed to start.</summary>
    public const string StartupFailed = "Shoko failed to start, so the plugin does not run. Shoko's log has the details.";

    /// <summary>
    /// The poll interval the loop runs with. Unloadable settings must not end the loop (the host could stop with
    /// it): polling stays off and the status says why.
    /// </summary>
    private int StartupPollMinutes()
    {
        try
        {
            // A stored interval above the ceiling would make PeriodicTimer throw.
            return Math.Clamp(settings.Current.PollMinutes, 0, PlexReconcilerConfig.MaxPollMinutes);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "the plugin settings could not be loaded at start; polling is off until Shoko restarts");
            var type = ex.GetType().Name;
            Update(s => s with
            {
                LastStatus = WorkerStatus.ErrorPrefix + type,
                LastError = SettingsUnreadable(type) + " Polling is off until Shoko restarts.",
                ConsecutiveFailures = s.ConsecutiveFailures + 1,
            });
            return 0;
        }
    }

    /// <summary>The message never quotes the exception: a validation error may repeat stored values.</summary>
    internal static string SettingsUnreadable(string exceptionType) =>
        $"{SettingsNotLoaded} ({exceptionType}). Open the plugin settings in Shoko, or check the plugin's reconcile rules file (libraries, path map and re-watch rule), correct them and save.";

    /// <summary>How <see cref="WorkerStatus.LastError"/> starts when the settings provider threw.</summary>
    public const string SettingsNotLoaded = "The plugin settings could not be loaded";

    internal void Update(Func<WorkerStatus, WorkerStatus> change)
    {
        WorkerStatus current, next;
        do
        {
            current = Volatile.Read(ref _status);
            next = change(current);
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _status, next, current), current));
        StatusChanged?.Invoke(next);
    }

    private async Task BeatAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                Update(s => s with { Heartbeat = _clock.GetUtcNow() });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // graceful shutdown
        }
    }

    /// <summary>Queues a full apply run now and then once per <paramref name="interval"/>.</summary>
    private async Task PollAsync(TimeSpan interval, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(interval, _clock);
            do
            {
                TryEnqueue(new TriggerRequest(null, true, RunSources.Poll));
                Update(s => s with { NextPollAt = _clock.GetUtcNow() + interval });
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // graceful shutdown
        }
    }

    /// <summary>The entries of <see cref="MissingSettings"/>: each is the name the settings page uses.</summary>
    public const string MissingPlexToken = "Plex token";
    public const string MissingPlexUrl = "Plex URL";
    public const string MissingPlexLibraries = "Plex libraries";

    /// <summary>What a run cannot do without, by the name the settings page uses; empty when a run can start.</summary>
    internal static IReadOnlyList<string> MissingSettings(PlexReconcilerConfig config, ReconcileRules rules)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(config.PlexToken))
            missing.Add(MissingPlexToken);
        if (string.IsNullOrWhiteSpace(config.PlexUrl))
            missing.Add(MissingPlexUrl);
        if (rules.PlexSections is not { Count: > 0 })
            missing.Add(MissingPlexLibraries);
        return missing;
    }

    /// <summary>
    /// Runs one request now (also the unit-test seam); failures are logged and counted, never thrown. Without a Plex
    /// token, URL and at least one library a run would scan nothing and report success, so it is skipped and the
    /// status says what is missing.
    /// </summary>
    internal async Task RunOneAsync(TriggerRequest request, CancellationToken ct)
    {
        for (var attempt = 0; !await TryRunOnceAsync(request, ct).ConfigureAwait(false); attempt++)
        {
            var delay = NotReadyBackOff(attempt);
            logger.LogInformation(
                "Shoko is still starting; the run from {Source} will be tried again in {Seconds} s", request.Source, (int)delay.TotalSeconds);
            await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
        }
    }

    /// <summary>How long to wait before retrying a run that found Shoko's database not ready: 15 s, 30 s, then 60 s.</summary>
    internal static TimeSpan NotReadyBackOff(int attempt) =>
        attempt switch { 0 => TimeSpan.FromSeconds(15), 1 => TimeSpan.FromSeconds(30), _ => TimeSpan.FromSeconds(60) };

    /// <summary>One attempt at <see cref="RunOneAsync"/>'s request. False when Shoko's database was not ready, so it should be retried.</summary>
    private async Task<bool> TryRunOnceAsync(TriggerRequest request, CancellationToken ct)
    {
        IReadOnlyList<string> missing;
        try
        {
            missing = MissingSettings(settings.Current, settings.Rules);
        }
        catch (Exception ex) when (ShokoReadiness.IsNotReady(ex))
        {
            MarkWaiting();
            return false;
        }
        catch (Exception ex)
        {
            var type = ex.GetType().Name;
            // Log before the status is published: whoever sees the new status can then already find its log line.
            logger.LogError(ex, "run from {Source} not started: the plugin settings could not be loaded", request.Source);
            Rechecks.Skipped(request);
            Finish(null, WorkerStatus.ErrorPrefix + type, SettingsUnreadable(type), failed: true, endsRun: false);
            return true;
        }
        if (missing.Count > 0)
        {
            var what = "Not configured: missing " + string.Join(", ", missing);
            logger.LogInformation("run from {Source} skipped. {Reason}", request.Source, what);
            Rechecks.Skipped(request);
            Finish(null, WorkerStatus.NotConfigured, what, failed: false, endsRun: false);
            return true;
        }

        var scope = ScopeFor(request);
        try
        {
            await RunAndRecordCoreAsync(request.Apply, scope, request.Source, logNotReady: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ShokoReadiness.IsNotReady(ex))
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "run from {Source} failed", request.Source);
        }
        return true;
    }

    /// <summary>
    /// Runs the runner once and records it in <see cref="Status"/>: active while it runs, then its result, status and
    /// failure count. The queue's runs and Shoko's scheduled actions both come here, so the Status page, its refresh
    /// and healthz see every run. Runs take turns, so one run's end never clears another's active state. A thrown
    /// exception is recorded and then rethrown.
    /// </summary>
    public Task<RunResult> RunAndRecordAsync(bool apply, RunScope scope, string? source, CancellationToken ct) =>
        RunAndRecordCoreAsync(apply, scope, source, logNotReady: true, ct);

    /// <summary>
    /// An apply run limited to the actions that touch these AniDB episodes (a quick action in Shoko). It is the same
    /// run as any other, so it waits for its turn and is recorded and reported the same way.
    /// </summary>
    public Task<RunResult> RunScopedAsync(IReadOnlySet<int> eids, string source, CancellationToken ct) =>
        RunAndRecordAsync(apply: true, new RunScope(Eids: eids), source, ct);

    /// <summary>
    /// Runs work that must not overlap a run: it waits for Shoko's start and the run turn as a run does, and holds the
    /// turn until the work ends. It is not a run, so <see cref="Status"/> does not change, and the caller gets the
    /// exceptions.
    /// </summary>
    public async Task RunExclusiveAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        await _startup.Value.WaitAsync(ct).ConfigureAwait(false);
        await _runTurn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await work(ct).ConfigureAwait(false);
        }
        finally
        {
            _runTurn.Release();
        }
    }

    /// <param name="logNotReady">Whether a not-ready run logs here; the queue's retry loop logs its own line instead.</param>
    private async Task<RunResult> RunAndRecordCoreAsync(bool apply, RunScope scope, string? source, bool logNotReady, CancellationToken ct)
    {
        await _startup.Value.WaitAsync(ct).ConfigureAwait(false);
        await _runTurn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // An unfiltered full apply run also tells which waiting keys Plex has played meanwhile.
            if (apply && scope is { RatingKeys: null, Rules: null, FileId: null, Eids: null })
                scope = Rechecks.WithPending(scope);
            Update(s => s with { RunStartedAt = _clock.GetUtcNow(), ActiveApply = apply, ActiveSource = source });
            RunResult result;
            try
            {
                result = await runner.RunAsync(apply, scope: scope, ct: ct, source: source).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Update(s => s with { RunStartedAt = null, ActiveApply = null, ActiveSource = null });
                throw;
            }
            catch (Exception ex) when (ShokoReadiness.IsNotReady(ex))
            {
                // Not a failure: Shoko is still starting. The caller decides whether to retry.
                Interlocked.Increment(ref _runWaits);
                Update(s => s with
                {
                    LastStatus = WorkerStatus.Waiting, LastError = null, RunStartedAt = null, ActiveApply = null, ActiveSource = null,
                });
                if (logNotReady)
                    logger.LogInformation("Shoko is still starting; the run from {Source} could not read its data yet", source);
                throw;
            }
            catch (Exception ex)
            {
                var type = ex.GetType().Name;
                // Only these exception types promise a message without secrets or paths.
                var safe = ex is PlexException or ShokoException or LedgerUnavailableException;
                Rechecks.Track(apply, scope, source, null);
                Finish(null, WorkerStatus.ErrorPrefix + type, safe ? ex.Message : type, failed: true, (ex as PlexException)?.Kind);
                throw;
            }

            // Before the status is published: whoever sees this run end can rely on its re-checks being recorded.
            Rechecks.Track(apply, scope, source, result);
            var (status, error) = Classify(result);
            Finish(result, status, error, failed: status != WorkerStatus.Ok);
            return result;
        }
        finally
        {
            _runTurn.Release();
        }
    }

    /// <summary>
    /// How a run that returned is recorded: its <see cref="WorkerStatus.LastStatus"/> and, unless that is
    /// <see cref="WorkerStatus.Ok"/>, why. A scheduled action reads the same answer, so Shoko's queue and the Status
    /// page never disagree about a run.
    /// </summary>
    internal static (string Status, string? Error) Classify(RunResult result)
    {
        if (result.Snapshot == SnapshotState.Unavailable)
            return (WorkerStatus.SnapshotUnavailable, result.Detail.Length > 0 ? result.Detail : "The MyList snapshot is unavailable");
        if (result.UnreadableLedgerRows.Count > 0)
            return (WorkerStatus.LedgerUnreadable, LedgerUnreadable(result.UnreadableLedgerRows));
        if (result.NoLibraryRead)
            return (WorkerStatus.NoLibraryRead, NoLibraryRead);
        var failedWrites = result.Counts.GetValueOrDefault("failed");
        return failedWrites > 0
            ? (WorkerStatus.Failed, $"{failedWrites} write(s) failed; the run report has the details")
            : (WorkerStatus.Ok, null);
    }

    private const string NoLibraryRead =
        "None of the selected Plex libraries could be read, so the run compared nothing. "
        + "Open \"Choose libraries\" on the plugin's Status page, select the libraries to sync and save.";

    private static string LedgerUnreadable(IReadOnlyList<long> rowIds)
    {
        var others = rowIds.Count > 1 ? $" (and {rowIds.Count - 1} more)" : "";
        return $"Ledger row {rowIds[0]}{others} cannot be read, so this run wrote no watch date of the Plex owner to Shoko or AniDB. "
            + "Repair or delete the row in the ledger database, then run again.";
    }

    /// <summary>
    /// Records the end of one attempt as a whole, so the time, result and status always describe the same run. An
    /// attempt that never started a run (<paramref name="endsRun"/> false) leaves the active-run fields alone: a
    /// scheduled action's run may be in progress.
    /// </summary>
    private void Finish(
        RunResult? result, string status, string? error, bool failed, PlexFailureKind? plexFailure = null, bool endsRun = true)
    {
        var now = _clock.GetUtcNow();
        Update(s => s with
        {
            LastRun = result,
            LastRunAt = now,
            ConsecutiveFailures = failed ? s.ConsecutiveFailures + 1 : 0,
            LastStatus = status,
            LastError = error,
            LastPlexFailure = plexFailure,
            Heartbeat = now,
            RunStartedAt = endsRun ? null : s.RunStartedAt,
            ActiveApply = endsRun ? null : s.ActiveApply,
            ActiveSource = endsRun ? null : s.ActiveSource,
        });
    }
}
