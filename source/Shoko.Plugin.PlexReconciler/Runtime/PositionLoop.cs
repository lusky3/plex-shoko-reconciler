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
    /// <summary>
    /// How long after an attempt for a file the next one may begin, and after a write to Plex the owner's next request for
    /// that item: Plex may answer the write with a stop, and each copy would then cause the next one while someone plays
    /// in Shoko.
    /// </summary>
    internal static readonly TimeSpan BetweenAttempts = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long the owner's request waits after Plex's webhook: Plex can send one before it has saved the position.
    /// </summary>
    internal static readonly TimeSpan AfterWebhook = TimeSpan.FromSeconds(10);

    /// <summary>When the last attempt for each file began. Those that hold nothing back any more are removed.</summary>
    private readonly ConcurrentDictionary<int, DateTimeOffset> _attempts = new();

    /// <summary>
    /// When the last write to each Plex item began, by rating key. Those that hold nothing back any more are removed.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _plexWrites = new(StringComparer.Ordinal);

    /// <summary>Queues the owner's position in a Shoko file. Safe to call from any thread.</summary>
    public void Enqueue(int fileId)
    {
        var now = time.GetUtcNow();
        Add(new PositionRequest(null, fileId, null, null, now, HeldUntil(_attempts, fileId, now) ?? now));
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
        if (user is not null)
            return Add(new PositionRequest(ratingKey, null, user, positionMs, now, now));
        var due = now + AfterWebhook;
        return Add(new PositionRequest(
            ratingKey, null, null, positionMs, now, HeldUntil(_plexWrites, ratingKey, now) is { } held && held > due ? held : due));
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
    /// Runs with the run turn. What the request has to wait for can have happened while it waited itself, so when its time
    /// has not come yet it goes back into the queue. A paired user's request waits for nothing: it writes to Shoko only.
    /// </summary>
    private async Task HandleAsync(PositionRequest request, CancellationToken stop)
    {
        var now = time.GetUtcNow();
        var held = request.FileId is { } file ? HeldUntil(_attempts, file, now)
            : request is { User: null, RatingKey: { } key } ? HeldUntil(_plexWrites, key, now)
            : null;
        if (held is { } due)
        {
            Add(request with { DueAt = due });
            return;
        }
        RemoveExpired(_attempts, now);
        RemoveExpired(_plexWrites, now);
        if (request.FileId is { } fileId)
            _attempts[fileId] = now;
        if (await positions.SyncOneAsync(request, stop, WritingToPlex).ConfigureAwait(false) is { } outcome)
            logger.LogDebug("{Item}: {Reason}, {Status} ({Detail})", NameOf(request), outcome.Action.Reason, outcome.Status.Value(), outcome.Detail);
    }

    /// <summary>The write counts for the file too, so that a save in Shoko does not make the next one come sooner.</summary>
    private void WritingToPlex(string ratingKey, int fileId) => _plexWrites[ratingKey] = _attempts[fileId] = time.GetUtcNow();

    private static void RemoveExpired<TKey>(ConcurrentDictionary<TKey, DateTimeOffset> times, DateTimeOffset now)
        where TKey : notnull
    {
        foreach (var (key, _) in times.Where(entry => !Holds(entry.Value, now)))
            times.TryRemove(key, out _);
    }

    /// <summary>Until when what began last for the key holds the next request back; <c>null</c> when it does not.</summary>
    private static DateTimeOffset? HeldUntil<TKey>(ConcurrentDictionary<TKey, DateTimeOffset> times, TKey key, DateTimeOffset now)
        where TKey : notnull =>
        times.TryGetValue(key, out var began) && Holds(began, now) ? began + BetweenAttempts : null;

    /// <summary>What began in the future did so before the clock was set back, and holds nothing back.</summary>
    private static bool Holds(DateTimeOffset began, DateTimeOffset now) => began <= now && now < began + BetweenAttempts;
}
