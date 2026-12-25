using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class SeenShokoPositionsTests
{
    private static readonly DateTimeOffset T = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly SeenShokoPositions _seen = new();

    private bool Observe(long positionMs, int second = 0, bool own = false, int user = 1, int video = 7) =>
        _seen.Observe(user, video, positionMs, T.AddSeconds(second), own);

    private DateTimeOffset? ChangedAt(long positionMs, int user = 1, int video = 7) => _seen.ChangedAt(user, video, positionMs);

    [Fact]
    public void TheFirstSightHasNoTime()
    {
        Assert.Null(ChangedAt(600_000));

        Assert.True(Observe(600_000));

        Assert.Null(ChangedAt(600_000));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(59_999)]
    public void AFirstSightWithoutAPositionNeedsNoCopy(long positionMs)
    {
        Assert.False(Observe(positionMs));

        // It is kept all the same, so a later position is a change.
        Assert.True(Observe(600_000, 30));
        Assert.Equal(T.AddSeconds(30), ChangedAt(600_000));
    }

    [Fact]
    public void ASubtitleChangeIsNoChange()
    {
        Observe(300_000);
        Observe(600_000, 10);

        Assert.False(Observe(600_000, 3600));
        Assert.False(Observe(604_999, 7200));

        Assert.Equal(T.AddSeconds(10), ChangedAt(600_000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOwnSaveIsNoChange(bool seenBefore)
    {
        if (seenBefore)
        {
            Observe(300_000);
            Observe(400_000, 10);
        }

        Assert.False(Observe(600_000, 20, own: true));

        Assert.Null(ChangedAt(600_000));
        // The player's next save of what the plugin wrote is no change either.
        Assert.False(Observe(600_000, 30));
    }

    [Fact]
    public void ARealChangeHasItsTime()
    {
        Observe(300_000);

        Assert.True(Observe(600_000, 40));

        Assert.Equal(T.AddSeconds(40), ChangedAt(600_000));
        Assert.Equal(T.AddSeconds(40), ChangedAt(604_999));
    }

    [Fact]
    public void SmallStepsAddUpToAChange()
    {
        Observe(300_000);

        Assert.False(Observe(303_000, 3));
        Assert.True(Observe(306_000, 6));

        Assert.Equal(T.AddSeconds(6), ChangedAt(306_000));
    }

    [Fact]
    public void AResetIsAChange()
    {
        Observe(600_000);

        Assert.True(Observe(0, 50));

        Assert.Equal(T.AddSeconds(50), ChangedAt(0));
    }

    [Fact]
    public void AnotherPositionThanTheKeptOneHasNoTime()
    {
        Observe(300_000);
        Observe(600_000, 10);

        Assert.Null(ChangedAt(605_000));
        Assert.Null(ChangedAt(300_000));
        Assert.Null(ChangedAt(0));
    }

    [Fact]
    public void UsersAreApart()
    {
        Observe(300_000);
        Observe(600_000, 10);

        Assert.True(Observe(600_000, 20, user: 2));

        Assert.Equal(T.AddSeconds(10), ChangedAt(600_000));
        Assert.Null(ChangedAt(600_000, user: 2));
        Assert.Null(ChangedAt(600_000, video: 8));
    }

    [Fact]
    public void TheOldestOf501IsForgotten()
    {
        for (var video = 1; video <= 500; video++)
        {
            Observe(300_000, video: video);
            Observe(600_000, 10, video: video);
        }
        // Seen again, so the second file is now the one observed longest ago.
        Observe(600_000, 20, video: 1);

        Observe(300_000, 30, video: 501);

        Assert.Null(ChangedAt(600_000, video: 2));
        Assert.NotNull(ChangedAt(600_000, video: 1));
        Assert.NotNull(ChangedAt(600_000, video: 3));
    }
}
