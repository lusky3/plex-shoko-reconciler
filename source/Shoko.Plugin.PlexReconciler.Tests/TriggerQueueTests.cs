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

    [Theory]
    [InlineData("plex_webhook")]
    [InlineData("trigger_token")]
    public void A_webhook_or_token_request_is_not_merged_with_a_request_that_starts_no_re_check(string defers)
    {
        // A merged request runs under the waiting request's source. Merged into a trigger_api_key request, a webhook
        // item Plex has not played yet would get no deferral row and no re-check.
        Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(["1"], true, "trigger_api_key"), Record));
        Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(["2"], true, defers), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(["3"], true, "trigger_api_key"), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(["4"], true, "plex_webhook"), Record));

        Assert.True(_queue.TryDequeue(out var byKey, Record));
        Assert.Equal("trigger_api_key", byKey!.Source);
        Assert.Equal(["1", "3"], byKey.RatingKeys);
        Assert.True(_queue.TryDequeue(out var deferring, Record));
        Assert.Equal(defers, deferring!.Source);
        Assert.Equal(["2", "4"], deferring.RatingKeys);
    }

    [Fact]
    public void Requests_for_different_accounts_wait_apart_and_those_for_one_account_merge()
    {
        // A merged request steers one account's re-check only, so the other account would lose its own.
        foreach (long? account in new long?[] { null, 20, 30 })
            Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(["1"], true, "plex_webhook", account), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(["2"], true, "trigger_token", 20), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(["3"], true, "plex_webhook"), Record));

        List<(long?, string)> waiting = [];
        while (_queue.TryDequeue(out var next, Record))
            waiting.Add((next!.PlexAccountId, string.Join(' ', next.RatingKeys!)));
        Assert.Equal([(null, "1 3"), (20, "1 2"), (30, "1")], waiting);
    }

    [Fact]
    public void A_full_request_ignores_the_account_and_still_coalesces()
    {
        Assert.Equal(EnqueueOutcome.Queued, _queue.TryEnqueue(new TriggerRequest(null, true, "a", 20), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest(null, true, "b"), Record));
        Assert.Equal(EnqueueOutcome.Coalesced, _queue.TryEnqueue(new TriggerRequest([], true, "c", 30), Record));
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
