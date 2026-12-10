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
}
