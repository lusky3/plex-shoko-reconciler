using Moq;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ShokoPositionTests
{
    /// <summary>Watch data as Shoko 6.0.1 hands it out, which the 6.0.0 interface does not fully describe.</summary>
    private sealed class DataWithDuration : IVideoUserData
    {
        public TimeSpan? ProgressDuration { get; init; }
        public TimeSpan ProgressPosition { get; init; }
        public int UserID => 2;
        public DateTime LastUpdatedAt { get; init; }
        public IUser User => null!;
        public int VideoID => 1;
        public int PlaybackCount => 0;
        public DateTime? LastPlayedAt => null;
        public IVideo? Video => null;
        public int? LastVideoStreamIndex => null;
        public int? LastAudioStreamIndex => null;
        public int? LastSubtitleStreamIndex => null;
        public IReadOnlyList<string> UserTags => [];
    }

    private static readonly TimeZoneInfo Tokyo =
        TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");

    private readonly PlexReconcilerConfig _config = new();
    private readonly Mock<IVideoService> _videos = new();
    private readonly Mock<IUserDataService> _data = new();
    private readonly Mock<IUserService> _users = new();
    private readonly IUser _plain = User(1);
    private readonly IUser _admin = User(2, admin: true);
    private readonly ShokoPositions _positions;

    public ShokoPositionTests()
    {
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(1);
        _videos.Setup(v => v.GetVideoByID(1)).Returns(video.Object);
        var anidb = User(3, anidb: true);
        _users.Setup(u => u.GetUsers()).Returns([_plain, _admin, anidb]);
        _users.Setup(u => u.GetUserByID(1)).Returns(_plain);
        _users.Setup(u => u.GetUserByID(2)).Returns(_admin);
        _users.Setup(u => u.GetUserByID(3)).Returns(anidb);
        _positions = new ShokoPositions(_videos.Object, _data.Object, _users.Object, new FakeSettings(_config), Tokyo);
    }

    private static IUser User(int id, bool admin = false, bool anidb = false)
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.LocalID).Returns(id);
        user.SetupGet(u => u.IsAdmin).Returns(admin);
        user.SetupGet(u => u.IsAnidbUser).Returns(anidb);
        return user.Object;
    }

    private static Mock<IVideoUserData> Data(int videoId, int seconds, DateTime updated = default, bool watched = false)
    {
        var data = new Mock<IVideoUserData>();
        data.SetupGet(d => d.VideoID).Returns(videoId);
        data.SetupGet(d => d.ProgressPosition).Returns(TimeSpan.FromSeconds(seconds));
        data.SetupGet(d => d.LastUpdatedAt).Returns(updated);
        data.SetupGet(d => d.IsWatched).Returns(watched);
        return data;
    }

    private void Holds(IVideoUserData? data) =>
        _data.Setup(d => d.GetVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>())).Returns(data!);

    private void Saves(Func<IUser, VideoUserDataUpdate, VideoUserDataSaveReason, IVideoUserData> save) =>
        _data.Setup(d => d.SaveVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()))
            .Returns<IVideo, IUser, VideoUserDataUpdate, VideoUserDataSaveReason, bool>((_, user, update, reason, _) =>
                Task.FromResult(save(user, update, reason)));

    private void NothingWasSaved() => _data.Verify(
        d => d.SaveVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()),
        Times.Never());

    [Fact]
    public async Task SavingAPositionSetsNothingElse()
    {
        VideoUserDataUpdate? saved = null;
        VideoUserDataSaveReason? savedReason = null;
        IUser? savedFor = null;
        Saves((user, update, reason) =>
        {
            (savedFor, saved, savedReason) = (user, update, reason);
            return Data(1, 720).Object;
        });

        await _positions.ForOwner().SaveAsync(1, 720000);

        Assert.Same(_admin, savedFor);
        Assert.Equal(VideoUserDataSaveReason.PlaybackProgress, savedReason);
        Assert.True(saved!.HasProgressPosition);
        Assert.Equal(TimeSpan.FromMinutes(12), saved.ProgressPosition);
        Assert.False(saved.HasLastPlayedAt);
        Assert.Null(saved.PlaybackCount);
        Assert.Null(saved.LastUpdatedAt);
        Assert.Null(saved.UserTags);
        Assert.False(saved.HasLastVideoStreamIndex);
        Assert.False(saved.HasLastAudioStreamIndex);
        Assert.False(saved.HasLastSubtitleStreamIndex);
    }

    private void FileLasts(TimeSpan duration)
    {
        var media = new Mock<global::Shoko.Abstractions.Video.Media.IMediaInfo>();
        media.SetupGet(m => m.Duration).Returns(duration);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(1);
        video.SetupGet(v => v.MediaInfo).Returns(media.Object);
        _videos.Setup(v => v.GetVideoByID(1)).Returns(video.Object);
    }

    // Shoko shortens a position that is longer than the file.
    [Fact]
    public async Task SaveAnswersWithWhatShokoHolds()
    {
        FileLasts(TimeSpan.FromSeconds(1400));
        Saves((_, _, _) => Data(1, 1400).Object);

        Assert.Equal(1_400_000, (await _positions.ForOwner().SaveAsync(1, 9_000_000)).PositionMs);
    }

    // Shoko can hand out its cached object, which another player's save right after ours changes.
    [Theory]
    [InlineData(720, true)]
    [InlineData(900, false)]
    public async Task ATimeThatBelongsToAnotherSaveIsNotAnswered(int seconds, bool ours)
    {
        Saves((_, _, _) => Data(1, seconds, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc)).Object);

        var saved = await _positions.ForOwner().SaveAsync(1, 720_000);

        Assert.Equal(720_000, saved.PositionMs);
        Assert.Equal(ours ? new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero) : null, saved.LastUpdatedAt);
    }

    [Fact]
    public async Task ASaveIsMarkedAsOwnOnlyWhileItRunsAndOnlyForItsUser()
    {
        var during = new List<bool>();
        Saves((_, _, _) =>
        {
            during.AddRange([_positions.IsWriting(1, 2, 720_000), _positions.IsWriting(1, 1, 720_000), _positions.IsWriting(9, 2, 720_000)]);
            return Data(1, 720).Object;
        });

        await _positions.ForOwner().SaveAsync(1, 720000);

        Assert.Equal([true, false, false], during);
        Assert.False(_positions.IsWriting(1, 2, 720_000));
    }

    // Shoko raises its event with the position it kept, which is never longer than the file.
    [Theory]
    [InlineData(20, 20)]
    [InlineData(30, 24)]
    public async Task ASaveIsOwnOnlyWithThePositionShokoKeeps(int written, int kept)
    {
        FileLasts(TimeSpan.FromMinutes(24));
        var own = new List<int>();
        Saves((_, _, _) =>
        {
            own.AddRange(Enumerable.Range(1, 40).Where(minutes => _positions.IsWriting(1, 2, minutes * 60_000)));
            return Data(1, kept * 60).Object;
        });

        await _positions.ForOwner().SaveAsync(1, written * 60_000);

        Assert.Equal([kept], own);
    }

    [Fact]
    public async Task AFailedSaveIsAShokoExceptionAndNoLongerMarkedAsOwn()
    {
        Saves((_, _, _) => throw new InvalidOperationException("boom at /secret/path"));

        var ex = await Assert.ThrowsAsync<ShokoException>(() => _positions.ForOwner().SaveAsync(1, 720000));

        Assert.Equal("saving the position failed (InvalidOperationException)", ex.Message);
        Assert.False(_positions.IsWriting(1, 2, 720_000));
    }

    [Fact]
    public void AFileWithoutUserDataHasNoPosition()
    {
        Holds(null);

        Assert.Equal(new ShokoPosition(0, null, false, false), _positions.ForOwner().Read(1));
    }

    [Fact]
    public void APositionIsReadWithItsWatchedState()
    {
        Holds(Data(1, 600, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), watched: true).Object);

        Assert.Equal(
            new ShokoPosition(600_000, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), true, false),
            _positions.ForOwner().Read(1));
    }

    [Theory]
    [InlineData(1440, true)]
    [InlineData(null, false)]
    public void APositionWithItsOwnDurationIsRecognised(int? seconds, bool ownTimeline)
    {
        Holds(new DataWithDuration { ProgressDuration = seconds is { } s ? TimeSpan.FromSeconds(s) : null });

        Assert.Equal(ownTimeline, _positions.ForOwner().Read(1).OwnTimeline);
    }

    // Shoko 6.0.0 hands out the server's wall clock without a kind, 6.0.1 hands out UTC.
    [Theory]
    [InlineData(21, DateTimeKind.Unspecified)]
    [InlineData(12, DateTimeKind.Utc)]
    public void LastUpdatedIsReadByItsKind(int hour, DateTimeKind kind)
    {
        Holds(Data(1, 600, new DateTime(2026, 3, 1, hour, 0, 0, kind)).Object);

        Assert.Equal(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), _positions.ForOwner().Read(1).LastUpdatedAt);
    }

    [Fact]
    public void AllPositionsAreTheOwnersByVideo()
    {
        _config.ShokoUserId = 1;
        _data.Setup(d => d.GetVideoUserDataForUser(_plain)).Returns([Data(1, 600).Object, Data(4, 0, watched: true).Object]);

        var all = _positions.ForOwner().ReadAll();

        Assert.Equal([1, 4], all.Keys.Order());
        Assert.Equal(600_000, all[1].PositionMs);
        Assert.True(all[4].Watched);
    }

    [Theory]
    [InlineData(null, 2)] // the first admin
    [InlineData(1, 1)] // the configured user
    [InlineData(3, 3)] // Shoko's AniDB user may be the owner's
    public void TheOwnerIsTheConfiguredUserElseTheFirstAdmin(int? configured, int expected)
    {
        _config.ShokoUserId = configured;

        Assert.Equal(expected, _positions.ForOwner().UserId);
    }

    [Fact]
    public async Task TheOwnerStaysTheSameWhenTheSettingChanges()
    {
        var used = new List<IUser>();
        _data.Setup(d => d.GetVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>())).Callback<IVideo, IUser>((_, user) => used.Add(user));
        _data.Setup(d => d.GetVideoUserDataForUser(It.IsAny<IUser>())).Callback<IUser>(used.Add).Returns([]);
        Saves((user, _, _) =>
        {
            used.Add(user);
            return Data(1, 720).Object;
        });
        var owner = _positions.ForOwner();
        _config.ShokoUserId = 1;

        owner.ReadAll();
        owner.Read(1);
        await owner.SaveAsync(1, 720000);

        Assert.Equal([_admin, _admin, _admin], used);
        Assert.Equal((2, 1), (owner.UserId, _positions.ForOwner().UserId));
    }

    [Fact]
    public async Task AnOwnerWhoIsGoneIsNotReplacedByAnother()
    {
        var owner = _positions.ForOwner();
        _users.Setup(u => u.GetUserByID(2)).Returns((IUser?)null);

        Assert.Throws<ShokoException>(() => owner.ReadAll());
        Assert.Throws<ShokoException>(() => owner.Read(1));
        await Assert.ThrowsAsync<ShokoException>(() => owner.SaveAsync(1, 720000));
        NothingWasSaved();
    }

    [Fact]
    public async Task AMappedUsersPositionIsReadAndSavedForThatUser()
    {
        _config.ShokoUserId = 2;
        IUser? readFor = null;
        IUser? savedFor = null;
        _data.Setup(d => d.GetVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>()))
            .Callback<IVideo, IUser>((_, user) => readFor = user);
        Saves((user, _, _) =>
        {
            savedFor = user;
            return Data(1, 720).Object;
        });

        _positions.Read(1, shokoUserId: 1);
        await _positions.SaveAsync(1, 720000, shokoUserId: 1);

        Assert.Same(_plain, readFor);
        Assert.Same(_plain, savedFor);
    }

    [Theory]
    [InlineData(null, 2)] // the first admin, whom the owner syncs with when none is configured
    [InlineData(1, 1)] // the configured owner
    [InlineData(null, 3)] // Shoko's AniDB user
    [InlineData(null, 99)] // no such user
    public async Task AMappedUserCannotBeTheOwnersOrTheAniDbUser(int? ownerSetting, int shokoUserId)
    {
        _config.ShokoUserId = ownerSetting;

        Assert.Throws<ShokoException>(() => _positions.Read(1, shokoUserId));
        await Assert.ThrowsAsync<ShokoException>(() => _positions.SaveAsync(1, 720000, shokoUserId));
        NothingWasSaved();
    }

    [Fact]
    public async Task EveryFailureIsAShokoExceptionThatNamesOnlyTheType()
    {
        var failure = new InvalidOperationException("boom at /secret/path");
        var owner = _positions.ForOwner();
        _users.Setup(u => u.GetUsers()).Throws(failure);
        _users.Setup(u => u.GetUserByID(It.IsAny<int>())).Throws(failure);
        _videos.Setup(v => v.GetAllVideoFiles()).Throws(failure);
        _videos.Setup(v => v.GetVideoByID(8)).Throws(failure);

        ShokoException[] all =
        [
            Assert.Throws<ShokoException>(() => _positions.ForOwner()),
            Assert.Throws<ShokoException>(() => owner.ReadAll()),
            Assert.Throws<ShokoException>(() => owner.Read(1)),
            await Assert.ThrowsAsync<ShokoException>(() => owner.SaveAsync(1, 720000)),
            Assert.Throws<ShokoException>(() => _positions.FileAtPath("/a.mkv")),
            Assert.Throws<ShokoException>(() => _positions.GetFile(8)),
        ];

        Assert.All(all, ex =>
        {
            Assert.Contains("(InvalidOperationException)", ex.Message);
            Assert.DoesNotContain("secret", ex.Message);
        });
        NothingWasSaved();
    }

    [Fact]
    public void AFileIsGivenWithEachOfItsPaths()
    {
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(7);
        var places = new[] { "/a.mkv", "/copy/a.mkv" }.Select(path =>
        {
            var place = new Mock<IVideoFile>();
            place.SetupGet(p => p.Path).Returns(path);
            return place.Object;
        }).ToList();
        // Shoko throws for a place whose managed folder is gone.
        var orphan = new Mock<IVideoFile>();
        orphan.SetupGet(p => p.Path).Throws(new NullReferenceException());
        video.SetupGet(v => v.Files).Returns([.. places, orphan.Object]);
        _videos.Setup(v => v.GetVideoByID(7)).Returns(video.Object);

        var file = _positions.GetFile(7)!;

        Assert.Equal(7, file.VideoId);
        Assert.Equal(["/a.mkv", "/copy/a.mkv"], file.AbsolutePaths);
        Assert.Null(_positions.GetFile(99));
    }

    [Theory]
    [InlineData(null, 2)] // the first admin
    [InlineData(1, 1)]
    public void OnlyTheOwnersUserIsTheOwner(int? configured, int expected)
    {
        _config.ShokoUserId = configured;

        Assert.Equal([expected], new[] { 1, 2, 3 }.Where(_positions.IsOwner));
    }

    [Theory]
    [InlineData(new[] { 7 }, 7)]
    [InlineData(new[] { 7, 7 }, 7)]
    [InlineData(new[] { 7, 8 }, null)]
    [InlineData(new int[0], null)]
    public void TwoVideosAtOnePathGiveNoFile(int[] videoIds, int? expected)
    {
        _videos.Setup(v => v.GetAllVideoFiles()).Returns([.. videoIds.Select(id => Place(id, "/a.mkv")), Place(9, "/b.mkv")]);

        Assert.Equal(expected, _positions.FileAtPath("/a.mkv"));
    }

    private static IVideoFile Place(int videoId, string path)
    {
        var file = new Mock<IVideoFile>();
        file.SetupGet(f => f.VideoID).Returns(videoId);
        file.SetupGet(f => f.Path).Returns(path);
        return file.Object;
    }

    // The path is one that Plex named, so it is compared as a run does.
    [Theory]
    [InlineData("C:\\anime\\e1.mkv", "C:/anime/e1.mkv")]
    [InlineData("/anime/Cafe\u0301.mkv", "/anime/Caf\u00e9.mkv")]
    public void AFileIsFoundHoweverItsPathIsWritten(string shoko, string asked)
    {
        // Shoko throws for a place whose managed folder is gone.
        var orphan = new Mock<IVideoFile>();
        orphan.SetupGet(p => p.Path).Throws(new NullReferenceException());
        _videos.Setup(v => v.GetAllVideoFiles()).Returns([orphan.Object, Place(7, shoko)]);

        Assert.Equal(7, _positions.FileAtPath(asked));
    }
}
