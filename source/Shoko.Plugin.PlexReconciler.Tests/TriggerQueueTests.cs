using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class TriggerQueueTests
{
    private readonly TriggerQueue _queue = new();
    private readonly List<int> _lengths = [];

    private void Record(int length) => _lengths.Add(length);

    [Fact]
    public void A_length_is_reported_for_each_change_and_not_for_a_coalesced_or_rejected_request()
    {
        Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(null, true, "a"), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(null, true, "b"), Record));
        Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(["1"], true, "c"), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(["2"], true, "d"), Record));
        var tooMany = Enumerable.Range(0, TriggerQueue.MaxRatingKeysPerRequest + 1).Select(i => $"k{i}").ToList();
        Assert.Equal(EnqueueOutcome.Rejected, _queue.TryEnqueue(new TriggerRequest(tooMany, true, "e"), Record));

        Assert.True(_queue.TryDequeue(out var first, Record));
        Assert.Equal("a", first!.Source);
        Assert.True(_queue.TryDequeue(out var second, Record));
        Assert.Equal(["1", "2"], second!.RatingKeys);
        Assert.False(_queue.TryDequeue(out var none, Record));
        Assert.Null(none);
        Assert.Equal([1, 2, 1, 0], _lengths);
    }

    [Fact]
    public void A_re_check_request_is_merged_only_with_another_re_check_request()
    {
        // A merged request runs under the waiting request's source, so a first trigger merged into a re-check
        // would never start its own re-check, and a re-check merged into a trigger would lose its attempt.
        Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(["1"], true, "plex_webhook"), Record));
        Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(["2"], true, "recheck"), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(["3"], true, "recheck"), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(["4"], true, "trigger_token"), Record));

        Assert.True(_queue.TryDequeue(out var trigger, Record));
        Assert.Equal("plex_webhook", trigger!.Source);
        Assert.Equal(["1", "4"], trigger.RatingKeys);
        Assert.True(_queue.TryDequeue(out var recheck, Record));
        Assert.Equal("recheck", recheck!.Source);
        Assert.Equal(["2", "3"], recheck.RatingKeys);
    }

    [Fact]
    public async Task A_closed_queue_hands_out_what_waits_and_then_ends()
    {
        _queue.TryEnqueue(new TriggerRequest(null, true, "a"), Record);
        _queue.Close(discardWaiting: false, Record);

        Assert.Equal(EnqueueOutcome.Rejected, _queue.TryEnqueue(new TriggerRequest(null, false, "late"), Record));
        var next = await _queue.NextAsync(Record, TestContext.Current.CancellationToken);
        Assert.Equal("a", next!.Source);
        Assert.Null(await _queue.NextAsync(Record, TestContext.Current.CancellationToken));
        Assert.Equal([1, 0], _lengths);
    }

    [Fact]
    public async Task Closing_with_discard_drops_what_waits_and_reports_an_empty_queue()
    {
        _queue.TryEnqueue(new TriggerRequest(null, true, "a"), Record);
        _queue.TryEnqueue(new TriggerRequest(["1"], true, "b"), Record);
        _queue.Close(discardWaiting: true, Record);

        Assert.False(_queue.TryDequeue(out _, Record));
        Assert.Null(await _queue.NextAsync(Record, TestContext.Current.CancellationToken));
        Assert.Equal([1, 2, 0], _lengths);
    }
}
