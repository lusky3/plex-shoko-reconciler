using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// The re-checks of <see cref="ReconcileWorker"/>: each account's waiting keys, the loop that queues their runs when
/// they are due, and what a finished or skipped run means for them.
/// </summary>
/// <param name="plex">Probed for the owner's due keys before their run.</param>
/// <param name="logger">The worker's logger, so the lines keep its category.</param>
/// <param name="clock">Times the schedules and the wait.</param>
/// <param name="enqueue">Puts a re-check run in the worker's queue.</param>
internal sealed class RecheckCoordinator(
    IPlexClient plex, ILogger logger, TimeProvider clock, Func<TriggerRequest, EnqueueOutcome> enqueue)
{
    private readonly TimeProvider _clock = clock;

    /// <summary>
    /// Keys a webhook or token trigger named that the Plex owner had not played yet, waiting for a re-check. In memory
    /// only: after a restart a later run (the poll, if on) is the safety net. <see cref="For"/> has those of a
    /// mapped account.
    /// </summary>
    internal RecheckSchedule Owner => _ownerRechecks.Schedule;

    /// <summary>The keys that wait for a play of this Plex account; <c>null</c> is the owner.</summary>
    internal RecheckSchedule For(long? account) => StateFor(account).Schedule;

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

    private readonly AccountRechecks _ownerRechecks = new(null, clock);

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

    /// <summary>The attempt number of each of these keys that still waits for this account.</summary>
    internal Dictionary<string, int> Attempts(IReadOnlySet<string> keys, long? account)
    {
        var schedule = For(account);
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (schedule.Attempt(key) is { } attempt and > 0)
                attempts[key] = attempt;
        }
        return attempts;
    }

    /// <summary>
    /// Waits until the earliest re-check of any account is due, then queues one apply run per account with the source
    /// <see cref="RunSources.Recheck"/> for every key due by then that <see cref="ProbeDueAsync"/> does not settle. It takes its turn in the normal queue and writes
    /// through the same path as any run. Cancelling <paramref name="ct"/> ends the wait without an exception.
    /// The probe asks for the owner's view count, so a mapped account's keys skip it.
    /// </summary>
    internal async Task RunAsync(CancellationToken ct)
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
                if (Owner.TakeDue() is { Count: > 0 } due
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
        var probed = due.Where(key => Owner.Attempt(key) is { } attempt && attempt < RecheckSchedule.Delays.Count).ToList();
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
        if (enqueue(new TriggerRequest(due, true, RunSources.Recheck, account)) != EnqueueOutcome.Rejected)
            return;
        var state = StateFor(account);
        logger.LogWarning("the queue refused the re-check of {Count} item(s){Account}; it counts as a missed check", due.Count, state.LogSuffix);
        foreach (var key in due)
            Missed(state, key);
    }

    /// <summary>
    /// Feeds a finished apply run into the schedules; <paramref name="result"/> is <c>null</c> when the run threw. A run
    /// without a snapshot, or that read no library, saw nothing, like one that threw. A
    /// scoped run changes only the schedule of the account it was asked about. A mapped account left out of the run was
    /// not looked at, so for its keys the run saw nothing. One that is no longer paired has nobody to write for, so
    /// its keys no longer wait. A requested key the run found played, or with an action, no longer waits. An unplayed key from a
    /// <c>trigger_token</c> or <c>plex_webhook</c> trigger starts waiting; one from a re-check continues its attempts.
    /// A full run passes the waiting keys of every account and resolves those it found played. A dry run changes nothing: its
    /// re-check would write.
    /// </summary>
    internal void Track(bool apply, RunScope scope, string? source, RunResult? result)
    {
        if (!apply)
            return;
        var role = RecheckSchedule.RoleOf(apply, scope, source);
        var recheck = role == RecheckRole.Recheck;
        if (result is null || result.Snapshot == SnapshotState.Unavailable || result.NoLibraryRead || scope.PlexAccountId is { } asked && LeftOut(result, asked))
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
            TrackAccount(scope.PlexAccountId, requested);
        }
        else
        {
            if (scope.PendingRechecks is { } pending)
                TrackAccount(null, pending);
            foreach (var (account, waiting) in scope.UserPendingRechecks ?? new Dictionary<long, IReadOnlySet<string>>())
            {
                if (!LeftOut(result, account))
                    TrackAccount(account, waiting);
            }
        }

        void TrackAccount(long? account, IReadOnlySet<string> keys)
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
    internal void Skipped(TriggerRequest request)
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

    /// <summary>The scope with every account's waiting keys; unchanged when none wait.</summary>
    internal RunScope WithPending(RunScope scope)
    {
        if (Owner.Count > 0)
            scope = scope with { PendingRechecks = Waiting(Owner) };
        var users = _userRechecks.Where(u => u.Value.Schedule.Count > 0).ToDictionary(u => u.Key, u => Waiting(u.Value.Schedule));
        return users.Count > 0 ? scope with { UserPendingRechecks = users } : scope;

        static IReadOnlySet<string> Waiting(RecheckSchedule schedule) => new HashSet<string>(schedule.PendingKeys(), StringComparer.Ordinal);
    }
}
