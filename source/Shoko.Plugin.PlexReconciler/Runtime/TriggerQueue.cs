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
/// The bounded queue of trigger requests that <see cref="ReconcileWorker"/>'s single reader drains. It owns the
/// waiting requests, their coalescing and limits, and closing; it knows nothing about runs or the worker's status.
/// Every change of the queue's length is reported through the caller's <c>lengthChanged</c> callback while the
/// queue's lock is held, so the reported lengths keep the order of the changes. The callback must not block or
/// call back into the queue.
/// </summary>
internal sealed class TriggerQueue
{
    /// <summary>Most scoped requests that wait at once. Webhook callers feed the queue, so it must not grow without limit.</summary>
    internal const int MaxScopedRequests = 32;

    /// <summary>Most rating keys one request, or one merged waiting request, may name.</summary>
    internal const int MaxRatingKeysPerRequest = 200;

    private readonly Lock _gate = new();
    private readonly List<TriggerRequest> _pending = [];
    private readonly SemaphoreSlim _signal = new(0);
    private bool _completed;

    /// <summary>True for a request that names no rating keys, so it asks for a run over everything.</summary>
    internal static bool IsFullRun(TriggerRequest request) => request.RatingKeys is not { Count: > 0 };

    /// <summary>
    /// What a request's source means for re-checks: 2 for a re-check, 1 for a source whose unplayed items start one
    /// (<c>trigger_token</c>, <c>plex_webhook</c>), 0 for every other. Requests merge only within one of these, because
    /// a merged request runs under the waiting one's source and <see cref="RecheckSchedule.RoleOf"/> decides by it.
    /// </summary>
    private static int RecheckGroup(TriggerRequest request) => request.Source switch
    {
        Domain.RunSources.Recheck => 2,
        Domain.RunSources.TriggerToken or Domain.RunSources.PlexWebhook => 1,
        _ => 0,
    };

    /// <summary>
    /// Queues a request. A full run is coalesced into a waiting full run of the same mode (apply or dry run), so a
    /// burst of Shoko events costs one run and a full run always fits. A scoped request is merged into a waiting
    /// scoped request of the same mode while that stays within <see cref="MaxRatingKeysPerRequest"/>; otherwise it
    /// takes one of <see cref="MaxScopedRequests"/> places or is rejected. Requests are merged only when
    /// their sources mean the same for re-checks (<see cref="RecheckGroup"/>): a merged request runs under the waiting
    /// one's source, and the worker decides by it whether an unplayed item starts or continues a re-check. For the same
    /// reason both must name the same Plex account: a run looks for the missing plays of one account only. A closed
    /// queue rejects everything.
    /// </summary>
    internal EnqueueOutcome TryEnqueue(TriggerRequest request, Action<int> lengthChanged)
    {
        lock (_gate)
        {
            if (_completed)
                return EnqueueOutcome.Rejected;
            var outcome = Place(request);
            if (outcome == EnqueueOutcome.Queued)
            {
                lengthChanged(_pending.Count);
                _signal.Release();
            }
            return outcome;
        }
    }

    private EnqueueOutcome Place(TriggerRequest request)
    {
        if (IsFullRun(request))
        {
            if (_pending.Exists(p => IsFullRun(p) && p.Apply == request.Apply))
                return EnqueueOutcome.Coalesced;
            _pending.Add(request);
            return EnqueueOutcome.Queued;
        }

        var keys = request.RatingKeys!.Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count > MaxRatingKeysPerRequest)
            return EnqueueOutcome.Rejected;
        for (var i = 0; i < _pending.Count; i++)
        {
            var waiting = _pending[i];
            if (IsFullRun(waiting) || waiting.Apply != request.Apply || RecheckGroup(waiting) != RecheckGroup(request)
                || waiting.PlexAccountId != request.PlexAccountId)
            {
                continue;
            }
            var merged = waiting.RatingKeys!.Union(keys, StringComparer.Ordinal).ToList();
            if (merged.Count > MaxRatingKeysPerRequest)
                continue;
            _pending[i] = waiting with { RatingKeys = merged };
            return EnqueueOutcome.Coalesced;
        }
        if (_pending.Count(p => !IsFullRun(p)) >= MaxScopedRequests)
            return EnqueueOutcome.Rejected;
        _pending.Add(request with { RatingKeys = keys });
        return EnqueueOutcome.Queued;
    }

    /// <summary>
    /// Refuses new requests and, when asked, drops the waiting ones. Both happen under one lock, so no request can
    /// be accepted after the queue was emptied and before it was closed. A consumer waiting in
    /// <see cref="NextAsync"/> is woken.
    /// </summary>
    internal void Close(bool discardWaiting, Action<int> lengthChanged)
    {
        lock (_gate)
        {
            _completed = true;
            if (discardWaiting)
            {
                _pending.Clear();
                lengthChanged(_pending.Count);
            }
        }
        _signal.Release();
    }

    /// <summary>Takes the next queued request without waiting; false when none waits.</summary>
    internal bool TryDequeue(out TriggerRequest? request, Action<int> lengthChanged)
    {
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                request = null;
                return false;
            }
            request = _pending[0];
            _pending.RemoveAt(0);
            lengthChanged(_pending.Count);
            return true;
        }
    }

    /// <summary>The next request, or <c>null</c> once the queue is completed and empty.</summary>
    internal async Task<TriggerRequest?> NextAsync(Action<int> lengthChanged, CancellationToken ct)
    {
        while (true)
        {
            await _signal.WaitAsync(ct).ConfigureAwait(false);
            if (TryDequeue(out var request, lengthChanged))
                return request;
            lock (_gate)
            {
                if (_completed)
                    return null;
            }
        }
    }
}
