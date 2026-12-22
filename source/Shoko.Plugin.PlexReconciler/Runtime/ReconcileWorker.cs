using System.Collections.Concurrent;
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

/// <summary>What <see cref="ReconcileWorker.TryEnqueue"/> did with a request.</summary>
public enum EnqueueOutcome
{
    /// <summary>A new queue entry was added.</summary>
    Queued,

    /// <summary>A waiting request already covers this one, or took over its rating keys.</summary>
    Coalesced,

    /// <summary>The queue is full, or the request names too many rating keys. Nothing was queued.</summary>
    Rejected,
}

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

    /// <summary>Held for the whole of <see cref="RunAndRecordAsync"/>, so the active-run fields describe one run.</summary>
    private readonly SemaphoreSlim _runTurn = new(1, 1);

    private WorkerStatus _status = WorkerStatus.Initial;

    /// <summary>Completes when Shoko has finished starting, or faults with <see cref="StartupFailedException"/>. Shared by the loop and scheduled runs.</summary>
    private readonly Lazy<Task> _startup = new(() => shoko is null || shoko.IsStarted ? Task.CompletedTask : shoko.WaitForStartupAsync());

    /// <summary>One consistent snapshot of the health fields; safe to read from any thread.</summary>
    public WorkerStatus Status => Volatile.Read(ref _status);

    /// <summary>Result of the last attempt, for health reporting; <c>null</c> when that attempt produced none.</summary>
    public RunResult? LastRun => Status.LastRun;

    public DateTimeOffset? LastRunAt => Status.LastRunAt;

    /// <summary>Runs in a row that threw, failed a write or found no MyList snapshot.</summary>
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
    /// Keys a webhook or token trigger named that the Plex owner had not played yet, waiting for a re-check. In memory
    /// only: after a restart a later run (the poll, if on) is the safety net. <see cref="RechecksFor"/> has those of a
    /// mapped account.
    /// </summary>
    internal RecheckSchedule Rechecks => _ownerRechecks.Schedule;

    /// <summary>The keys that wait for a play of this Plex account; <c>null</c> is the owner.</summary>
    internal RecheckSchedule RechecksFor(long? account) => StateFor(account).Schedule;

    /// <summary>One account's waiting keys.</summary>
    private sealed class AccountRechecks(long? account, TimeProvider clock)
    {
        /// <summary>1 once a refused key was logged, until a key is added again: a full schedule logs one line, not one per key.</summary>
        public int RefusalLogged;

        /// <summary>The Plex account; <c>null</c> is the owner.</summary>
        public long? Account => account;

        public RecheckSchedule Schedule { get; } = new(clock);

        /// <summary>What a log line adds after the item: nothing for the owner, the id (never the name) for any other account.</summary>
        public string LogSuffix { get; } = account is { } id ? FormattableString.Invariant($" for Plex account {id}") : "";
    }

    private readonly AccountRechecks _ownerRechecks = new(null, clock ?? TimeProvider.System);

    /// <summary>
    /// The mapped accounts' waiting keys, by account id. An account is added when a request first names it and stays:
    /// an empty schedule has no due time, so it never wakes the loop, and removing one could lose a key that a run is
    /// just adding to it.
    /// </summary>
    private readonly ConcurrentDictionary<long, AccountRechecks> _userRechecks = new();

    private AccountRechecks StateFor(long? account) =>
        account is { } id ? _userRechecks.GetOrAdd(id, key => new AccountRechecks(key, _clock)) : _ownerRechecks;

    /// <summary>The earliest time a waiting key of any account is due; <c>null</c> when none waits for the clock.</summary>
    private DateTimeOffset? NextRecheckDueAt() =>
        _userRechecks.Values.Append(_ownerRechecks).Min(state => state.Schedule.NextDueAt);

    /// <summary>Completed (and replaced) whenever a schedule may have an earlier due time.</summary>
    private TaskCompletionSource _recheckWake = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
        var schedule = RechecksFor(request.PlexAccountId);
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (schedule.Attempt(key) is { } attempt and > 0)
                attempts[key] = attempt;
        }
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
            rechecks = RecheckAsync(loopCts.Token);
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

    /// <summary>
    /// Waits until the earliest re-check of any account is due, then queues one apply run per account with the source
    /// <see cref="RunSources.Recheck"/> for every key due by then that <see cref="ProbeDueAsync"/> does not settle. It takes its turn in the normal queue and writes
    /// through the same path as any run. Cancelling <paramref name="ct"/> ends the wait without an exception.
    /// The probe asks for the owner's view count, so a mapped account's keys skip it.
    /// </summary>
    private async Task RecheckAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Read before the schedules: a change after this point completes it, so no wake-up is missed.
                var wake = Volatile.Read(ref _recheckWake).Task;
                // Before the owner's, whose probe can take as long as Plex lets it.
                foreach (var state in _userRechecks.Values)
                {
                    if (state.Schedule.TakeDue() is { Count: > 0 } dueForUser)
                        EnqueueRecheck(dueForUser, state.Account);
                }
                if (Rechecks.TakeDue() is { Count: > 0 } due
                    && await ProbeDueAsync(due, ct).ConfigureAwait(false) is { Count: > 0 } toRun)
                {
                    EnqueueRecheck(toRun);
                }
                if (NextRecheckDueAt() is not { } next)
                {
                    await wake.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }
                var now = _clock.GetUtcNow();
                var wait = next - now;
                if (wait <= TimeSpan.Zero)
                    continue;
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delay = Task.Delay(wait, _clock, delayCts.Token);
                // The delay counts from when it is created, not from `now`. If the clock moved between the two, the
                // delay would end later than the due time, so the loop computes the wait again instead of waiting.
                if (_clock.GetUtcNow() - now < ClockJump)
                    await Task.WhenAny(delay, wake).ConfigureAwait(false);
                await delayCts.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // graceful shutdown
        }
    }

    /// <summary>
    /// Asks Plex for just the owner's due keys before a re-check run, which is a full plan pass. A key Plex still shows with a
    /// view count of 0 counts as a miss here, with no run and no report row. The keys returned get the run: one Plex
    /// has played, one Plex did not return, and every key on its last re-check, which is never probed so that its
    /// <c>recheck_gave_up</c> row is still reported. A probe that fails changes nothing: every due key gets its run.
    /// An item with a history play but a view count of 0 looks unplayed here; the last, full re-check sees it.
    /// </summary>
    internal async Task<IReadOnlyList<string>> ProbeDueAsync(IReadOnlyList<string> due, CancellationToken ct)
    {
        var probed = due.Where(key => Rechecks.Attempt(key) is { } attempt && attempt < RecheckSchedule.Delays.Count).ToList();
        if (probed.Count == 0)
            return due;

        IReadOnlyDictionary<string, int> counts;
        try
        {
            counts = await plex.GetViewCountsAsync(probed, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The type only: the run that follows reports a Plex failure in full, through the usual path.
            logger.LogDebug(
                "the Plex probe for {Count} re-check item(s) failed ({Type}); they get a full re-check run", probed.Count, ex.GetType().Name);
            return due;
        }

        var unplayed = probed.Where(key => counts.TryGetValue(key, out var views) && views == 0).ToHashSet(StringComparer.Ordinal);
        foreach (var key in unplayed)
            Missed(_ownerRechecks, key);
        return unplayed.Count == 0 ? due : [.. due.Where(key => !unplayed.Contains(key))];
    }

    /// <summary>How far the clock may move between reading it and creating the re-check delay before the wait is computed again.</summary>
    private static readonly TimeSpan ClockJump = TimeSpan.FromSeconds(1);

    private void WakeRechecks() =>
        Interlocked.Exchange(ref _recheckWake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>
    /// Queues the due keys' re-check. When the queue has no place for it, the re-check counts as a miss, like one
    /// that saw nothing: each key keeps its later checks, or is given up after its last.
    /// </summary>
    /// <param name="account">The Plex account the keys wait for; <c>null</c> is the owner.</param>
    internal void EnqueueRecheck(IReadOnlyList<string> due, long? account = null)
    {
        if (TryEnqueue(new TriggerRequest(due, true, RunSources.Recheck, account)) != EnqueueOutcome.Rejected)
            return;
        var state = StateFor(account);
        logger.LogWarning("the queue refused the re-check of {Count} item(s){Account}; it counts as a missed check", due.Count, state.LogSuffix);
        foreach (var key in due)
            Missed(state, key);
    }

    /// <summary>
    /// Feeds a finished apply run into the schedules; <paramref name="result"/> is <c>null</c> when the run threw. A
    /// scoped run changes only the schedule of the account it was asked about. A mapped account left out of the run was
    /// not looked at, so for its keys the run saw nothing. One that is no longer paired has nobody to write for, so
    /// its keys no longer wait. A requested key the run found played, or with an action, no longer waits. An unplayed key from a
    /// <c>trigger_token</c> or <c>plex_webhook</c> trigger starts waiting; one from a re-check continues its attempts.
    /// A full run passes the waiting keys of every account and resolves those it found played. A dry run changes nothing: its
    /// re-check would write.
    /// </summary>
    private void TrackRechecks(bool apply, RunScope scope, string? source, RunResult? result)
    {
        if (!apply)
            return;
        var role = RecheckSchedule.RoleOf(apply, scope, source);
        var recheck = role == RecheckRole.Recheck;
        if (result is null || result.Snapshot == SnapshotState.Unavailable || scope.PlexAccountId is { } asked && LeftOut(result, asked))
        {
            // The run saw nothing: a re-check used one of its attempts, a first trigger starts nothing.
            if (recheck && scope.RatingKeys is { } taken)
            {
                var state = StateFor(scope.PlexAccountId);
                foreach (var key in taken)
                    Missed(state, key);
                WakeRechecks();
            }
            return;
        }

        if (scope.RatingKeys is { } requested)
        {
            Track(scope.PlexAccountId, requested);
        }
        else
        {
            if (scope.PendingRechecks is { } pending)
                Track(null, pending);
            foreach (var (account, waiting) in scope.UserPendingRechecks ?? new Dictionary<long, IReadOnlySet<string>>())
            {
                if (!LeftOut(result, account))
                    Track(account, waiting);
            }
        }

        void Track(long? account, IReadOnlySet<string> keys)
        {
            var state = StateFor(account);
            var unplayed = (account is { } id ? result.UserUnplayed.GetValueOrDefault(id, []) : result.UnplayedRequested)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (!unplayed.Contains(key))
                    state.Schedule.Resolve(key);
                else if (recheck)
                    Missed(state, key);
                else if (role == RecheckRole.First)
                    Deferred(state, key);
            }
            WakeRechecks();
        }
    }

    private static bool LeftOut(RunResult result, long account) => result.LeftOutUsers.Any(left => left.User.PlexAccountId == account);

    /// <summary>
    /// A re-check that was skipped before it started (settings missing or unreadable) uses one attempt, like one that
    /// saw nothing. Without this its taken keys would have no due time and wait until a restart. A not-ready Shoko
    /// needs nothing here: the queue retries that same request until it runs.
    /// </summary>
    private void SkippedRecheck(TriggerRequest request)
    {
        if (request.Source != RunSources.Recheck || request.RatingKeys is not { Count: > 0 } keys)
            return;
        var state = StateFor(request.PlexAccountId);
        foreach (var key in keys)
            Missed(state, key);
        WakeRechecks();
    }

    private void Deferred(AccountRechecks state, string key)
    {
        switch (state.Schedule.Defer(key))
        {
            case RecheckOutcome.Pending:
                Interlocked.Exchange(ref state.RefusalLogged, 0);
                logger.LogDebug(
                    "deferred: item {RatingKey}{Account} not played in Plex yet (attempt 1/{Max}); checked again in {Seconds} s",
                    key,
                    state.LogSuffix,
                    RecheckSchedule.Delays.Count,
                    (int)RecheckSchedule.Delays[0].TotalSeconds);
                break;
            case RecheckOutcome.Refused when Interlocked.Exchange(ref state.RefusalLogged, 1) == 0:
                logger.LogWarning(
                    "{Max} items already wait for a re-check{Account}, so rating key {RatingKey} and any further one is left to a later run (the poll, if on) until fewer wait",
                    RecheckSchedule.MaxPending,
                    state.LogSuffix,
                    key);
                break;
        }
    }

    private void Missed(AccountRechecks state, string key)
    {
        var outcome = state.Schedule.Miss(key);
        if (outcome == RecheckOutcome.GaveUp)
        {
            logger.LogInformation(
                "gave up: item {RatingKey}{Account} still not played after {Attempts} checks; a later run (the poll, if on) picks up a later play",
                key,
                state.LogSuffix,
                RecheckSchedule.Delays.Count);
        }
        else if (outcome == RecheckOutcome.Pending && state.Schedule.Attempt(key) is { } done)
        {
            logger.LogDebug(
                "deferred: item {RatingKey}{Account} not played in Plex yet (attempt {Attempt}/{Max})",
                key,
                state.LogSuffix,
                done + 1,
                RecheckSchedule.Delays.Count);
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
            SkippedRecheck(request);
            Finish(null, WorkerStatus.ErrorPrefix + type, SettingsUnreadable(type), failed: true, endsRun: false);
            return true;
        }
        if (missing.Count > 0)
        {
            var what = "Not configured: missing " + string.Join(", ", missing);
            logger.LogInformation("run from {Source} skipped. {Reason}", request.Source, what);
            SkippedRecheck(request);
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

    /// <summary>The scope with every account's waiting keys; unchanged when none wait.</summary>
    private RunScope WithPendingRechecks(RunScope scope)
    {
        if (Rechecks.Count > 0)
            scope = scope with { PendingRechecks = Waiting(Rechecks) };
        var users = _userRechecks.Where(u => u.Value.Schedule.Count > 0).ToDictionary(u => u.Key, u => Waiting(u.Value.Schedule));
        return users.Count > 0 ? scope with { UserPendingRechecks = users } : scope;

        static IReadOnlySet<string> Waiting(RecheckSchedule schedule) => new HashSet<string>(schedule.PendingKeys(), StringComparer.Ordinal);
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
                scope = WithPendingRechecks(scope);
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
                TrackRechecks(apply, scope, source, null);
                Finish(null, WorkerStatus.ErrorPrefix + type, safe ? ex.Message : type, failed: true, (ex as PlexException)?.Kind);
                throw;
            }

            // Before the status is published: whoever sees this run end can rely on its re-checks being recorded.
            TrackRechecks(apply, scope, source, result);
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
        var failedWrites = result.Counts.GetValueOrDefault("failed");
        return failedWrites > 0
            ? (WorkerStatus.Failed, $"{failedWrites} write(s) failed; the run report has the details")
            : (WorkerStatus.Ok, null);
    }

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

/// <summary>Immutable health snapshot of the worker; replaced as a whole so readers never see a torn update.</summary>
/// <param name="LastRun">Result of the last attempt; <c>null</c> when it threw or was skipped as not configured.</param>
/// <param name="LastRunAt">When the last attempt ended, whatever its outcome.</param>
/// <param name="ConsecutiveFailures">Runs in a row that threw, failed a write or found no snapshot.</param>
/// <param name="LastStatus">
/// <c>waiting</c>, <c>ok</c>, <c>failed</c>, <c>snapshot_unavailable</c>, <c>ledger_unreadable</c>, <c>not_configured</c> or <c>error:Type</c>.
/// </param>
/// <param name="Heartbeat">Last time the loop was seen alive (start, idle beat or finished run).</param>
/// <param name="RunStartedAt">Set while a run is active.</param>
/// <param name="NextPollAt">When the poll timer fires next; <c>null</c> while polling is off.</param>
/// <param name="LastError">Why the last attempt did not end <c>ok</c>, safe to show to an admin; <c>null</c> after a clean run.</param>
/// <param name="ActiveApply">While a run is active: true for an apply run, false for a dry run.</param>
/// <param name="ActiveSource">While a run is active: what asked for it (a <see cref="RunSources"/> value).</param>
/// <param name="QueuedRequests">Requests waiting behind the active run.</param>
/// <param name="EffectivePollMinutes">
/// The poll interval the loop started with (0: polling off); <c>null</c> before the loop starts. A later change to
/// <c>PollMinutes</c> only applies after a restart.
/// </param>
/// <param name="LastPlexFailure">The kind of Plex failure that ended the last attempt; <c>null</c> when it ended any other way.</param>
/// <param name="StartupFailed">Shoko reported that its start-up failed: no run can start until Shoko is restarted, and healthz says so.</param>
public sealed record WorkerStatus(
    RunResult? LastRun,
    DateTimeOffset? LastRunAt,
    int ConsecutiveFailures,
    string? LastStatus = null,
    DateTimeOffset? Heartbeat = null,
    DateTimeOffset? RunStartedAt = null,
    bool LoopRunning = false,
    DateTimeOffset? NextPollAt = null,
    string? LastError = null,
    bool? ActiveApply = null,
    string? ActiveSource = null,
    int QueuedRequests = 0,
    int? EffectivePollMinutes = null,
    PlexFailureKind? LastPlexFailure = null,
    bool StartupFailed = false)
{
    /// <summary>The <see cref="LastStatus"/> of an attempt skipped because Plex is not set up yet.</summary>
    public const string NotConfigured = "not_configured";

    /// <summary>The <see cref="LastStatus"/> while the worker waits for Shoko to finish starting.</summary>
    public const string Waiting = "waiting";

    /// <summary>The <see cref="LastStatus"/> of a run that ended without a failed write.</summary>
    public const string Ok = "ok";

    /// <summary>The <see cref="LastStatus"/> of a run in which at least one write failed.</summary>
    public const string Failed = "failed";

    /// <summary>The <see cref="LastStatus"/> of a run that found no MyList snapshot.</summary>
    public const string SnapshotUnavailable = "snapshot_unavailable";

    /// <summary>The <see cref="LastStatus"/> of a run that held back the Plex owner's watch dates because a ledger row cannot be read.</summary>
    public const string LedgerUnreadable = "ledger_unreadable";

    /// <summary>What <see cref="LastStatus"/> starts with after a run that threw; the exception's type name follows.</summary>
    public const string ErrorPrefix = "error:";

    public static readonly WorkerStatus Initial = new(null, null, 0);
}
