using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ShokoTimeTests
{
    /// <summary>A server nine hours ahead of UTC, so no result depends on the zone of the machine running the tests.</summary>
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");

    private static readonly DateTime Wall = new(2026, 3, 1, 21, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public void AValueShokoMarkedUtcIsTakenAsIs()
    {
        var utc = DateTime.SpecifyKind(Wall, DateTimeKind.Utc);

        Assert.Equal(new DateTimeOffset(2026, 3, 1, 21, 0, 0, TimeSpan.Zero), ShokoTime.Utc(utc));
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 21, 0, 0, TimeSpan.Zero), ShokoTime.FromServerLocal(utc, Tokyo));
    }

    [Fact]
    public void AnUnmarkedMyListOrImportDateIsUtc()
    {
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 21, 0, 0, TimeSpan.Zero), ShokoTime.Utc(Wall));
    }

    // Shoko 6.0.0 hands out a file's last-played date as the server's wall clock, without a kind once it has been
    // read back from the database. 9 pm in a zone nine hours ahead is noon UTC.
    [Fact]
    public void AnUnmarkedLastPlayedDateIsTheServersLocalTime()
    {
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), ShokoTime.FromServerLocal(Wall, Tokyo));
    }

    [Fact]
    public void ALastPlayedDateMarkedLocalIsConverted()
    {
        var local = DateTime.SpecifyKind(Wall, DateTimeKind.Local);

        Assert.Equal(new DateTimeOffset(local).ToUniversalTime(), ShokoTime.FromServerLocal(local, Tokyo));
        Assert.Equal(TimeSpan.Zero, ShokoTime.FromServerLocal(local, Tokyo).Offset);
    }

    [Fact]
    public void TheResultIsAlwaysAUtcOffset()
    {
        Assert.Equal(TimeSpan.Zero, ShokoTime.FromServerLocal(Wall, Tokyo).Offset);
        Assert.Equal(TimeSpan.Zero, ShokoTime.FromServerLocal(Wall).Offset);
    }

    /// <summary>One hour ahead of UTC, two from the last Sunday of March at 2 am to the last Sunday of October at 3 am.</summary>
    private static TimeZoneInfo ZoneWithSummerTime()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("test+1dst", TimeSpan.FromHours(1), "test", "test", "test summer", [rule]);
    }

    // 2:30 am on the night the clocks go forward never happened in that zone. A stored value can still say so, for
    // example after the server's zone was changed. It is read with the zone's standard offset and never throws,
    // because a throw here would fail the same write on every run.
    [Fact]
    public void ALocalTimeTheZoneSkippedIsReadWithTheStandardOffset()
    {
        var zone = ZoneWithSummerTime();
        var skipped = new DateTime(2026, 3, 29, 2, 30, 0, DateTimeKind.Unspecified);
        Assert.True(zone.IsInvalidTime(skipped));

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero), ShokoTime.FromServerLocal(skipped, zone));
    }

    [Fact]
    public void ASummerLocalTimeUsesTheSummerOffset()
    {
        var summer = new DateTime(2026, 7, 1, 21, 0, 0, DateTimeKind.Unspecified);

        Assert.Equal(new DateTimeOffset(2026, 7, 1, 19, 0, 0, TimeSpan.Zero), ShokoTime.FromServerLocal(summer, ZoneWithSummerTime()));
    }
}
