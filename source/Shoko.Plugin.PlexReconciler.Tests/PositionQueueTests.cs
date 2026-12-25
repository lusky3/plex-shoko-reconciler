using Microsoft.Extensions.Time.Testing;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PositionQueueTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly SyncUser Ann = new(2, "ann", 12);
    private static readonly SyncUser Ben = new(3, "ben", 13);

    private readonly FakeTimeProvider _time = new(Start);
    private readonly PositionQueue _queue;

    public PositionQueueTests() => _queue = new PositionQueue(_time);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PositionRequest Item(string key, int due = 0, SyncUser? user = null, long? position = null) =>
        new(key, null, user, position, Start, Start.AddSeconds(due));

    private static PositionRequest OfFile(int file, int due = 0) => new(null, file, null, null, Start, Start.AddSeconds(due));

    private static Task<PositionRequest> Within(Task<PositionRequest> next) => next.WaitAsync(TimeSpan.FromSeconds(30), Ct);

    private Task<PositionRequest> Next() => Within(_queue.NextAsync(Ct));

    private async Task AssertEmpty()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _time.Advance(TimeSpan.FromDays(1));
        var next = _queue.NextAsync(stop.Token);
        Assert.False(next.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(next));
    }

    [Fact]
    public async Task TheNewestReplacesAnOlderOne()
    {
        Assert.True(_queue.Add(Item("rk1", user: Ann, position: 600_000)));
        Assert.True(_queue.Add(Item("rk1", user: Ann, position: 300_000)));

        Assert.Equal(300_000, (await Next()).PositionMs);
        await AssertEmpty();
    }

    // The clock can be set back between two webhooks, so the times don't say which one is the newer.
    [Fact]
    public async Task TheLastRequestOfAnItemStaysWhateverItsTime()
    {
        _queue.Add(Item("rk1", 0, Ann, 600_000));
        _queue.Add(new PositionRequest("rk1", null, Ann, 900_000, Start.AddHours(-1), Start.AddHours(-1)));

        Assert.Equal(900_000, (await Next()).PositionMs);
        await AssertEmpty();
    }

    // Plex needs that time after its latest webhook (T-2). The earlier one is of a clock that was set back.
    [Theory]
    [InlineData(10, 30)]
    [InlineData(30, 10)]
    public void AnItemGetsTheDueTimeOfTheLast(int first, int second)
    {
        _queue.Add(Item("rk1", first));
        _queue.Add(Item("rk1", second));

        Assert.Equal(Start.AddSeconds(second), _queue.NextDueAt);
    }

    // A player saves its position in Shoko every few seconds, which must not put the copy off (T-3).
    [Theory]
    [InlineData(10, 30)]
    [InlineData(30, 10)]
    public async Task AReplacementKeepsTheEarlierDueTime(int first, int second)
    {
        _queue.Add(OfFile(7, first));
        _queue.Add(OfFile(7, second) with { ArrivedAt = Start.AddSeconds(3) });
        var next = _queue.NextAsync(Ct);

        _time.Advance(TimeSpan.FromSeconds(10));

        var request = await Within(next);
        Assert.Equal((Start.AddSeconds(3), Start.AddSeconds(10)), (request.ArrivedAt, request.DueAt));
    }

    [Fact]
    public async Task TwoUsersOfOneItemBothWait()
    {
        _queue.Add(Item("rk1", 0));
        _queue.Add(Item("rk1", 1, Ann, 300_000));
        _queue.Add(Item("rk1", 2, Ben, 600_000));
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Null((await Next()).User);
        Assert.Equal(Ann, (await Next()).User);
        Assert.Equal(Ben, (await Next()).User);
    }

    [Fact]
    public async Task AnItemAndAFileAreDifferentRequests()
    {
        _queue.Add(Item("7"));
        _queue.Add(OfFile(7, 1));
        _queue.Add(OfFile(8, 2));
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(Item("7"), await Next());
        Assert.Equal(OfFile(7, 1), await Next());
        Assert.Equal(OfFile(8, 2), await Next());
    }

    [Fact]
    public async Task ARequestWaitsUntilItIsDue()
    {
        _queue.Add(Item("rk1", 10));
        var next = _queue.NextAsync(Ct);

        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(next.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal("rk1", (await Within(next)).RatingKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEarlierRequestWakesTheWait(bool somethingWaits)
    {
        if (somethingWaits)
            _queue.Add(Item("later", 60));
        var next = _queue.NextAsync(Ct);
        Assert.False(next.IsCompleted);

        _queue.Add(Item("now"));

        Assert.Equal("now", (await Within(next)).RatingKey);
    }

    [Fact]
    public async Task AnEarlierRequestShortensTheWaitToItsOwnTime()
    {
        var clock = new ReconcileWorkerTests.DelayRecordingTime(_time);
        var queue = new PositionQueue(clock);
        queue.Add(Item("later", 60));
        var next = queue.NextAsync(Ct);
        Assert.Equal(TimeSpan.FromSeconds(60), await clock.NextDelayAsync());

        queue.Add(Item("sooner", 10));
        // Only once the new delay exists does advancing the clock count towards it.
        Assert.Equal(TimeSpan.FromSeconds(10), await clock.NextDelayAsync());
        for (var second = 1; second < 10; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            Assert.False(next.IsCompleted);
        }
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal("sooner", (await Within(next)).RatingKey);
    }

    [Fact]
    public async Task ARemainingWaitUnderAMillisecondDoesNotSpin()
    {
        _queue.Add(new PositionRequest("rk1", null, null, null, Start, Start + TimeSpan.FromMicroseconds(500)));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        // On its own thread, because a loop that spins never gives the call back.
        var call = Task.Factory.StartNew(
            () => _queue.NextAsync(stop.Token), stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            var next = await call.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.False(next.IsCompleted);

            _time.Advance(TimeSpan.FromMilliseconds(1));

            Assert.Equal("rk1", (await Within(next)).RatingKey);
        }
        finally
        {
            // Ends the loop when it does spin.
            await stop.CancelAsync();
        }
    }

    [Fact]
    public async Task AFullQueueRefusesANewItemAndTakesAReplacement()
    {
        for (var i = 0; i < 200; i++)
            Assert.True(_queue.Add(OfFile(i, i)));

        Assert.False(_queue.Add(OfFile(999)));
        Assert.False(_queue.Add(Item("one-too-many")));
        var replacement = OfFile(0) with { ArrivedAt = Start.AddSeconds(3) };
        Assert.True(_queue.Add(replacement));
        Assert.Equal(replacement, await Next());
        // The place that is free now takes a new item again.
        Assert.True(_queue.Add(Item("one-too-many")));
        Assert.Equal("one-too-many", (await Next()).RatingKey);
    }

    [Fact]
    public async Task WebhooksLeaveRoomForWhatShokoReports()
    {
        for (var i = 0; i < 150; i++)
            Assert.True(_queue.Add(Item($"rk{i}", i)));

        Assert.False(_queue.Add(Item("one-too-many")));
        Assert.True(_queue.Add(Item("rk0", position: 300_000)));
        for (var i = 0; i < 50; i++)
            Assert.True(_queue.Add(OfFile(i, 500)));
        Assert.False(_queue.Add(OfFile(999)));

        Assert.Equal(300_000, (await Next()).PositionMs);
        Assert.True(_queue.Add(Item("one-too-many")));
    }

    [Fact]
    public async Task AHeldRequestIsPutOffAndTheNextOneTaken()
    {
        _queue.Add(Item("held", -3));
        _queue.Add(Item("first", -2));
        _queue.Add(Item("second", -1));
        _queue.Add(Item("not due", 60));
        var until = Start.AddSeconds(30);
        DateTimeOffset? Held(PositionRequest request, DateTimeOffset now)
        {
            Assert.Equal(Start, now);
            return request.RatingKey == "held" ? until : null;
        }

        Assert.Equal("first", _queue.TakeDue(Held)?.RatingKey);
        Assert.Equal("second", _queue.TakeDue(Held)?.RatingKey);
        Assert.Null(_queue.TakeDue(Held));

        Assert.Equal(until, _queue.NextDueAt);
        var wait = _queue.WaitAsync(Ct);
        Assert.False(wait.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(30));
        await wait.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(Item("held", 30), await Next());
    }

    [Fact]
    public async Task WhatIsDueStaysUntilItIsTakenAndCanBeReplaced()
    {
        _queue.Add(Item("rk1", 0, Ann, 600_000));
        await _queue.WaitAsync(Ct);

        _queue.Add(Item("rk1", 0, Ann, 900_000));

        Assert.Equal(900_000, (await Next()).PositionMs);
        await AssertEmpty();
    }

    [Fact]
    public async Task CancellationEndsTheWaitAndLosesNothing()
    {
        _queue.Add(Item("rk1", 10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var next = _queue.NextAsync(stop.Token);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(next));

        _time.Advance(TimeSpan.FromSeconds(10));
        // A stopped consumer takes nothing, even what is due.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(_queue.NextAsync(stop.Token)));
        Assert.Equal("rk1", (await Next()).RatingKey);
    }
}

internal static class PositionQueueExtensions
{
    /// <summary>Waits for the request that is due first and takes it, with none held.</summary>
    public static async Task<PositionRequest> NextAsync(this PositionQueue queue, CancellationToken ct)
    {
        await queue.WaitAsync(ct);
        return queue.TakeDue((_, _) => null)!;
    }
}
