using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Core.Exceptions;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Copies single positions soon after they changed (<c>specs/resume-position.md</c>, T-3 and T-4): takes the requests of
/// <see cref="PositionQueue"/> one at a time and runs each with the worker's run turn, so that none overlaps a run.
/// </summary>
public sealed class PositionLoop(
    PositionQueue queue, ReconcileWorker worker, PositionSync positions, TimeProvider time, ILogger<PositionLoop> logger)
    : BackgroundService
{
    /// <summary>How long after an attempt for a file the next one may begin.</summary>
    internal static readonly TimeSpan BetweenAttempts = TimeSpan.FromMinutes(1);

    /// <summary>When the last attempt for each file began. Those that hold nothing back any more are removed.</summary>
    private readonly ConcurrentDictionary<int, DateTimeOffset> _attempts = new();

    /// <summary>Queues the owner's position in a Shoko file. Safe to call from any thread.</summary>
    public void Enqueue(int fileId)
    {
        var now = time.GetUtcNow();
        queue.Add(new PositionRequest(null, fileId, null, null, now, HeldUntil(fileId, now) ?? now));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
                await RunNextAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // graceful shutdown
        }
        catch (StartupFailedException)
        {
            // The worker has logged it, and nothing can run any more.
        }
    }

    /// <summary>Waits for the next request and runs it (test seam). A failure is logged and the request dropped.</summary>
    internal async Task RunNextAsync(CancellationToken stop)
    {
        var request = await queue.NextAsync(stop).ConfigureAwait(false);
        try
        {
            await worker.RunExclusiveAsync(ct => HandleAsync(request, ct), stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StartupFailedException && !PositionErrors.IsStop(ex, stop))
        {
            var what = request.RatingKey is { } key ? $"Plex item {key}" : $"Shoko file {request.FileId}";
            logger.LogWarning("The resume position of {Item} was not copied ({Error})", what, PositionErrors.TextOf(ex));
        }
    }

    /// <summary>
    /// Runs with the run turn. A newer request for a file can have waited behind the same run as an older one, so when
    /// its time has not come yet it goes back into the queue.
    /// </summary>
    private async Task HandleAsync(PositionRequest request, CancellationToken stop)
    {
        if (request.FileId is { } fileId)
        {
            var now = time.GetUtcNow();
            if (HeldUntil(fileId, now) is { } due)
            {
                queue.Add(request with { DueAt = due });
                return;
            }
            foreach (var (file, _) in _attempts.Where(attempt => attempt.Value + BetweenAttempts <= now))
                _attempts.TryRemove(file, out _);
            _attempts[fileId] = now;
        }
        await positions.SyncOneAsync(request, stop).ConfigureAwait(false);
    }

    /// <summary>When the next attempt for the file may begin; <c>null</c> when it may now.</summary>
    private DateTimeOffset? HeldUntil(int fileId, DateTimeOffset now) =>
        _attempts.TryGetValue(fileId, out var began) && began + BetweenAttempts > now ? began + BetweenAttempts : null;
}
