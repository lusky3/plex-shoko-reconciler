using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>The W table of <c>specs/resume-position.md</c>. Positions and times are in seconds, the item is 24 minutes.</summary>
public sealed class PositionPlannerTests
{
    private const long Duration = 24 * 60_000;
    private static readonly DateTimeOffset T = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Which side the three times make certainly newer.</summary>
    public enum Newer { Plex, Shoko, StaleUpdate, Neither }

    private static DateTimeOffset? At(int? seconds) => seconds is { } s ? T.AddSeconds(s) : null;

    private static PositionVerdict Decide(
        int plex, int shoko, (int Plex, int Shoko)? stored,
        int? viewed = null, int? updated = null, int? changed = null, int? threshold = 90, bool inConflict = false) =>
        PositionPlanner.Decide(
            new PlexSide(plex * 1000L, Duration, At(viewed)),
            new ShokoSide(shoko * 1000L, At(updated), At(changed)),
            stored is { } last ? new StoredPosition(last.Plex * 1000L, last.Shoko * 1000L, inConflict) : null,
            threshold);

    private static (int? Viewed, int? Updated, int? Changed) Times(Newer newer) => newer switch
    {
        Newer.Plex => (120, 0, null),
        Newer.Shoko => (0, 180, 120),
        // "last updated" is older than the view and only the change the plugin saw is later, as an import can leave it
        Newer.StaleUpdate => (120, 0, 240),
        _ => (60, 0, null),
    };

    [Theory]
    [InlineData(600, 300, 300, 300, PositionVerdict.ToShoko)] // only Plex changed
    [InlineData(300, 600, 300, 300, PositionVerdict.ToPlex)] // only Shoko changed
    [InlineData(300, 300, 300, 300, PositionVerdict.Nothing)]
    [InlineData(600, 0, 600, 0, PositionVerdict.Nothing)] // neither changed, although they differ
    [InlineData(304, 300, null, null, PositionVerdict.Store)]
    [InlineData(600, 0, null, null, PositionVerdict.ToShoko)]
    [InlineData(0, 600, null, null, PositionVerdict.ToPlex)]
    [InlineData(59, 0, null, null, PositionVerdict.Nothing)] // an item nobody started gets no row
    [InlineData(0, 600, 600, 600, PositionVerdict.Store)] // W-1: Plex went back to none
    [InlineData(600, 0, 600, 600, PositionVerdict.Store)] // W-1: Shoko went back to none
    [InlineData(720, 0, 600, 0, PositionVerdict.ToShoko)] // W-1: a later change
    [InlineData(0, 720, 0, 600, PositionVerdict.ToPlex)]
    [InlineData(0, 0, 600, 0, PositionVerdict.Store)]
    [InlineData(0, 0, 600, 600, PositionVerdict.Store)] // both went back to none
    [InlineData(0, 0, 0, 0, PositionVerdict.Nothing)]
    [InlineData(600, 600, 300, 300, PositionVerdict.Store)] // both changed to the same
    [InlineData(600, 600, 600, 300, PositionVerdict.Store)]
    [InlineData(600, 600, 300, 600, PositionVerdict.Store)]
    public void A_single_change_is_copied_without_asking_for_a_time(
        int plex, int shoko, int? storedPlex, int? storedShoko, PositionVerdict expected) =>
        Assert.Equal(expected, Decide(plex, shoko, storedPlex is { } p ? (p, storedShoko!.Value) : null));

