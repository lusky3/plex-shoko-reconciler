using Microsoft.Extensions.Time.Testing;
using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class RecheckScheduleTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Start);
    private readonly RecheckSchedule _schedule;

    public RecheckScheduleTests() => _schedule = new RecheckSchedule(_time);

    [Fact]
    public void The_delays_are_90_120_and_300_seconds_and_at_most_200_keys_wait()
    {
        Assert.Equal([TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300)], RecheckSchedule.Delays);
        Assert.Equal(200, RecheckSchedule.MaxPending);
        // every key due at once must fit one queued re-check request
        Assert.Equal(TriggerQueue.MaxRatingKeysPerRequest, RecheckSchedule.MaxPending);
    }

    [Fact]
    public void A_deferred_key_is_not_due_at_89_seconds_and_is_due_at_90()
    {
        Assert.Equal(RecheckOutcome.Pending, _schedule.Defer("rk1"));
        Assert.True(_schedule.IsPending("rk1"));
        Assert.Equal(Start + TimeSpan.FromSeconds(90), _schedule.NextDueAt);

        _time.Advance(TimeSpan.FromSeconds(89));
        Assert.Empty(_schedule.TakeDue());

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["rk1"], _schedule.TakeDue());
        Assert.Equal(1, _schedule.Attempt("rk1"));
        Assert.True(_schedule.IsPending("rk1"));
        Assert.Null(_schedule.NextDueAt); // taken: it waits for its re-check run, not for the clock
        Assert.Empty(_schedule.TakeDue());
    }

    [Fact]
    public void Deferring_a_pending_key_again_keeps_one_entry_and_its_first_due_time()
    {
        _schedule.Defer("rk1");
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(RecheckOutcome.AlreadyPending, _schedule.Defer("rk1"));
        Assert.Equal(1, _schedule.Count);
        Assert.Equal(Start + TimeSpan.FromSeconds(90), _schedule.NextDueAt);

        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(["rk1"], _schedule.TakeDue());
    }

    [Fact]
    public void A_key_taken_for_its_re_check_is_not_deferred_again_by_a_trigger()
    {
        _schedule.Defer("rk1");
        _time.Advance(TimeSpan.FromSeconds(90));
        _schedule.TakeDue();

        Assert.Equal(RecheckOutcome.AlreadyPending, _schedule.Defer("rk1"));
        Assert.Equal(1, _schedule.Attempt("rk1"));
    }

    [Fact]
    public void Three_misses_and_the_key_is_gone_reported_as_given_up()
    {
        _schedule.Defer("rk1");
        var delays = RecheckSchedule.Delays;
        for (var attempt = 1; attempt <= delays.Count; attempt++)
        {
            _time.Advance(delays[attempt - 1] - TimeSpan.FromSeconds(1));
            Assert.Empty(_schedule.TakeDue());
            _time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(["rk1"], _schedule.TakeDue());
            Assert.Equal(attempt, _schedule.Attempt("rk1"));

            var outcome = _schedule.Miss("rk1");
            Assert.Equal(attempt < delays.Count ? RecheckOutcome.Pending : RecheckOutcome.GaveUp, outcome);
        }

        Assert.False(_schedule.IsPending("rk1"));
        Assert.Null(_schedule.Attempt("rk1"));
        Assert.Equal(0, _schedule.Count);
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Empty(_schedule.TakeDue());
    }

    [Fact]
    public void A_miss_for_a_key_that_is_not_waiting_for_its_re_check_changes_nothing()
    {
        Assert.Equal(RecheckOutcome.NotPending, _schedule.Miss("unknown"));
        _schedule.Defer("rk1");
        Assert.Equal(RecheckOutcome.NotPending, _schedule.Miss("rk1")); // deferred, not taken yet
        Assert.Equal(Start + TimeSpan.FromSeconds(90), _schedule.NextDueAt);
    }

    [Fact]
    public void A_resolved_key_is_no_longer_pending()
    {
        _schedule.Defer("rk1");
        Assert.Equal(RecheckOutcome.Resolved, _schedule.Resolve("rk1"));
        Assert.False(_schedule.IsPending("rk1"));
        Assert.Equal(RecheckOutcome.NotPending, _schedule.Resolve("rk1"));
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(_schedule.TakeDue());
    }

    [Fact]
    public void Beyond_MaxPending_a_new_key_is_refused_and_a_pending_key_still_counts_as_pending()
    {
        for (var i = 0; i < RecheckSchedule.MaxPending; i++)
            Assert.Equal(RecheckOutcome.Pending, _schedule.Defer($"k{i}"));

        Assert.Equal(RecheckOutcome.Refused, _schedule.Defer("one-too-many"));
        Assert.False(_schedule.IsPending("one-too-many"));
        Assert.Equal(RecheckOutcome.AlreadyPending, _schedule.Defer("k0"));
        Assert.Equal(RecheckSchedule.MaxPending, _schedule.Count);

        _schedule.Resolve("k0");
        Assert.Equal(RecheckOutcome.Pending, _schedule.Defer("one-too-many"));
    }

    [Fact]
    public void Keys_due_together_are_taken_together_and_the_next_due_time_is_the_earliest()
    {
        _schedule.Defer("a");
        _time.Advance(TimeSpan.FromSeconds(10));
        _schedule.Defer("b");
        _time.Advance(TimeSpan.FromSeconds(10));
        _schedule.Defer("c");
        Assert.Equal(Start + TimeSpan.FromSeconds(90), _schedule.NextDueAt);

        _time.Advance(TimeSpan.FromSeconds(85)); // a and b are due, c is not
        Assert.Equal(["a", "b"], _schedule.TakeDue().Order(StringComparer.Ordinal));
        Assert.Equal(Start + TimeSpan.FromSeconds(110), _schedule.NextDueAt);
        Assert.Equal(["a", "b", "c"], _schedule.PendingKeys().Order(StringComparer.Ordinal));
    }
}
