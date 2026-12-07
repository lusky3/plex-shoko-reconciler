using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Index behaviour from PXAR's test_mylist.py that the planner depends on (snapshot loading is Phase 2).</summary>
public class MyListIndexTests
{
    private static readonly DateTimeOffset T1 = Plans.T1, T2 = Plans.T2;

    [Fact]
    public void EpisodeWatchedViaOtherRelease()
    {
        var index = new MyListIndex([Plans.Entry(999, 50, T1), Plans.Entry(12345, 50, null)]);
        Assert.Contains(50, index.WatchedEids());
        Assert.True(index.FidWatched(999));
        Assert.False(index.FidWatched(12345));
    }

    [Fact]
    public void GenericEntryCountsForEpisode()
    {
        var index = new MyListIndex([new MyListSnapshotEntry(null, 60, 1, T1, "HDD", true)]);
        Assert.Contains(60, index.WatchedEids());
        Assert.False(index.HasFid(null));
        Assert.False(index.FidWatched(0));
    }

    [Fact]
    public void NullEpisodeIgnored()
    {
        var index = new MyListIndex([Plans.Entry(7, null, T1)]);
        Assert.Empty(index.WatchedEids());
        Assert.True(index.FidWatched(7));
        Assert.Empty(index.EidsForFid(7));
    }

    [Fact]
    public void MaxWatch()
    {
        var index = new MyListIndex([Plans.Entry(1, 50, T1), Plans.Entry(2, 50, T2), Plans.Entry(3, 51, T1)]);
        Assert.Equal(T2, index.MaxWatch([50, 51]));
        Assert.Null(index.MaxWatch([52]));
    }

    [Fact]
    public void MaxWatchIsNullWhenAnyWatchedEpisodeIsUndated()
    {
        var index = new MyListIndex([Plans.Entry(1, 50, T1), new MyListSnapshotEntry(2, 51, 1, null, "HDD", IsViewed: true)]);
        Assert.Null(index.MaxWatch([50, 51]));
        Assert.Equal(T1, index.MaxWatch([50]));
    }

    [Fact]
    public void HasFidCountsUnwatchedEntries()
    {
        var index = new MyListIndex([Plans.Entry(3, 50, null), Plans.Entry(4, 51, T1)]);
        Assert.True(index.HasFid(3));
        Assert.True(index.HasFid(4));
        Assert.False(index.HasFid(5));
        Assert.False(index.FidWatched(3));
    }

    [Fact]
    public void EidsForFidCollectsNonNullEids()
    {
        var index = new MyListIndex([Plans.Entry(3, 50, null), Plans.Entry(3, 51, null), Plans.Entry(3, null, null), Plans.Entry(4, 60, null)]);
        Assert.True(index.EidsForFid(3).SetEquals([50, 51]));
        Assert.Empty(index.EidsForFid(9));
        Assert.Empty(index.EidsForFid(null));
    }

    [Fact]
    public void IsViewedWithoutViewedAtMarksWatched()
    {
        var index = new MyListIndex([new MyListSnapshotEntry(5, 70, 1, null, "HDD", IsViewed: true)]);
        Assert.True(index.FidWatched(5));
        Assert.Contains(70, index.WatchedEids());
        Assert.Empty(index.EpisodeWatchedAt(70));
    }

    [Fact]
    public void FileStateReportsStateLatestViewdateAndAid()
    {
        var index = new MyListIndex(
        [
            new MyListSnapshotEntry(8, 80, null, T1, "HDD", true),
            new MyListSnapshotEntry(8, 81, 42, T2, "Deleted", true),
            new MyListSnapshotEntry(8, 82, 43, null, "Remote"),
        ]);
        Assert.Equal(new MyListFileState("HDD", T2, 42), index.FileState(8));
        Assert.Null(index.FileState(9));
        Assert.Null(index.FileState(null));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(25 * 60, true)]
    [InlineData(26 * 60, false)]
    [InlineData(-4, true)]
    [InlineData(-6, false)]
    public void SnapshotIsFreshRejectsFarFutureButAllowsSmallSkew(int ageMinutes, bool fresh) =>
        Assert.Equal(fresh, SnapshotFreshness.IsFresh(TimeSpan.FromMinutes(ageMinutes), TimeSpan.FromHours(26)));
}