    [Theory]
    [InlineData(600, 480, Newer.Plex, PositionVerdict.ToShoko)]
    [InlineData(600, 480, Newer.Shoko, PositionVerdict.ToPlex)]
    [InlineData(600, 480, Newer.StaleUpdate, PositionVerdict.Conflict)]
    [InlineData(600, 480, Newer.Neither, PositionVerdict.Conflict)]
    [InlineData(0, 480, Newer.Plex, PositionVerdict.Store)] // W-1: the side without a position is the newer one
    [InlineData(0, 480, Newer.Shoko, PositionVerdict.ToPlex)]
    [InlineData(0, 480, Newer.StaleUpdate, PositionVerdict.Conflict)]
    [InlineData(0, 480, Newer.Neither, PositionVerdict.Conflict)]
    [InlineData(600, 0, Newer.Plex, PositionVerdict.ToShoko)]
    [InlineData(600, 0, Newer.Shoko, PositionVerdict.Store)] // W-1
    [InlineData(600, 0, Newer.StaleUpdate, PositionVerdict.Conflict)]
    [InlineData(600, 0, Newer.Neither, PositionVerdict.Conflict)]
    public void When_both_changed_only_a_certainly_newer_side_wins(int plex, int shoko, Newer newer, PositionVerdict expected)
    {
        var (viewed, updated, changed) = Times(newer);

        Assert.Equal(expected, Decide(plex, shoko, (300, 300), viewed, updated, changed));
    }

    [Theory]
    [InlineData(Newer.Plex, PositionVerdict.ToShoko)]
    [InlineData(Newer.Shoko, PositionVerdict.ToPlex)]
    [InlineData(Newer.StaleUpdate, PositionVerdict.Conflict)]
    [InlineData(Newer.Neither, PositionVerdict.Conflict)]
    public void Nothing_stored_and_two_positions_count_as_both_changed(Newer newer, PositionVerdict expected)
    {
        var (viewed, updated, changed) = Times(newer);

        Assert.Equal(expected, Decide(600, 480, null, viewed, updated, changed));
    }

    [Theory]
    [InlineData(120, 0, null, PositionVerdict.ToShoko)]
    [InlineData(119, 0, null, PositionVerdict.Conflict)]
    [InlineData(0, 120, 120, PositionVerdict.ToPlex)]
    [InlineData(0, 119, 120, PositionVerdict.Conflict)]
    [InlineData(0, 120, 119, PositionVerdict.Conflict)]
    [InlineData(0, 0, 120, PositionVerdict.Conflict)] // "last updated" is not later than the view
    [InlineData(0, null, 120, PositionVerdict.Conflict)]
    [InlineData(0, 3600, null, PositionVerdict.Conflict)] // W-2: a subtitle choice moves "last updated" too
    [InlineData(null, 0, null, PositionVerdict.Conflict)]
    [InlineData(null, 0, 3600, PositionVerdict.Conflict)]
    [InlineData(3600, null, null, PositionVerdict.Conflict)]
    [InlineData(120, 0, 121, PositionVerdict.Conflict)] // the change was seen 1 s after the view
    [InlineData(120, 0, 239, PositionVerdict.Conflict)] // and 1:59 after it
    [InlineData(120, 0, 1, PositionVerdict.Conflict)] // 1:59 before the view
    [InlineData(120, 0, 0, PositionVerdict.ToShoko)] // 2:00 before it
    public void W2_a_side_is_newer_by_two_minutes_of_a_time_that_can_be_trusted(
        int? viewed, int? updated, int? changed, PositionVerdict expected) =>
        Assert.Equal(expected, Decide(600, 480, (300, 300), viewed, updated, changed));

    [Theory]
    [InlineData(600, 480, 600, 480, Newer.Plex, PositionVerdict.Conflict)] // neither side moved, whatever the times say
    [InlineData(604, 484, 600, 480, Newer.Neither, PositionVerdict.Conflict)]
    [InlineData(0, 480, 0, 480, Newer.Shoko, PositionVerdict.Conflict)]
    [InlineData(0, 480, 600, 480, Newer.Shoko, PositionVerdict.Store)] // Plex went back to none
    [InlineData(600, 0, 600, 480, Newer.Plex, PositionVerdict.Store)] // Shoko went back to none
    [InlineData(300, 480, 600, 480, Newer.Shoko, PositionVerdict.ToShoko)] // only Plex moved, so no time is asked
    [InlineData(600, 840, 600, 480, Newer.Plex, PositionVerdict.ToPlex)] // only Shoko moved
    [InlineData(480, 480, 600, 480, Newer.Neither, PositionVerdict.Store)] // Plex moved to Shoko's position
    [InlineData(604, 604, 600, 608, Newer.Neither, PositionVerdict.Store)] // the same now, neither moved by 5 s
    [InlineData(300, 840, 600, 480, Newer.Plex, PositionVerdict.ToShoko)] // both moved: W-2
    [InlineData(300, 840, 600, 480, Newer.Shoko, PositionVerdict.ToPlex)]
    [InlineData(300, 840, 600, 480, Newer.Neither, PositionVerdict.Conflict)]
    public void W3_a_conflict_stays_until_a_side_differs_from_what_is_stored(
        int plex, int shoko, int storedPlex, int storedShoko, Newer newer, PositionVerdict expected)
    {
        var (viewed, updated, changed) = Times(newer);

        Assert.Equal(expected, Decide(plex, shoko, (storedPlex, storedShoko), viewed, updated, changed, inConflict: true));
    }

