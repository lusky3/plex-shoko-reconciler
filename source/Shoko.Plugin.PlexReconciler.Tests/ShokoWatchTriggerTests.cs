using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.Video;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Acceptance criteria 1 to 19 of <c>specs/shoko-watch-trigger.md</c>, on a fake clock.</summary>
public sealed class ShokoWatchTriggerTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly FakeTimeProvider _time = new(Start);
    private readonly PlexReconcilerConfig _config = new() { EnableR1EventTrigger = true };
    private readonly FakeSettings _settings;
    private readonly FakeMyListCache _cache = new();
    private readonly FakeVideos _videos = new();
    private readonly CapturingLogger _log = new();
    private int _runs;
    private readonly ShokoWatchTrigger _trigger;

    public ShokoWatchTriggerTests()
    {
        _settings = new FakeSettings(_config);
        _trigger = new ShokoWatchTrigger(_settings, _videos, _cache, () => _runs++, _time, _log, TimeZoneInfo.Utc);
        _videos.Files[1] = new ShokoVideoEntry(1, 501, new EquatableArray<int>([11]), false, new EquatableArray<string>([]));
        _videos.Files[2] = new ShokoVideoEntry(2, null, new EquatableArray<int>([22]), true, new EquatableArray<string>([]));
    }

    private sealed class FakeMyListCache : IMyListCache
    {
        public int Reads { get; private set; }
        public List<MyListSnapshotEntry> Entries { get; } = [];
        public Exception? Throw { get; set; }
        public TaskCompletionSource? Gate { get; set; }

        public Task<MyListIndex> ReadCachedAsync(CancellationToken ct)
        {
            Reads++;
            if (Gate is { } gate)
                return gate.Task.ContinueWith(_ => new MyListIndex(Entries), TaskScheduler.Default);
            return Throw is { } failure ? throw failure : Task.FromResult(new MyListIndex(Entries));
        }
    }

    private sealed class FakeVideos : IShokoSnapshotReader
    {
        public Dictionary<int, ShokoVideoEntry> Files { get; } = [];
        public Task<ShokoSnapshot> ReadAsync(CancellationToken ct) => throw new InvalidOperationException("the trigger must not read a snapshot");
        public ShokoVideoEntry? GetVideo(int videoId) => Files.GetValueOrDefault(videoId);
    }

    private sealed class CapturingLogger : ILogger<ShokoWatchTrigger>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    private static VideoUserDataSavedEventArgs Saved(
        VideoUserDataSaveReason reason,
        DateTime? lastPlayed,
        int count,
        int videoId = 1,
        int userId = 7,
        bool anidbUser = true,
        bool watched = true,
        string? importSource = null)
    {
        var data = new Mock<IVideoUserData>();
        data.SetupGet(d => d.IsWatched).Returns(watched);
        data.SetupGet(d => d.LastPlayedAt).Returns(lastPlayed);
        data.SetupGet(d => d.PlaybackCount).Returns(count);
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(videoId);
        var user = new Mock<IUser>();
        user.SetupGet(u => u.LocalID).Returns(userId);
        user.SetupGet(u => u.IsAnidbUser).Returns(anidbUser);
        return new VideoUserDataSavedEventArgs(reason, user.Object, video.Object, data.Object, importSource);
    }

    private DateTime Now => Start.UtcDateTime;

    private void Raise(VideoUserDataSavedEventArgs e, Func<int, bool>? own = null) => _trigger.OnSaved(e, own ?? (_ => false));

    private static MyListSnapshotEntry Watched(int fid, int eid) => new(fid, eid, 1, Start, "Normal", true);

    private Task Pass() => _trigger.CheckDueAsync(Ct);

    private async Task Pass(TimeSpan after)
    {
        _time.Advance(after);
        await Pass();
    }

    // 1, 2 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task NothingHappensWhileTheSettingIsOffAndWhatWaitedIsDropped()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1));
        Assert.Equal(1, _trigger.Waiting);
        _config.EnableR1EventTrigger = false;

        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 2));
        _cache.Entries.Add(Watched(501, 11));
        await Pass(TimeSpan.FromMinutes(1));

        Assert.Equal(0, _trigger.Waiting);
        Assert.Equal(0, _cache.Reads);
        Assert.Equal(0, _runs);
        Assert.Null(_trigger.NextDueAt);
    }

    [Fact]
    public async Task TheHandlerNeverThrowsAndReadsNoMyList()
    {
        _settings.Throw = new InvalidOperationException("PathMap: secret-detail");
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1));
        _settings.Throw = null;

        var data = new Mock<IVideoUserData>();
        data.SetupGet(d => d.IsWatched).Throws(new InvalidOperationException("boom"));
        var user = new Mock<IUser>();
        user.SetupGet(u => u.IsAnidbUser).Returns(true);
        var broken = new VideoUserDataSavedEventArgs(VideoUserDataSaveReason.None, user.Object, new Mock<IVideo>().Object, data.Object, null!);
        var failure = Record.Exception(() => Raise(broken));
        Assert.Null(failure);

        Assert.Equal(0, _cache.Reads);
        await Pass();
        Assert.Equal(0, _cache.Reads);
    }

    // 3 to 5 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnotherShokoUserWaitsForNothing()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, anidbUser: false));
        Assert.Equal(0, _trigger.Waiting);
    }

    [Fact]
    public void ThePluginsOwnWriteWaitsForNothing()
    {
        Raise(Saved(VideoUserDataSaveReason.None, Now, 1, videoId: 5), own: id => id == 5);
        Assert.Equal(0, _trigger.Waiting);
    }

    [Fact]
    public void AnUnwatchedSaveStartsNothing()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 0, watched: false));
        Assert.Equal(0, _trigger.Waiting);
    }

    // 6 to 8 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASaveWithTheSameDateAndCountAsBeforeIsNotANewWatch()
    {
        var old = Now.AddDays(-30);
        Raise(Saved(VideoUserDataSaveReason.UserInteraction, old, 1));
        await Pass(TimeSpan.FromMinutes(2));
        _cache.Entries.Add(Watched(501, 11));
        await Pass(TimeSpan.FromMinutes(5));
        Assert.Equal(1, _runs);

        Raise(Saved(VideoUserDataSaveReason.PlaybackProgress, old, 1));
        Raise(Saved(VideoUserDataSaveReason.PlaybackPause, old, 1));

        Assert.Equal(0, _trigger.Waiting);
    }

    [Fact]
    public void ANewDateOrANewCountIsANewWatch()
    {
        Raise(Saved(VideoUserDataSaveReason.UserInteraction, Now.AddDays(-30), 1));
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 2));
        Assert.Equal(2, _trigger.Waiting);

        Raise(Saved(VideoUserDataSaveReason.PlaybackProgress, Now.AddDays(-30), 1));
        Assert.Equal(2, _trigger.Waiting);
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 2));
        Assert.Equal(2, _trigger.Waiting); // the same file: one entry
    }

    [Fact]
    public async Task ARewatchWithANewCountIsNewEvenWithTheSameDate()
    {
        var seen = Now.AddDays(-1);
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, seen, 1, videoId: 2));
        _cache.Entries.Add(Watched(777, 22));
        await Pass(TimeSpan.FromSeconds(15));
        Assert.Equal(0, _trigger.Waiting);

        Raise(Saved(VideoUserDataSaveReason.PlaybackProgress, seen, 2, videoId: 2));
        Assert.Equal(1, _trigger.Waiting);
    }

    [Theory]
    [InlineData(VideoUserDataSaveReason.PlaybackStart)]
    [InlineData(VideoUserDataSaveReason.PlaybackPause)]
    [InlineData(VideoUserDataSaveReason.PlaybackResume)]
    [InlineData(VideoUserDataSaveReason.PlaybackProgress)]
    public void AFirstSightByAPlaybackSaveCountsOnlyWhenTheDateIsAboutNow(VideoUserDataSaveReason reason)
    {
        Raise(Saved(reason, Now.AddDays(-30), 3));
        Assert.Equal(0, _trigger.Waiting);

        Raise(Saved(reason, Now.AddMinutes(-4), 3, videoId: 2));
        Assert.Equal(1, _trigger.Waiting);

        Raise(Saved(reason, Now.AddMinutes(-6), 3, videoId: 3));
        Raise(Saved(reason, null, 0, videoId: 4));
        Assert.Equal(1, _trigger.Waiting);
    }

    [Theory]
    [InlineData(VideoUserDataSaveReason.None)]
    [InlineData(VideoUserDataSaveReason.UserInteraction)]
    [InlineData(VideoUserDataSaveReason.PlaybackEnd)]
    public void AFirstSightBySomethingElseCountsWithAnOldDate(VideoUserDataSaveReason reason)
    {
        Raise(Saved(reason, Now.AddDays(-30), 3));
        Assert.Equal(1, _trigger.Waiting);
    }

    [Fact]
    public async Task TenProgressSavesOfAnOldWatchQueueNoRun()
    {
        var old = Now.AddDays(-30);
        Raise(Saved(VideoUserDataSaveReason.UserInteraction, old, 1));
        _cache.Entries.Add(Watched(501, 11));
        await Pass(TimeSpan.FromSeconds(15));
        Assert.Equal(1, _runs);

        for (var i = 0; i < 10; i++)
        {
            Raise(Saved(VideoUserDataSaveReason.PlaybackProgress, old, 1));
            await Pass(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(1, _runs);
        Assert.Equal(0, _trigger.Waiting);
    }

    // 9 to 16 ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AFileIsCheckedAtTheFiveTimesAndNotSooner()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1));
        Assert.Equal(Start.AddSeconds(15), _trigger.NextDueAt);

        await Pass(TimeSpan.FromSeconds(14));
        Assert.Equal(0, _cache.Reads);

        var expected = new[] { 15.0, 60, 300, 900, 3600 };
        foreach (var seconds in expected)
        {
            _time.SetUtcNow(Start.AddSeconds(seconds));
            await Pass();
        }

        Assert.Equal(5, _cache.Reads);
        Assert.Equal(0, _trigger.Waiting);
        Assert.Null(_trigger.NextDueAt);
    }

    [Fact]
    public async Task OneReadServesEveryFileDueInThePassAndOnlyTheCacheModeIsAsked()
    {
        for (var i = 1; i <= 2; i++)
            Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: i));

        await Pass(TimeSpan.FromSeconds(20));

        Assert.Equal(1, _cache.Reads);
    }

    [Fact]
    public async Task AFileIsWatchedByItsAniDbFileIdAndAManualLinkByItsEpisode()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 1));
        _cache.Entries.Add(Watched(999, 11)); // another file of the same episode: not file 1
        await Pass(TimeSpan.FromSeconds(15));
        Assert.Equal(0, _runs);
        Assert.Equal(1, _trigger.Waiting);

        _cache.Entries.Add(Watched(501, 11));
        await Pass(TimeSpan.FromSeconds(45));
        Assert.Equal(1, _runs);
        Assert.Equal(0, _trigger.Waiting);

        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 2));
        _cache.Entries.Clear();
        _cache.Entries.Add(Watched(777, 22));
        await Pass(TimeSpan.FromSeconds(15));
        Assert.Equal(2, _runs);
    }

    [Fact]
    public async Task ManyFilesResolvedInOnePassQueueOneRun()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 1));
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 2));
        _cache.Entries.Add(Watched(501, 11));
        _cache.Entries.Add(Watched(777, 22));

        await Pass(TimeSpan.FromSeconds(15));

        Assert.Equal(1, _runs);
        Assert.Equal(0, _trigger.Waiting);
    }

    [Fact]
    public async Task AfterTheLastCheckItGivesUpWithOneLogLineAndNoRun()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1));

        await Pass(TimeSpan.FromHours(2));
        await Pass(TimeSpan.FromHours(2));

        Assert.Equal(0, _runs);
        Assert.Equal(0, _trigger.Waiting);
        Assert.Single(_log.Lines, line => line.Level == LogLevel.Information);
    }

    [Fact]
    public async Task AFailingCacheReadIsNotWatchedYetAndDoesNotThrow()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1));
        _cache.Throw = new InvalidOperationException("boom");

        await Pass(TimeSpan.FromSeconds(15));

        Assert.Equal(1, _trigger.Waiting);
        Assert.Equal(0, _runs);
        Assert.Contains(_log.Lines, line => line.Level == LogLevel.Debug);
        _cache.Throw = null;
        _cache.Entries.Add(Watched(501, 11));
        await Pass(TimeSpan.FromMinutes(1));
        Assert.Equal(1, _runs);
    }

    [Fact]
    public async Task SavingAWaitingFileAgainKeepsItsClock()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1));
        _time.Advance(TimeSpan.FromSeconds(10));
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 2));

        Assert.Equal(1, _trigger.Waiting);
        Assert.Equal(Start.AddSeconds(15), _trigger.NextDueAt);
        await Pass();
    }

    // 17 to 19 --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ABurstOfImportsCostsNoReadAndOneRun()
    {
        for (var i = 0; i < 5000; i++)
        {
            Raise(Saved(VideoUserDataSaveReason.Import, Now.AddDays(-400), 1, videoId: 1000 + i, importSource: "AniDB"));
            _time.Advance(TimeSpan.FromMilliseconds(10));
        }

        Assert.Equal(0, _trigger.Waiting);
        await Pass();
        Assert.Equal(0, _runs);

        await Pass(TimeSpan.FromSeconds(16));

        Assert.Equal(1, _runs);
        Assert.Equal(0, _cache.Reads);
        await Pass(TimeSpan.FromMinutes(10));
        Assert.Equal(1, _runs);
    }

    [Fact]
    public void AnImportFromAnotherSourceIsSentToAniDbSoItWaitsLikeAnyWatch()
    {
        Raise(Saved(VideoUserDataSaveReason.Import, Now.AddDays(-400), 1, importSource: "Trakt"));

        Assert.Equal(1, _trigger.Waiting);
    }

    [Fact]
    public async Task AnEndlessImportBurstStillRunsWithinFiveMinutesOfTheFirst()
    {
        var first = Start;
        while (_time.GetUtcNow() - first < TimeSpan.FromMinutes(6))
        {
            Raise(Saved(VideoUserDataSaveReason.Import, Now, 1, videoId: 1000 + _runs, importSource: "AniDB"));
            _time.Advance(TimeSpan.FromSeconds(5));
            await Pass();
            if (_runs > 0)
                break;
        }

        Assert.Equal(1, _runs);
        Assert.True(_time.GetUtcNow() - first <= TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WhenTheWaitingLimitIsReachedOneRunIsQueuedInsteadOfLosingTheWatch()
    {
        for (var i = 0; i < ShokoWatchTrigger.MaxWaiting + 300; i++)
            Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 10_000 + i));

        Assert.Equal(ShokoWatchTrigger.MaxWaiting, _trigger.Waiting);
        await Pass(TimeSpan.FromMinutes(4));
        Assert.Equal(0, _runs);

        await Pass(TimeSpan.FromMinutes(1.5));

        Assert.Equal(1, _runs);
        await Pass(TimeSpan.FromMinutes(10));
        Assert.Equal(1, _runs);
    }

    [Fact]
    public void RememberedFilesAreBoundedAndTheOldestIsForgotten()
    {
        var old = Now.AddDays(-30);
        for (var i = 0; i < ShokoWatchTrigger.MaxRemembered + 50; i++)
            Raise(Saved(VideoUserDataSaveReason.PlaybackProgress, old, 1, videoId: 100_000 + i, watched: false));

        Assert.Equal(ShokoWatchTrigger.MaxRemembered, _trigger.Remembered);
    }

    [Fact]
    public void TwentyThousandSavesLeaveExactlyTheLimitAndTheLeastRecentlySavedPairGoesFirst()
    {
        var old = Now.AddDays(-30);
        void Save(int videoId, bool watched = false) =>
            Raise(Saved(VideoUserDataSaveReason.UserInteraction, old, 1, videoId: videoId, watched: watched));

        Save(1);
        for (var i = 1; i < ShokoWatchTrigger.MaxRemembered; i++)
            Save(100_000 + i);
        Assert.Equal(ShokoWatchTrigger.MaxRemembered, _trigger.Remembered);
        Save(1); // saved again recently, so it is now the newest
        Save(300_000); // one more pair: the oldest (100001) goes, not video 1

        Save(1, watched: true);
        Assert.Equal(0, _trigger.Waiting); // still remembered with the same date and count
        Save(100_001, watched: true);
        Assert.Equal(1, _trigger.Waiting); // forgotten: a first sight

        for (var i = 0; i < 20_000; i++)
            Save(400_000 + i);
        Assert.Equal(ShokoWatchTrigger.MaxRemembered, _trigger.Remembered);
    }

    [Fact]
    public async Task NoRunIsQueuedWhenTheSettingIsTurnedOffWhileTheMyListIsRead()
    {
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1));
        _cache.Gate = new TaskCompletionSource();
        _time.Advance(TimeSpan.FromSeconds(15));
        var pass = Pass();

        _config.EnableR1EventTrigger = false;
        Raise(Saved(VideoUserDataSaveReason.PlaybackEnd, Now, 1, videoId: 2));
        _cache.Entries.Add(Watched(501, 11));
        _cache.Gate.SetResult();
        await pass;

        Assert.Equal(0, _runs);
        Assert.Equal(0, _trigger.Waiting);
    }

    [Fact]
    public void TheSameInstantInDifferentKindsIsTheSameWatch()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC-5", TimeSpan.FromHours(-5), "UTC-5", "UTC-5");
        var trigger = new ShokoWatchTrigger(_settings, _videos, _cache, () => _runs++, _time, _log, zone);
        var utc = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var local = new DateTime(2026, 3, 1, 7, 0, 0, DateTimeKind.Unspecified);

        trigger.OnSaved(Saved(VideoUserDataSaveReason.PlaybackStart, utc, 1, watched: false), _ => false);
        trigger.OnSaved(Saved(VideoUserDataSaveReason.PlaybackProgress, local, 1), _ => false);

        Assert.Equal(0, trigger.Waiting);
    }

    [Fact]
    public async Task AForgottenFileCountsAsAFirstSightAgain()
    {
        var old = Now.AddDays(-30);
        Raise(Saved(VideoUserDataSaveReason.UserInteraction, old, 1, videoId: 2));
        _cache.Entries.Add(Watched(777, 22));
        await Pass(TimeSpan.FromSeconds(15));
        Assert.Equal(0, _trigger.Waiting);
        for (var i = 0; i < ShokoWatchTrigger.MaxRemembered + 5; i++)
            Raise(Saved(VideoUserDataSaveReason.PlaybackProgress, old, 1, videoId: 100_000 + i, watched: false));

        // Forgotten: a first sight, and a save that is not a playback save counts with an old date.
        Raise(Saved(VideoUserDataSaveReason.UserInteraction, old, 1, videoId: 2));
        Assert.Equal(1, _trigger.Waiting);
    }
}

public sealed class ShokoWatchTriggerLoopTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ItSleepsUntilTheNextDueTimeButNeverLongerThanATick()
    {
        Assert.Equal(ShokoWatchTriggerLoop.Tick, ShokoWatchTriggerLoop.DelayFor(null, Now));
        Assert.Equal(ShokoWatchTriggerLoop.Tick, ShokoWatchTriggerLoop.DelayFor(Now.AddHours(1), Now));
        Assert.Equal(TimeSpan.FromSeconds(2), ShokoWatchTriggerLoop.DelayFor(Now.AddSeconds(2), Now));
        Assert.True(ShokoWatchTriggerLoop.DelayFor(Now.AddSeconds(-30), Now) > TimeSpan.Zero);
    }
}
