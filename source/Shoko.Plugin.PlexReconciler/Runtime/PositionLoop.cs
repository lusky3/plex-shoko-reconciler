using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Copies single positions soon after they changed (<c>specs/resume-position.md</c>, T-2 to T-4): handles the requests
/// of <see cref="PositionQueue"/> with the worker's run turn, so that none overlaps a run.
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
        Add(new PositionRequest(null, fileId, null, null, now, now));
    }

    /// <summary>
    /// Queues the position of an item that Plex sent a webhook about. False when too many others wait: nothing was
    /// queued. Safe to call from any thread.
    /// </summary>
    /// <param name="server">The Plex URL of the settings. The request is dropped when it is another one by its turn.</param>
    /// <param name="user">The paired user who stopped there, or null for the owner.</param>
    /// <param name="positionMs">Where a paired user stopped. The owner's position is read from Plex instead.</param>
    public bool Enqueue(string ratingKey, string? server, SyncUser? user, long? positionMs)
    {
        var now = time.GetUtcNow();
        return Add(new PositionRequest(ratingKey, null, user, positionMs, now, user is null ? now + AfterWebhook : now, server));
    }

    private bool Add(PositionRequest request)
    {
        // Asked here too, so that a player that saves every few seconds does not make the loop take the run turn each time.
        if (HeldUntil(request, request.ArrivedAt) is { } held && held > request.DueAt)
            request = request with { DueAt = held };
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
        catch (Exception ex)
        {
            // Not of a request: Shoko's own wait for its start threw. The host could stop with a loop that faults.
            logger.LogError("Resume positions are no longer copied without a run ({Error})", PositionErrors.TextOf(ex));
        }
    }

    /// <summary>
    /// Waits until a request is due and handles one with the run turn (test seam). It is taken only then: while it waits
    /// for the turn a newer one can replace it, or a write can hold it. One per turn, so that a waiting run gets in between.
    /// </summary>
    internal async Task RunNextAsync(CancellationToken stop)
    {
        await queue.WaitAsync(stop).ConfigureAwait(false);
        await worker.RunExclusiveAsync(
            ct => queue.TakeDue(HeldUntil) is { } request ? HandleAsync(request, ct) : Task.CompletedTask, stop).ConfigureAwait(false);
    }

    /// <summary>A failure is logged and the request dropped.</summary>
    private async Task HandleAsync(PositionRequest request, CancellationToken stop)
    {
        var now = time.GetUtcNow();
        RemoveExpired(_attempts, now);
        RemoveExpired(_plexWrites, now);
        if (request.FileId is { } fileId)
            _attempts[fileId] = now;
        try
        {
            if (await positions.SyncOneAsync(request, stop, WritingToPlex).ConfigureAwait(false) is { } outcome)
                logger.LogDebug("{Item}: {Reason}, {Status} ({Detail})", NameOf(request), outcome.Action.Reason, outcome.Status.Value(), outcome.Detail);
        }
        catch (Exception ex) when (!PositionErrors.IsStop(ex, stop))
        {
            logger.LogWarning("The resume position of {Item} was not copied ({Error})", NameOf(request), PositionErrors.TextOf(ex));
        }
    }

    /// <summary>The write counts for the file too, so that a save in Shoko does not make the next one come sooner.</summary>
    private void WritingToPlex(string ratingKey, int fileId) => _plexWrites[ratingKey] = _attempts[fileId] = time.GetUtcNow();

    private static void RemoveExpired<TKey>(ConcurrentDictionary<TKey, DateTimeOffset> times, DateTimeOffset now)
        where TKey : notnull
    {
        foreach (var (key, _) in times.Where(entry => !Holds(entry.Value, now)))
            times.TryRemove(key, out _);
    }

    /// <summary>
    /// Until when the request is held; <c>null</c> when it is not. A paired user's never is: it writes to Shoko only.
    /// </summary>
    private DateTimeOffset? HeldUntil(PositionRequest request, DateTimeOffset now) => request switch
    {
        { FileId: { } file } => HeldUntil(_attempts, file, now),
        { User: null, RatingKey: { } key } => HeldUntil(_plexWrites, key, now),
        _ => null,
    };

    /// <summary>Until when what began last for the key holds the next request back; <c>null</c> when it does not.</summary>
    private static DateTimeOffset? HeldUntil<TKey>(ConcurrentDictionary<TKey, DateTimeOffset> times, TKey key, DateTimeOffset now)
        where TKey : notnull =>
        times.TryGetValue(key, out var began) && Holds(began, now) ? began + BetweenAttempts : null;

    /// <summary>What began in the future did so before the clock was set back, and holds nothing back.</summary>
    private static bool Holds(DateTimeOffset began, DateTimeOffset now) => began <= now && now < began + BetweenAttempts;
}
