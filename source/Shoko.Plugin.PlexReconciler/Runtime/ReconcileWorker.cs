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
    ILogger<ReconcileWorker> logger) : BackgroundService
{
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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = settings.Current.PollMinutes;
        Task? timer = poll > 0 ? PollAsync(TimeSpan.FromMinutes(poll), stoppingToken) : null;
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
        if (timer is not null)
            await timer.ConfigureAwait(false);
    }

    private async Task PollAsync(TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            Enqueue(new TriggerRequest(null, true, "poll"));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                Enqueue(new TriggerRequest(null, true, "poll"));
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
        try
        {
            var result = await runner.RunAsync(request.Apply, scope: scope, ct: ct).ConfigureAwait(false);
            Volatile.Write(ref _status, new WorkerStatus(result, DateTimeOffset.UtcNow, 0));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var current = Status;
            Volatile.Write(ref _status, current with { ConsecutiveFailures = current.ConsecutiveFailures + 1 });
            logger.LogError("run from {Source} failed ({Error})", request.Source, ex.GetType().Name);
        }
    }
}

/// <summary>Immutable health snapshot of the worker; replaced as a whole so readers never see a torn update.</summary>
public sealed record WorkerStatus(RunResult? LastRun, DateTimeOffset? LastRunAt, int ConsecutiveFailures)
{
    public static readonly WorkerStatus Initial = new(null, null, 0);
}
