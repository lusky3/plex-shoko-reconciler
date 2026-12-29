using Moq;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Models;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Release;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Shoko;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ShokoAdapterTests
{
    private readonly PlexReconcilerConfig _config = new();

    private ShokoSnapshotReader Reader(Mock<IMylistService> mylist, Mock<IVideoService> videos, DateTimeOffset? now = null) =>
        new(videos.Object, mylist.Object, new FakeSettings(_config), new FixedTime(now ?? Now));

    private static Mock<IVideo> Video(int id, string path, int? fid = 123, bool manual = false)
    {
        var file = new Mock<IVideoFile>();
        file.SetupGet(f => f.Path).Returns(path);
        var xref = new Mock<IVideoCrossReference>();
        xref.SetupGet(x => x.AnidbEpisodeID).Returns(50);
        xref.SetupGet(x => x.AnidbAnimeID).Returns(7);
        var release = new Mock<IReleaseInfo>();
        release.SetupGet(r => r.ProviderName).Returns("AniDB");
        release.SetupGet(r => r.ID).Returns(fid is { } f ? $"anidb://0123456789abcdef0123456789abcdef+{f}" : "");
        release.SetupGet(r => r.ReleaseURI).Returns(fid is { } uriFid ? $"https://anidb.net/file/{uriFid}" : null);
        var group = new Mock<IReleaseGroup>();
        group.SetupGet(g => g.ShortName).Returns("GRP");
        release.SetupGet(r => r.Group).Returns(group.Object);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(id);
        video.SetupGet(v => v.IsManuallyLinked).Returns(manual);
        video.SetupGet(v => v.ImportedAt).Returns(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        video.SetupGet(v => v.Files).Returns([file.Object]);
        video.SetupGet(v => v.CrossReferences).Returns([xref.Object]);
        video.SetupGet(v => v.ReleaseInfo).Returns(release.Object);
        return video;
    }

    private static IReleaseInfo Release(string providerName, string? id, string? releaseUri)
    {
        var release = new Mock<IReleaseInfo>();
        release.SetupGet(r => r.ProviderName).Returns(providerName);
        release.SetupGet(r => r.ID).Returns(id);
        release.SetupGet(r => r.ReleaseURI).Returns(releaseUri);
        return release.Object;
    }

    private static Mock<IMylistService> Mylist(params MylistEntry[] entries)
    {
        var mylist = new Mock<IMylistService>();
        mylist.Setup(m => m.GetEntriesAsync(It.IsAny<MylistFetchMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entries);
        return mylist;
    }

    [Fact]
    public async Task TheWatchTriggerReadsOnlyShokosCacheAndNothingElseOfTheMyListApi()
    {
        var mylist = Mylist(new MylistEntry { FileID = 123, EpisodeID = 50, AnimeID = 7, IsViewed = true });

        var index = await Reader(mylist, new Mock<IVideoService>()).ReadCachedAsync(TestContext.Current.CancellationToken);

        Assert.True(index.FidWatched(123));
        // No Http, no Udp, no Auto (which takes the setting's Http), and no other call.
        mylist.Verify(m => m.GetEntriesAsync(MylistFetchMode.Cache | MylistFetchMode.IgnoreTimeCheck, It.IsAny<CancellationToken>()), Times.Once());
        mylist.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReadsFilesAndMyListIntoTheDomainModel()
    {
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetAllVideos()).Returns([Video(1, "/shoko/a/e1.mkv").Object]);
        var mylist = Mylist(new MylistEntry { FileID = 123, EpisodeID = 50, AnimeID = 7, IsViewed = true, ViewedAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc) });

        var snapshot = await Reader(mylist, videos).ReadAsync(TestContext.Current.CancellationToken);

        var file = Assert.Single(snapshot.Files);
        Assert.Equal(1, file.VideoId);
        Assert.Equal(123, file.AniDBFileId);
        Assert.Equal([50], file.EpisodeIds);
        Assert.False(file.ManualLink);
        Assert.Equal(["/shoko/a/e1.mkv"], file.AbsolutePaths);
        Assert.Equal(7, file.AnimeId);
        Assert.Equal("GRP", file.ReleaseGroup);
        Assert.True(snapshot.Index.FidWatched(123));
        Assert.True(snapshot.Fresh);
    }

    [Fact]
    public async Task EmptyMyListIsNeverFetchedSoStale()
    {
        var snapshot = await Reader(Mylist(), new Mock<IVideoService>()).ReadAsync(TestContext.Current.CancellationToken);
        Assert.Null(snapshot.FetchedAt);
        Assert.False(snapshot.Fresh);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(26)]
    [InlineData(int.MaxValue)]
    public async Task NonEmptyMyListIsFreshWhateverTheMaxAge(int maxAgeHours)
    {
        // Shoko exposes no fetch time, so the age is unknown; an absurd setting must not overflow and fail the run
        _config.SnapshotMaxAgeHours = maxAgeHours;
        var mylist = Mylist(new MylistEntry { FileID = 123, EpisodeID = 50, AnimeID = 7 });
        var snapshot = await Reader(mylist, new Mock<IVideoService>()).ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(snapshot.Fresh);
        Assert.Equal(Now, snapshot.FetchedAt);
    }

    [Fact]
    public async Task TheSnapshotCountsMyListRowsAndDistinctMyListIds()
    {
        var mylist = Mylist(
            new MylistEntry { MylistID = 900, FileID = 123, EpisodeID = 50 },
            new MylistEntry { MylistID = 900, FileID = 123, EpisodeID = 51 },
            new MylistEntry { MylistID = 901, FileID = 124, EpisodeID = 52 });

        var snapshot = await Reader(mylist, new Mock<IVideoService>()).ReadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, snapshot.MylistRows);
        Assert.Equal(2, snapshot.MylistIds);
    }

    [Fact]
    public async Task MyListFailureBecomesShokoException()
    {
        var mylist = new Mock<IMylistService>();
        mylist.Setup(m => m.GetEntriesAsync(It.IsAny<MylistFetchMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        await Assert.ThrowsAsync<ShokoException>(() => Reader(mylist, new Mock<IVideoService>()).ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SnapshotReaderRethrowsNotReady()
    {
        var mylist = new Mock<IMylistService>();
        mylist.Setup(m => m.GetEntriesAsync(It.IsAny<MylistFetchMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("wrapped", new global::Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException("not ready")));

        var failure = await Record.ExceptionAsync(() => Reader(mylist, new Mock<IVideoService>()).ReadAsync(TestContext.Current.CancellationToken));

        Assert.IsType<ShokoNotReadyException>(failure);
        Assert.IsNotType<ShokoException>(failure);
    }

    [Fact]
    public async Task SnapshotReaderRethrowsNotReadyFromTheVideoList()
    {
        var mylist = new Mock<IMylistService>();
        mylist.Setup(m => m.GetEntriesAsync(It.IsAny<MylistFetchMode>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetAllVideos())
            .Throws(new global::Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException("not ready"));

        var failure = await Record.ExceptionAsync(() => Reader(mylist, videos).ReadAsync(TestContext.Current.CancellationToken));

        Assert.IsType<ShokoNotReadyException>(failure);
    }

    // Without this the run ended as error:InvalidOperationException with no report, unlike a failed MyList read.
    [Fact]
    public async Task VideoListFailureBecomesShokoException()
    {
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetAllVideos()).Throws(new InvalidOperationException("boom at /secret/path"));

        var failure = await Assert.ThrowsAsync<ShokoException>(() => Reader(Mylist(), videos).ReadAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Shoko's videos could not be listed (InvalidOperationException)", failure.Message);
        Assert.IsType<InvalidOperationException>(failure.InnerException);
    }

    [Fact]
    public async Task AVideoThatCannotBeReadWhileListingBecomesShokoException()
    {
        var broken = Video(1, "/shoko/a/e1.mkv");
        broken.SetupGet(v => v.CrossReferences).Throws(new NullReferenceException());
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetAllVideos()).Returns([broken.Object]);

        var failure = await Assert.ThrowsAsync<ShokoException>(() => Reader(Mylist(), videos).ReadAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Shoko's videos could not be listed (NullReferenceException)", failure.Message);
    }

    [Fact]
    public async Task ACancellationWhileListingVideosStaysACancellation()
    {
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetAllVideos()).Throws(new OperationCanceledException());

        var failure = await Record.ExceptionAsync(() => Reader(Mylist(), videos).ReadAsync(TestContext.Current.CancellationToken));

        Assert.IsType<OperationCanceledException>(failure);
    }

    // What the worker and the Status page then see: a run that ended with a report, not one that threw.
    [Fact]
    public async Task AVideoListFailureEndsTheRunWithSnapshotUnavailableAndAReport()
    {
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetAllVideos()).Throws(new InvalidOperationException("boom"));
        using var h = new RunnerHarness();
        using var ledger = new Storage.LedgerStore(h.LedgerPath + ".reader");
        var runner = new Runtime.ReconcileRunner(
            h.Plex,
            Reader(Mylist(), videos),
            h.Shoko,
            h.Shoko,
            h.Shoko,
            ledger,
            new Storage.ReportWriter(h.ReportsPath),
            h.Settings,
            h.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Runtime.ReconcileRunner>.Instance);

        var result = await runner.RunAsync(apply: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal(Domain.SnapshotState.Unavailable, result.Snapshot);
        Assert.Equal("Shoko's videos could not be listed (InvalidOperationException)", result.Detail);
        Assert.True(File.Exists(result.ReportPath));
        Assert.Equal(0, h.Plex.Reads);
    }

    [Fact]
    public void UnrecognisedReleaseHasNoFid()
    {
        var video = Video(1, "/x.mkv", fid: null);
        Assert.Null(ShokoSnapshotReader.ToEntry(video.Object).AniDBFileId);
    }

    [Theory]
    [InlineData("AniDB", "anidb://0123456789abcdef0123456789abcdef+987654", "https://anidb.net/file/456789", 456789)]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/file/456789/", 456789)]
    [InlineData("AniDB", "anidb://hash+1", "http://www.anidb.net/file/456789", 456789)]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/file/456789?ref=shoko", 456789)]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/file/456789#section", 456789)]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/perl-bin/animedb.pl?show=file&fid=456789", 456789)]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/perl-bin/animedb.pl?fid=456789&show=file", 456789)]
    [InlineData("Backup+AniDB", "anidb://hash+1", "https://anidb.net/file/321", 321)]
    [InlineData("AniDB+Override", "anidb://hash+1", "https://anidb.net/file/321", 321)]
    [InlineData("ShokoRelay", "relay-1", "https://anidb.net/file/654", 654)]
    [InlineData("AniDB", "777", null, 777)]
    [InlineData("Backup+AniDB", "777", "", 777)]
    public void AniDbFileIdParsesShoko6ReleaseInfo(string provider, string? id, string? releaseUri, int expected) =>
        Assert.Equal(expected, ShokoSnapshotReader.AniDbFileId(Release(provider, id, releaseUri)));

    [Theory]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/anime/12345")]
    [InlineData("AniDB", "12345", "https://anidb.net/anime/12345")]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/episode/12345")]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/file/12345/extra")]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/file/0")]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/file/-5")]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net/perl-bin/animedb.pl?show=anime&fid=12345")]
    [InlineData("AniDB", "anidb://hash+1", "https://themoviedb.org/file/12345")]
    [InlineData("AniDB", "anidb://hash+1", "https://anidb.net.example.com/file/12345")]
    [InlineData("AniDB", "anidb://hash+1", null)]
    [InlineData("TMDB", "12345", null)]
    [InlineData("User", "12345", null)]
    public void AniDbFileIdRejectsNonFileAndNonAniDbReleases(string provider, string? id, string? releaseUri) =>
        Assert.Null(ShokoSnapshotReader.AniDbFileId(Release(provider, id, releaseUri)));

    [Fact]
    public void PathlessVideoFileIsSkippedWithoutThrowing()
    {
        var missingFolderFile = new Mock<IVideoFile>();
        missingFolderFile.SetupGet(f => f.Path).Throws(new NullReferenceException("ManagedFolder gone"));
        var validFile = new Mock<IVideoFile>();
        validFile.SetupGet(f => f.Path).Returns("/shoko/valid/ep1.mkv");

        var video = Video(1, "/ignored.mkv");
        video.SetupGet(v => v.Files).Returns([missingFolderFile.Object, validFile.Object]);

        var entry = ShokoSnapshotReader.ToEntry(video.Object);
        Assert.Equal(["/shoko/valid/ep1.mkv"], entry.AbsolutePaths);
    }

    [Fact]
    public void BlankReleaseGroupNormalizesToNull()
    {
        var group = new Mock<IReleaseGroup>();
        group.SetupGet(g => g.ShortName).Returns("  ");
        group.SetupGet(g => g.Name).Returns("");
        var release = new Mock<IReleaseInfo>();
        release.SetupGet(r => r.ProviderName).Returns("AniDB");
        release.SetupGet(r => r.ReleaseURI).Returns("https://anidb.net/file/123");
        release.SetupGet(r => r.Group).Returns(group.Object);
        var video = Video(1, "/shoko/a/e1.mkv");
        video.SetupGet(v => v.ReleaseInfo).Returns(release.Object);

        Assert.Null(ShokoSnapshotReader.ToEntry(video.Object).ReleaseGroup);
    }

    [Fact]
    public void GetVideoRereadsLiveAndIsNullWhenGone()
    {
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetVideoByID(1)).Returns(Video(1, "/shoko/a/e1.mkv", manual: true).Object);
        var reader = Reader(Mylist(), videos);
        Assert.True(reader.GetVideo(1)!.ManualLink);
        Assert.Null(reader.GetVideo(2));
    }

    // watch writer ----------------------------------------------------------------------------------------------
    private static (ShokoWatchWriter Writer, Mock<IUserDataService> Data, Mock<IUser> Admin) Writer(
        PlexReconcilerConfig config, TimeZoneInfo? serverZone = null)
    {
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetVideoByID(1)).Returns(Video(1, "/x.mkv").Object);
        var admin = new Mock<IUser>();
        admin.SetupGet(u => u.LocalID).Returns(2);
        admin.SetupGet(u => u.IsAdmin).Returns(true);
        var plain = new Mock<IUser>();
        plain.SetupGet(u => u.LocalID).Returns(1);
        var users = new Mock<IUserService>();
        users.Setup(u => u.GetUsers()).Returns([plain.Object, admin.Object]);
        users.Setup(u => u.GetUserByID(1)).Returns(plain.Object);
        users.Setup(u => u.GetUserByID(2)).Returns(admin.Object);
        var anidb = new Mock<IUser>();
        anidb.SetupGet(u => u.LocalID).Returns(3);
        anidb.SetupGet(u => u.IsAnidbUser).Returns(true);
        users.Setup(u => u.GetUserByID(3)).Returns(anidb.Object);
        var data = new Mock<IUserDataService>();
        return (new ShokoWatchWriter(videos.Object, data.Object, users.Object, new FakeSettings(config), serverZone), data, admin);
    }

    [Fact]
    public async Task WriteTruncatesToWholeSecondsUtcForTheFirstAdmin()
    {
        var (writer, data, admin) = Writer(_config);
        VideoUserDataUpdate? saved = null;
        data.Setup(d => d.SaveVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()))
            .Callback<IVideo, IUser, VideoUserDataUpdate, VideoUserDataSaveReason, bool>((_, user, update, _, _) =>
            {
                Assert.Same(admin.Object, user);
                saved = update;
            })
            .ReturnsAsync((IVideoUserData)null!);

        await writer.WriteWatchedAsync(1, new DateTimeOffset(2026, 2, 10, 20, 0, 0, 987, TimeSpan.FromHours(1)), TestContext.Current.CancellationToken);

        Assert.Equal(new DateTime(2026, 2, 10, 19, 0, 0, DateTimeKind.Utc), saved!.LastPlayedAt);
    }

    [Fact]
    public void ConfiguredUserOverridesTheAdminDefault()
    {
        _config.ShokoUserId = 1;
        var (writer, data, _) = Writer(_config);
        var plainData = new Mock<IVideoUserData>();
        plainData.SetupGet(d => d.PlaybackCount).Returns(3);
        data.Setup(d => d.GetVideoUserData(It.IsAny<IVideo>(), It.Is<IUser>(u => u.LocalID == 1))).Returns(plainData.Object);
        var stats = writer.ReadStats(1);
        Assert.Equal(3, stats.WatchedCount);
        Assert.True(stats.Watched);
    }

    [Fact]
    public void UnknownVideoIsAShokoException() =>
        Assert.Throws<ShokoException>(() => Writer(_config).Writer.ReadStats(99));

    // Shoko 6.0.0 hands out the last-played date as the server's wall clock, without a kind: 9 pm on a server nine
    // hours ahead of UTC is noon UTC.
    [Fact]
    public void ALastPlayedDateWithoutAKindIsReadAsTheServersLocalTime()
    {
        var tokyo = TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");
        var (writer, data, _) = Writer(_config, tokyo);
        var stored = new Mock<IVideoUserData>();
        stored.SetupGet(d => d.PlaybackCount).Returns(1);
        stored.SetupGet(d => d.LastPlayedAt).Returns(new DateTime(2026, 3, 1, 21, 0, 0, DateTimeKind.Unspecified));
        data.Setup(d => d.GetVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>())).Returns(stored.Object);

        var stats = writer.ReadStats(1);

        Assert.Equal(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), stats.LastWatchedAt);
    }

    // Shoko 6.0.1 hands it out as UTC, which is taken as it is whatever the server's zone.
    [Fact]
    public void ALastPlayedDateMarkedUtcIsReadAsItIs()
    {
        var tokyo = TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");
        var (writer, data, _) = Writer(_config, tokyo);
        var stored = new Mock<IVideoUserData>();
        stored.SetupGet(d => d.PlaybackCount).Returns(1);
        stored.SetupGet(d => d.LastPlayedAt).Returns(new DateTime(2026, 3, 1, 21, 0, 0, DateTimeKind.Utc));
        data.Setup(d => d.GetVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>())).Returns(stored.Object);

        Assert.Equal(new DateTimeOffset(2026, 3, 1, 21, 0, 0, TimeSpan.Zero), writer.ReadStats(1).LastWatchedAt);
    }

    [Fact]
    public async Task AWriteForAMappedUserGoesToThatUser()
    {
        _config.ShokoUserId = 1;
        var (writer, data, admin) = Writer(_config);
        IUser? savedFor = null;
        var ownWrite = false;
        data.Setup(d => d.SaveVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()))
            .Callback<IVideo, IUser, VideoUserDataUpdate, VideoUserDataSaveReason, bool>((_, user, _, _, _) =>
            {
                savedFor = user;
                ownWrite = writer.IsWriting(1);
            })
            .ReturnsAsync((IVideoUserData)null!);

        await writer.WriteWatchedAsync(1, Now, TestContext.Current.CancellationToken, shokoUserId: 2);

        Assert.Same(admin.Object, savedFor);
        Assert.True(ownWrite);
        Assert.False(writer.IsWriting(1));
    }

    [Theory]
    [InlineData(null, 2)] // the first admin, whom the owner syncs with when none is configured
    [InlineData(1, 1)] // the configured owner
    [InlineData(null, 3)] // Shoko's AniDB user
    [InlineData(null, 99)] // no such user
    public async Task AMappedWriteIsRefusedForTheOwnerOrTheAnidbUser(int? ownerSetting, int shokoUserId)
    {
        _config.ShokoUserId = ownerSetting;
        var (writer, data, _) = Writer(_config);

        await Assert.ThrowsAsync<ShokoException>(() =>
            writer.WriteWatchedAsync(1, Now, TestContext.Current.CancellationToken, shokoUserId));

        data.Verify(
            d => d.SaveVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()),
            Times.Never());
    }

    [Theory]
    [InlineData(null, true)] // asked for the first admin, whom the owner syncs with
    [InlineData(1, false)] // asked for the mapped user itself
    public async Task AFailedUserLookupForAMappedUserIsAShokoExceptionThatNamesOnlyTheType(int? ownerSetting, bool listing)
    {
        _config.ShokoUserId = ownerSetting;
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetVideoByID(1)).Returns(Video(1, "/x.mkv").Object);
        var users = Users(User(1, admin: true), User(2));
        var failure = new InvalidOperationException("boom at /secret/path");
        if (listing)
            users.Setup(u => u.GetUsers()).Throws(failure);
        else
            users.Setup(u => u.GetUserByID(2)).Throws(failure);
        var data = new Mock<IUserDataService>(MockBehavior.Strict);
        var writer = new ShokoWatchWriter(videos.Object, data.Object, users.Object, new FakeSettings(_config));

        var read = Assert.Throws<ShokoException>(() => writer.ReadStats(1, shokoUserId: 2));
        var write = await Assert.ThrowsAsync<ShokoException>(() =>
            writer.WriteWatchedAsync(1, Now, TestContext.Current.CancellationToken, shokoUserId: 2));

        Assert.All([read, write], ex => Assert.Equal("Shoko user 2 could not be looked up (InvalidOperationException)", ex.Message));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void AFailedUserLookupForTheOwnerIsPassedOnAsItIs(int? ownerSetting)
    {
        _config.ShokoUserId = ownerSetting;
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetVideoByID(1)).Returns(Video(1, "/x.mkv").Object);
        var users = new Mock<IUserService>();
        users.Setup(u => u.GetUsers()).Throws(new InvalidOperationException("boom"));
        users.Setup(u => u.GetUserByID(1)).Throws(new InvalidOperationException("boom"));
        var writer = new ShokoWatchWriter(videos.Object, new Mock<IUserDataService>().Object, users.Object, new FakeSettings(_config));

        Assert.Throws<InvalidOperationException>(() => writer.ReadStats(1));
    }

    [Fact]
    public void ReadStatsForAMappedUserReadsThatUsersRecord()
    {
        _config.ShokoUserId = 1;
        var (writer, data, admin) = Writer(_config);
        var stored = new Mock<IVideoUserData>();
        stored.SetupGet(d => d.PlaybackCount).Returns(4);
        data.Setup(d => d.GetVideoUserData(It.IsAny<IVideo>(), admin.Object)).Returns(stored.Object);

        Assert.Equal(4, writer.ReadStats(1, shokoUserId: 2).WatchedCount);
    }

    // user reader ------------------------------------------------------------------------------------------------
    private static Mock<IUser> User(int id, string name = "kid", bool admin = false, bool anidb = false)
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.LocalID).Returns(id);
        user.SetupGet(u => u.Username).Returns(name);
        user.SetupGet(u => u.IsAdmin).Returns(admin);
        user.SetupGet(u => u.IsAnidbUser).Returns(anidb);
        return user;
    }

    private static Mock<IUserService> Users(params Mock<IUser>[] all)
    {
        var users = new Mock<IUserService>();
        users.Setup(u => u.GetUsers()).Returns([.. all.Select(u => u.Object)]);
        foreach (var user in all)
            users.Setup(u => u.GetUserByID(user.Object.LocalID)).Returns(user.Object);
        return users;
    }

    private ShokoUserReader UserReader(Mock<IUserService> users, Mock<IUserDataService> data, TimeZoneInfo? serverZone = null) =>
        new(users.Object, data.Object, new FakeSettings(_config), serverZone);

    [Theory]
    [InlineData(7, true, 7)] // ShokoUserId when set, even when no such user exists
    [InlineData(null, true, 2)] // else the first admin
    [InlineData(null, false, 1)] // else the first user by id
    public void ListUsersNamesTheOwner(int? configured, bool hasAdmin, int owner)
    {
        _config.ShokoUserId = configured;
        var users = Users(User(3, "kid", admin: hasAdmin), User(2, "partner", admin: hasAdmin), User(1, "anidb", anidb: true));

        var list = UserReader(users, new Mock<IUserDataService>()).ListUsers();

        Assert.Equal(owner, list.OwnerId);
        Assert.Equal(
            [new ShokoUserInfo(1, "anidb", true), new ShokoUserInfo(2, "partner", false), new ShokoUserInfo(3, "kid", false)],
            list.Users);
    }

    [Fact]
    public void ListUsersNamesNoOwnerWithoutUsers()
    {
        var list = UserReader(Users(), new Mock<IUserDataService>()).ListUsers();

        Assert.Empty(list.Users);
        Assert.Null(list.OwnerId);
    }

    [Fact]
    public void AFailureListingUsersBecomesShokoException()
    {
        var users = new Mock<IUserService>();
        users.Setup(u => u.GetUsers()).Throws(new InvalidOperationException("boom at /secret/path"));

        var failure = Assert.Throws<ShokoException>(() => UserReader(users, new Mock<IUserDataService>()).ListUsers());

        Assert.Equal("Shoko's users could not be listed (InvalidOperationException)", failure.Message);
    }

    [Fact]
    public void ReadWatchesReadsThatUsersFilesAndEpisodes()
    {
        var tokyo = TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");
        var partner = User(2);
        var file = new Mock<IVideoUserData>();
        file.SetupGet(d => d.VideoID).Returns(5);
        file.SetupGet(d => d.PlaybackCount).Returns(1);
        file.SetupGet(d => d.LastPlayedAt).Returns(new DateTime(2026, 3, 1, 21, 0, 0, DateTimeKind.Unspecified));
        var data = new Mock<IUserDataService>();
        data.Setup(d => d.GetVideoUserDataForUser(partner.Object)).Returns([file.Object]);
        data.Setup(d => d.GetEpisodeUserDataForUser(partner.Object))
            .Returns([EpisodeData(50, true, new DateTime(2026, 3, 1, 22, 0, 0, DateTimeKind.Unspecified))]);

        var watches = UserReader(Users(partner), data, tokyo).ReadWatches(2);

        var (videoId, stats) = Assert.Single(watches.ByVideo);
        Assert.Equal(5, videoId);
        Assert.Equal(new ShokoUserStats(1, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero)), stats);
        Assert.Equal([new EpisodeWatch(50, new DateTimeOffset(2026, 3, 1, 13, 0, 0, TimeSpan.Zero))], watches.Episodes);
        data.Verify(d => d.GetVideoUserDataForUser(partner.Object), Times.Once());
        data.Verify(d => d.GetEpisodeUserDataForUser(partner.Object), Times.Once());
    }

    private static IEpisodeUserData EpisodeData(int? eid, bool watched, DateTime? lastPlayed)
    {
        var data = new Mock<IEpisodeUserData>();
        data.SetupGet(d => d.IsWatched).Returns(watched);
        data.SetupGet(d => d.LastPlayedAt).Returns(lastPlayed);
        if (eid is { } id)
        {
            var episode = new Mock<IShokoEpisode>();
            episode.SetupGet(e => e.AnidbEpisodeID).Returns(id);
            data.SetupGet(d => d.Episode).Returns(episode.Object);
        }

        return data.Object;
    }

    [Fact]
    public void AnEpisodeRecordCountsWhenShokoSaysWatchedOrItHasADate()
    {
        var data = new Mock<IUserDataService>();
        data.Setup(d => d.GetEpisodeUserDataForUser(It.IsAny<IUser>())).Returns(
        [
            EpisodeData(50, false, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)),
            EpisodeData(51, true, null),
            EpisodeData(52, false, null),
            EpisodeData(null, true, null),
            EpisodeData(null, false, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)),
        ]);

        var watches = UserReader(Users(User(2)), data).ReadWatches(2);

        Assert.Equal(
            [new EpisodeWatch(50, new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)), new EpisodeWatch(51, null)],
            watches.Episodes);
    }

    [Theory]
    [InlineData(2, false, ActionKind.Report, Reasons.NoPlayback)] // played before the episode's date
    [InlineData(8, false, ActionKind.SetFileWatched, Reasons.RewatchNewRelease)]
    [InlineData(8, true, ActionKind.Report, Reasons.NoPlayback)] // an undated watch still blocks R3
    public void ADatedEpisodeRecordWithoutAPlayCountIsTheCutoff(int playedOn, bool undatedFile, ActionKind kind, string reason)
    {
        static DateTime Day(int day) => new(2026, 3, day, 0, 0, 0, DateTimeKind.Utc);
        var old = new Mock<IVideoUserData>();
        old.SetupGet(d => d.VideoID).Returns(2);
        old.SetupGet(d => d.PlaybackCount).Returns(undatedFile ? 1 : 0);
        var data = new Mock<IUserDataService>();
        data.Setup(d => d.GetVideoUserDataForUser(It.IsAny<IUser>())).Returns([old.Object]);
        data.Setup(d => d.GetEpisodeUserDataForUser(It.IsAny<IUser>())).Returns([EpisodeData(50, false, Day(3))]);
        ShokoVideoEntry[] files =
        [
            Plans.Shoko(1, 100, [50], "/p/x.mkv", false, Day(1)),
            Plans.Shoko(2, 200, [50], "/p/old.mkv", false, Day(1)),
        ];

        var action = Assert.Single(MappedUserPlanner.Plan(
            new SyncUser(20, "partner", 2),
            [Plans.Item("a", "/p/x.mkv")],
            Plans.History(("a", [Day(playedOn)])),
            new PathMatcher(files, []),
            UserReader(Users(User(2)), data).ReadWatches(2),
            R2bPolicy.Record));

        Assert.Equal((kind, Rule.R3, reason), (action.Kind, action.Rule, action.Reason));
    }

    [Fact]
    public void ReadingTheWatchesOfAnUnknownUserIsAShokoException() =>
        Assert.Throws<ShokoException>(() => UserReader(Users(), new Mock<IUserDataService>()).ReadWatches(2));

    // Shoko's sequences are lazy: a failure can surface only while they are read.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailureWhileReadingWatchesBecomesShokoException(bool files)
    {
        var data = new Mock<IUserDataService>();
        if (files)
            data.Setup(d => d.GetVideoUserDataForUser(It.IsAny<IUser>())).Returns(Broken<IVideoUserData>());
        else
            data.Setup(d => d.GetEpisodeUserDataForUser(It.IsAny<IUser>())).Returns(Broken<IEpisodeUserData>());

        var failure = Assert.Throws<ShokoException>(() => UserReader(Users(User(2)), data).ReadWatches(2));

        Assert.Equal("Shoko's watch data could not be read (InvalidOperationException)", failure.Message);
    }

    private static IEnumerable<T> Broken<T>()
    {
        foreach (var none in Array.Empty<T>())
            yield return none;
        throw new InvalidOperationException("boom at /secret/path");
    }
}
