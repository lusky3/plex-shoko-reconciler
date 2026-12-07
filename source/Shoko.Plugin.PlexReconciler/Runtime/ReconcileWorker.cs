using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Background loop: a <see cref="PeriodicTimer"/> (<c>PollMinutes</c>, 0 disables it) and event/webhook triggers feed one
/// <see cref="Channel{T}"/> that a single reader drains, so runs never overlap. A shutdown cancels the token the runner
/// treats as its graceful-stop signal.
/// </summary>
public sealed class ReconcileWorker(
    ReconcileRunner runner,
    IReconcileSettings settings,
    ILogger<ReconcileWorker> logger,
    TimeProvider? clock = null) : BackgroundService
{
    /// <summary>How often the idle loop beats, so a live loop always has a recent heartbeat.</summary>
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private readonly Channel<TriggerRequest> _queue = Channel.CreateUnbounded<TriggerRequest>(
        new UnboundedChannelOptions { SingleReader = true });

    private int _fullRunQueued;

    private WorkerStatus _status = WorkerStatus.Initial;

    /// <summary>One consistent snapshot of the health fields; safe to read from any thread.</summary>
    public WorkerStatus Status => Volatile.Read(ref _status);

    /// <summary>The newest finished run, for health reporting.</summary>
    public RunResult? LastRun => Status.LastRun;

    public DateTimeOffset? LastRunAt => Status.LastRunAt;

    /// <summary>Runs that threw since the last one that finished.</summary>
    public int ConsecutiveFailures => Status.ConsecutiveFailures;

    /// <summary>
    /// Queues a run. A full run is dropped while another full run of the same mode is already waiting, so a burst of
    /// Shoko events costs one run. Returns false when the request was coalesced.
    /// </summary>
    public bool Enqueue(TriggerRequest request)
    {
        if (request.RatingKeys is not { Count: > 0 } && request.Apply)
        {
            if (Interlocked.Exchange(ref _fullRunQueued, 1) == 1)
                return false;
        }
        return _queue.Writer.TryWrite(request);
    }

    /// <summary>Ends the consumer loop as if the queue had been closed (test seam).</summary>
    internal void CompleteQueue() => _queue.Writer.Complete();

    /// <summary>Takes the next queued request without running it (test seam for an unstarted worker).</summary>
    internal bool TryDequeue(out TriggerRequest? request) => _queue.Reader.TryRead(out request);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = settings.Current.PollMinutes;
        Update(s => s with { LoopRunning = true, Heartbeat = _clock.GetUtcNow() });
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var beat = BeatAsync(loopCts.Token);
        Task? timer = poll > 0 ? PollAsync(TimeSpan.FromMinutes(poll), loopCts.Token) : null;
        try
        {
            await foreach (var request in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                if (request.RatingKeys is not { Count: > 0 } && request.Apply)
                    Volatile.Write(ref _fullRunQueued, 0);
                await RunOneAsync(request, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // graceful shutdown
        }
        finally
        {
            Update(s => s with { LoopRunning = false });
            await loopCts.CancelAsync().ConfigureAwait(false);
            if (timer is not null)
                await timer.ConfigureAwait(false);
            await beat.ConfigureAwait(false);
            Update(s => s with { LoopRunning = false });
        }
    }

    internal void Update(Func<WorkerStatus, WorkerStatus> change)
    {
        WorkerStatus current, next;
        do
        {
            current = Volatile.Read(ref _status);
            next = change(current);
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _status, next, current), current));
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

    private async Task PollAsync(TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval, _clock);
        try
        {
            Enqueue(new TriggerRequest(null, true, "poll"));
            Update(s => s with { NextPollAt = _clock.GetUtcNow() + interval });
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                Enqueue(new TriggerRequest(null, true, "poll"));
                Update(s => s with { NextPollAt = _clock.GetUtcNow() + interval });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // graceful shutdown
        }
    }

    /// <summary>Runs one request now (also the unit-test seam); failures are logged and counted, never thrown.</summary>
    internal async Task RunOneAsync(TriggerRequest request, CancellationToken ct)
    {
        var scope = request.RatingKeys is { Count: > 0 } keys
            ? new RunScope(RatingKeys: new HashSet<string>(keys, StringComparer.Ordinal))
            : RunScope.Full;
        Update(s => s with { RunStartedAt = _clock.GetUtcNow() });
        try
        {
            var result = await runner.RunAsync(request.Apply, scope: scope, ct: ct).ConfigureAwait(false);
            var failed = result.Snapshot == SnapshotState.Unavailable
                || result.Counts.GetValueOrDefault("failed") > 0;
            var now = _clock.GetUtcNow();
            Update(s => s with
            {
                LastRun = result,
                LastRunAt = now,
                ConsecutiveFailures = failed ? s.ConsecutiveFailures + 1 : 0,
                LastStatus = result.Snapshot == SnapshotState.Unavailable ? "snapshot_unavailable"
                    : failed ? "failed" : "ok",
                Heartbeat = now,
                RunStartedAt = null,
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Update(s => s with { RunStartedAt = null });
            throw;
        }
        catch (Exception ex)
        {
            var now = _clock.GetUtcNow();
            var type = ex.GetType().Name;
            Update(s => s with
            {
                ConsecutiveFailures = s.ConsecutiveFailures + 1,
                LastStatus = "error:" + type,
                LastRunAt = now,
                Heartbeat = now,
                RunStartedAt = null,
            });
            logger.LogError("run from {Source} failed ({Error})", request.Source, ex.GetType().Name);
        }
    }
}

/// <summary>Immutable health snapshot of the worker; replaced as a whole so readers never see a torn update.</summary>
/// <param name="ConsecutiveFailures">Runs in a row that threw, failed a write or found no snapshot.</param>
/// <param name="LastStatus"><c>ok</c>, <c>failed</c>, <c>snapshot_unavailable</c> or <c>error:Type</c>.</param>
/// <param name="Heartbeat">Last time the loop was seen alive (start, idle beat or finished run).</param>
/// <param name="RunStartedAt">Set while a run is active.</param>
/// <param name="NextPollAt">When the poll timer fires next; <c>null</c> while polling is off.</param>
public sealed record WorkerStatus(
    RunResult? LastRun,
    DateTimeOffset? LastRunAt,
    int ConsecutiveFailures,
    string? LastStatus = null,
    DateTimeOffset? Heartbeat = null,
    DateTimeOffset? RunStartedAt = null,
    bool LoopRunning = false,
    DateTimeOffset? NextPollAt = null)
{
    public static readonly WorkerStatus Initial = new(null, null, 0);
}
