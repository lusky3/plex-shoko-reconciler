using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>One position to copy without a run. Exactly one of <paramref name="RatingKey"/> and <paramref name="FileId"/> is set.</summary>
/// <param name="User">The paired user whose position it is, or null for the owner.</param>
/// <param name="PositionMs">The position, for a paired user only: the owner's is read when the request is handled.</param>
/// <param name="Server">
/// For a rating key: the Plex URL of the settings when the request was accepted, because another server uses the same keys
/// for other items.
/// </param>
public sealed record PositionRequest(
    string? RatingKey, int? FileId, SyncUser? User, long? PositionMs, DateTimeOffset ArrivedAt, DateTimeOffset DueAt,
    string? Server = null);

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
    /// Queues a request. It takes the place of a waiting one for the same item or file and account, whatever the times
    /// say, because the clock can be set back. For a file it gets the earlier due time of both, so that a player that saves
    /// every few seconds can't put it off (T-3). For an item its own counts, because Plex needs time after its latest
    /// webhook (T-2). False when <see cref="MaxPending"/> others already wait, or <see cref="MaxPendingItems"/> for a new
    /// item: nothing was queued.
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
                var waiting = _pending[i].DueAt;
                _pending[i] = request.FileId is not null && waiting < request.DueAt ? request with { DueAt = waiting } : request;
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

    /// <summary>Waits until a request is due. It stays in the queue, so that a newer one can still take its place.</summary>
    public async Task WaitAsync(CancellationToken ct)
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
                        return;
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

    /// <summary>
    /// Removes the first request that is due and not held; <c>null</c> when there is none. A held one keeps its place in
    /// the queue and gets a new due time.
    /// </summary>
    /// <param name="heldUntil">Until when a request is held at the given time, which is later than that; <c>null</c> when it is not.</param>
    public PositionRequest? TakeDue(Func<PositionRequest, DateTimeOffset, DateTimeOffset?> heldUntil)
    {
        ArgumentNullException.ThrowIfNull(heldUntil);
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var request in _pending.Where(p => p.DueAt <= now).OrderBy(p => p.DueAt).ToList())
            {
                if (heldUntil(request, now) is not { } until)
                {
                    _pending.Remove(request);
                    return request;
                }
                _pending[_pending.IndexOf(request)] = request with { DueAt = until };
            }
            return null;
        }
    }
}