    [Fact]
    public void I5_an_absurd_position_or_length_does_not_overflow()
    {
        // Each would wrap round and land on the other side of the threshold.
        const long Huge = long.MaxValue / 50;
        Assert.Equal(PositionVerdict.PlexPastThreshold, PositionPlanner.Decide(
            new PlexSide(Huge, Duration, null), new ShokoSide(0, null, null), null, 90));
        Assert.Equal(PositionVerdict.ToShoko, PositionPlanner.Decide(
            new PlexSide(600_000, Huge * 2, null), new ShokoSide(0, null, null), null, 90));
    }

    [Fact]
    public void AnImportWithAnOldDateIsNotNewer() =>
        // The plugin saw the change an hour after the view, and the date saved with it is older than the view.
        Assert.Equal(PositionVerdict.Conflict, Decide(600, 480, (300, 300), viewed: 0, updated: -3600, changed: 3600));

    [Fact]
    public void AfterTheLastWriteWasOursAndTheLedgerIsLostNothingOlderWins()
    {
        // Plex's view time is that of our own write, then Shoko moves on
        Assert.Equal(PositionVerdict.ToPlex, Decide(600, 840, null, viewed: 0, updated: 180, changed: 180));
        Assert.Equal(PositionVerdict.Conflict, Decide(600, 840, null, viewed: 0, updated: 180));
    }

    [Theory]
    [InlineData(59_999, 0, PositionVerdict.Nothing)]
    [InlineData(60_000, 0, PositionVerdict.ToShoko)]
    [InlineData(0, 59_999, PositionVerdict.Nothing)]
    [InlineData(0, 60_000, PositionVerdict.ToPlex)]
    [InlineData(60_000, 59_999, PositionVerdict.ToShoko)]
    [InlineData(304_999, 300_000, PositionVerdict.Store)]
    [InlineData(305_000, 300_000, PositionVerdict.Conflict)]
    public void I4_under_60_seconds_is_none_and_under_5_seconds_apart_is_the_same(
        long plexMs, long shokoMs, PositionVerdict expected) =>
        Assert.Equal(expected, PositionPlanner.Decide(
            new PlexSide(plexMs, Duration, null), new ShokoSide(shokoMs, null, null), null, 90));

    [Theory]
    [InlineData(304_999, PositionVerdict.Nothing)]
    [InlineData(305_000, PositionVerdict.ToShoko)]
    [InlineData(295_001, PositionVerdict.Nothing)]
    [InlineData(295_000, PositionVerdict.ToShoko)]
    public void I4_a_side_changed_when_it_is_5_seconds_from_what_is_stored(long plexMs, PositionVerdict expected) =>
        Assert.Equal(expected, PositionPlanner.Decide(
            new PlexSide(plexMs, Duration, null),
            new ShokoSide(600_000, null, null),
            new StoredPosition(300_000, 600_000),
            90));

    [Theory]
    [InlineData(0, 600, 59, 600, PositionVerdict.Nothing)]
    [InlineData(600, 0, 600, 59, PositionVerdict.Nothing)]
    [InlineData(600, 0, 59, 59, PositionVerdict.ToShoko)]
    [InlineData(0, 0, 59, 59, PositionVerdict.Nothing)]
    [InlineData(58, 600, 61, 600, PositionVerdict.Store)]
    public void I4_a_stored_position_under_60_seconds_is_none_too(
        int plex, int shoko, int storedPlex, int storedShoko, PositionVerdict expected) =>
        Assert.Equal(expected, Decide(plex, shoko, (storedPlex, storedShoko)));

