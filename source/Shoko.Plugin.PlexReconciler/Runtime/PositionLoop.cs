using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Copies single positions soon after they changed (<c>specs/resume-position.md</c>, T-2 to T-4): takes the requests of
/// <see cref="PositionQueue"/> one at a time and runs each with the worker's run turn, so that none overlaps a run.
/// </summary>
public sealed class PositionLoop(
    PositionQueue queue, ReconcileWorker worker, PositionSync positions, TimeProvider time, ILogger<PositionLoop> logger)
    : BackgroundService
{
    /// <summary>How long after an attempt for a file the next one may begin.</summary>
    internal static readonly TimeSpan BetweenAttempts = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long the owner's request waits after Plex's webhook: Plex can send one before it has saved the position.
    /// </summary>
    internal static readonly TimeSpan AfterWebhook = TimeSpan.FromSeconds(10);

    /// <summary>When the last attempt for each file began. Those that hold nothing back any more are removed.</summary>
    private readonly ConcurrentDictionary<int, DateTimeOffset> _attempts = new();

    /// <summary>Queues the owner's position in a Shoko file. Safe to call from any thread.</summary>
    public void Enqueue(int fileId)
    {
        var now = time.GetUtcNow();
        Add(new PositionRequest(null, fileId, null, null, now, HeldUntil(fileId, now) ?? now));
    }

    /// <summary>
    /// Queues the position of an item that Plex sent a webhook about. False when too many others wait: nothing was
    /// queued. Safe to call from any thread.
    /// </summary>
    /// <param name="user">The paired user who stopped there, or null for the owner.</param>
    /// <param name="positionMs">Where a paired user stopped. The owner's position is read from Plex instead.</param>
    public bool Enqueue(string ratingKey, SyncUser? user, long? positionMs)
    {
        var now = time.GetUtcNow();
        return Add(new PositionRequest(ratingKey, null, user, positionMs, now, user is null ? now + AfterWebhook : now));
    }

    private bool Add(PositionRequest request)
    {
        var queued = queue.Add(request);
        if (!queued)
            logger.LogDebug("The resume position of {Item} was not queued: too many others wait", NameOf(request));
        return queued;
    }

    private static string NameOf(PositionRequest request) =>
        request.RatingKey is { } key ? $"Plex item {key}" : $"Shoko file {request.FileId}";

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
            logger.LogWarning("The resume position of {Item} was not copied ({Error})", NameOf(request), PositionErrors.TextOf(ex));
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
                Add(request with { DueAt = due });
                return;
            }
            foreach (var (file, _) in _attempts.Where(attempt => !Holds(attempt.Value, now)))
                _attempts.TryRemove(file, out _);
            _attempts[fileId] = now;
        }
        if (await positions.SyncOneAsync(request, stop).ConfigureAwait(false) is { } outcome)
            logger.LogDebug("{Item}: {Reason}, {Status} ({Detail})", NameOf(request), outcome.Action.Reason, outcome.Status.Value(), outcome.Detail);
    }

    /// <summary>When the next attempt for the file may begin; <c>null</c> when it may now.</summary>
    private DateTimeOffset? HeldUntil(int fileId, DateTimeOffset now) =>
        _attempts.TryGetValue(fileId, out var began) && Holds(began, now) ? began + BetweenAttempts : null;

    /// <summary>An attempt in the future was made before the clock was set back, and holds nothing back.</summary>
    private static bool Holds(DateTimeOffset began, DateTimeOffset now) => began <= now && now < began + BetweenAttempts;
}
