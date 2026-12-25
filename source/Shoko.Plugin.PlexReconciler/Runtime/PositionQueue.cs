using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>One position to copy without a run. Exactly one of <paramref name="RatingKey"/> and <paramref name="FileId"/> is set.</summary>
/// <param name="User">The paired user whose position it is, or null for the owner.</param>
/// <param name="PositionMs">The position, for a paired user only: the owner's is read when the request is handled.</param>
public sealed record PositionRequest(
    string? RatingKey, int? FileId, SyncUser? User, long? PositionMs, DateTimeOffset ArrivedAt, DateTimeOffset DueAt);

/// <summary>
/// The position requests that wait for their time, for one consumer. A newer request for the same item or file and Plex
/// account takes the place of an older one. Held in memory only: after a restart a full run is the safety net. Safe to
/// use from any thread.
/// </summary>
public sealed class PositionQueue(TimeProvider clock)
{
    /// <summary>Most requests that wait at once. Webhook callers feed the queue, so it must not grow without limit.</summary>
    public const int MaxPending = 200;

    /// <summary>
    /// How many of those may name a rating key. They come from webhooks, which must not shut out what Shoko reports.
    /// </summary>
    public const int MaxPendingItems = 150;

    private readonly Lock _gate = new();
    private readonly List<PositionRequest> _pending = [];

    /// <summary>Completed and replaced by every accepted request, so that a waiting consumer looks again.</summary>
    private TaskCompletionSource _added = NewSignal();

    /// <summary>When the first waiting request is due; <c>null</c> when none waits (test seam).</summary>
    internal DateTimeOffset? NextDueAt
    {
        get
        {
            lock (_gate)
                return _pending.MinBy(p => p.DueAt)?.DueAt;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Queues a request. Of two for the same item or file and account the one that arrived later stays, whichever was added
    /// last: a request that goes back into the queue is older than one that came meanwhile. For a file it gets the earlier
    /// due time of both, so that a player that saves every few seconds can't put it off (T-3). For an item it keeps its
    /// own, because Plex needs that time after its latest webhook (T-2). False when <see cref="MaxPending"/> others already
    /// wait, or <see cref="MaxPendingItems"/> for a new item: nothing was queued.
    /// </summary>
    public bool Add(PositionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            var i = _pending.FindIndex(p => p.RatingKey == request.RatingKey && p.FileId == request.FileId
                && p.User?.PlexAccountId == request.User?.PlexAccountId);
            if (i >= 0)
            {
                var waiting = _pending[i];
                var newer = request.ArrivedAt >= waiting.ArrivedAt ? request : waiting;
                _pending[i] = request.FileId is null
                    ? newer
                    : newer with { DueAt = waiting.DueAt < request.DueAt ? waiting.DueAt : request.DueAt };
            }
            else if (_pending.Count < MaxPending
                && (request.RatingKey is null || _pending.Count(p => p.RatingKey is not null) < MaxPendingItems))
            {
                _pending.Add(request);
            }
            else
            {
                return false;
            }
            _added.SetResult();
            _added = NewSignal();
            return true;
        }
    }

    /// <summary>Waits for the request that is due first, and removes it.</summary>
    public async Task<PositionRequest> NextAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var wait = Timeout.InfiniteTimeSpan;
            Task added;
            lock (_gate)
            {
                if (_pending.MinBy(p => p.DueAt) is { } first)
                {
                    wait = first.DueAt - clock.GetUtcNow();
                    if (wait <= TimeSpan.Zero)
                    {
                        _pending.Remove(first);
                        return first;
                    }
                    // A delay counts whole milliseconds, so what is left below one would be no delay and the loop would spin.
                    wait = TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
                }
                added = _added.Task;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(added, Task.Delay(wait, clock, stop.Token)).ConfigureAwait(false);
            // The delay's timer must not outlive the wait.
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }
}