    [Theory]
    [InlineData(1320, 300, 90, PositionVerdict.PlexPastThreshold)]
    [InlineData(300, 1320, 90, PositionVerdict.ShokoPastThreshold)]
    [InlineData(1295, 300, 90, PositionVerdict.ToShoko)]
    [InlineData(1296, 300, 90, PositionVerdict.PlexPastThreshold)]
    [InlineData(300, 1296, 90, PositionVerdict.ShokoPastThreshold)]
    [InlineData(720, 300, 50, PositionVerdict.PlexPastThreshold)]
    [InlineData(300, 600, null, PositionVerdict.ShokoPastThreshold)] // nothing is written to Plex
    [InlineData(600, 300, null, PositionVerdict.ToShoko)] // 90% counts towards Shoko
    [InlineData(1296, 300, null, PositionVerdict.PlexPastThreshold)]
    [InlineData(0, 300, null, PositionVerdict.Store)] // nothing to copy, so no threshold
    [InlineData(1320, 1320, 90, PositionVerdict.Store)]
    public void I5_a_position_at_or_past_the_played_threshold_is_not_copied(
        int plex, int shoko, int? threshold, PositionVerdict expected) =>
        Assert.Equal(expected, Decide(plex, shoko, (300, 300), threshold: threshold));

    [Fact]
    public void I5_without_a_duration_nothing_is_copied()
    {
        Assert.Equal(PositionVerdict.PlexPastThreshold, PositionPlanner.Decide(
            new PlexSide(600_000, 0, null), new ShokoSide(0, null, null), null, 90));
        Assert.Equal(PositionVerdict.ShokoPastThreshold, PositionPlanner.Decide(
            new PlexSide(0, 0, null), new ShokoSide(600_000, null, null), null, 90));
    }

    // W-5: after a winner that was not copied, the caller stores the other side's position and leaves the winner's
    // as it was, here none.
    [Fact]
    public void W5_a_Shoko_position_that_was_not_copied_does_not_bring_back_the_one_in_Plex()
    {
        var (viewed, updated, changed) = Times(Newer.Shoko);
        Assert.Equal(PositionVerdict.ShokoPastThreshold, Decide(600, 1320, null, viewed, updated, changed));

        Assert.Equal(PositionVerdict.Nothing, Decide(600, 0, (600, 0))); // Shoko went back to none
        Assert.Equal(PositionVerdict.ToPlex, Decide(600, 840, (600, 0)));
        Assert.Equal(PositionVerdict.ToShoko, Decide(720, 0, (600, 0)));
    }

    [Fact]
    public void W5_a_Plex_position_that_was_not_copied_does_not_bring_back_the_one_in_Shoko()
    {
        var (viewed, updated, changed) = Times(Newer.Plex);
        Assert.Equal(PositionVerdict.PlexPastThreshold, Decide(1320, 600, null, viewed, updated, changed));

        Assert.Equal(PositionVerdict.Nothing, Decide(0, 600, (0, 600))); // Plex went back to none
        Assert.Equal(PositionVerdict.ToShoko, Decide(840, 600, (0, 600)));
        Assert.Equal(PositionVerdict.ToPlex, Decide(0, 720, (0, 600)));
    }

    [Fact]
    public void Positions_less_than_5_seconds_apart_are_the_same_either_way()
    {
        Assert.True(PositionPlanner.Same(300_000, 304_999));
        Assert.True(PositionPlanner.Same(304_999, 300_000));
        Assert.False(PositionPlanner.Same(300_000, 305_000));
        Assert.False(PositionPlanner.Same(305_000, 300_000));
        // On the two sides of 60 seconds one of them counts as none.
        Assert.False(PositionPlanner.Same(59_000, 61_000));
        Assert.True(PositionPlanner.Same(0, 59_000));
    }
}
