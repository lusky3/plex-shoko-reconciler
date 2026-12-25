using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// A position on its way to a copy without a run (specs/resume-position.md, T-2 to T-6 and B): from the plugin's event
/// handler or a webhook's request through the queue, the loop and the real position sync. Every item is 24 minutes long.
/// </summary>
public sealed class PositionLoopTests : IDisposable
{
    private const string Server = "http://plex:32400";
    private const long Minute = 60_000;
    private static readonly PositionScope Scope = new(Server, 1);

    /// <summary>
    /// One user's data for one file, as Shoko 6.0.1 hands it out: 6.0.0 has no <c>ProgressDuration</c>. A later save
    /// changes the object that was handed out, as in Shoko.
    /// </summary>
    private sealed record Data(int UserID, int VideoID, TimeSpan ProgressPosition, DateTime LastUpdatedAt, bool IsWatched = false, TimeSpan? ProgressDuration = null) : IVideoUserData
    {
        public TimeSpan ProgressPosition { get; set; } = ProgressPosition;
        public DateTime LastUpdatedAt { get; set; } = LastUpdatedAt;
        public TimeSpan? ProgressDuration { get; set; } = ProgressDuration;
        public IUser User => null!;
        public int PlaybackCount => IsWatched ? 1 : 0;
        public DateTime? LastPlayedAt => IsWatched ? LastUpdatedAt : null;
        public IVideo? Video => null;
        public int? LastVideoStreamIndex => null;
        public int? LastAudioStreamIndex => null;
        public int? LastSubtitleStreamIndex => null;
        public IReadOnlyList<string> UserTags => [];
    }

    private readonly RunnerHarness _h;
    private readonly Dictionary<int, Data> _data = [];
    private readonly List<(int FileId, long Ms)> _ownSaves = [];

    /// <summary>What Shoko has for user 2, whom <see cref="PairPartner"/> pairs, and the plugin's saves for that user.</summary>
    private readonly Dictionary<int, Data> _partnerData = [];
    private readonly List<(int FileId, long Ms)> _partnerSaves = [];
    private readonly CapturingLogger<PositionLoop> _log = new();
    private readonly ShokoPositions _shoko;
    private readonly PositionQueue _queue;
    private readonly ReconcileWorker _worker;
    private readonly PositionLoop _loop;

    /// <summary>Runs before a save of the plugin returns.</summary>
    private Action? _duringOwnSave;

    /// <summary>Runs after each read of one user's data for one file.</summary>
    private Action<int>? _onShokoRead;

    /// <summary>How often the libraries were listed.</summary>
    private int _listings;

    public PositionLoopTests()
    {
        ShokoPositions? positions = null;
        _h = new RunnerHarness(settings => positions = new ShokoPositions(Videos(), UserData(), Users(), settings, TimeZoneInfo.Utc));
        _shoko = positions!;
        _h.Config.SyncResumePositions = true;
        _h.Config.PlexUrl = Server;
        _h.Config.PlexToken = "secret-token";
        _h.Config.ShokoUserId = 1;
        _h.Positions.HasPlay = (_, _) => false;
        _h.Plex.OnSections = () => _listings++;
        _queue = new PositionQueue(_h.Clock);
        _worker = Worker(null);
        _loop = Loop(_worker, _queue);
    }

    public void Dispose()
    {
        _loop.Dispose();
        _worker.Dispose();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ReconcileWorker Worker(ISystemService? system) =>
        new(_h.Runner, _h.Settings, NullLogger<ReconcileWorker>.Instance, _h.Plex, _h.Clock, system);

    private PositionLoop Loop(ReconcileWorker worker, PositionQueue queue) => new(queue, worker, _h.PositionSync, _h.Clock, _log);

    private IVideoService Videos()
    {
        var videos = new Mock<IVideoService>();
        videos.Setup(v => v.GetVideoByID(It.IsAny<int>())).Returns((int id) => _h.Shoko.Files.GetValueOrDefault(id) is { } file ? Video(file) : null);
        videos.Setup(v => v.GetAllVideoFiles()).Returns(() =>
            [.. _h.Shoko.Files.Values.SelectMany(file => file.AbsolutePaths.Select(path => Place(file.VideoId, path)))]);
        return videos.Object;
    }

    private static IVideo Video(ShokoVideoEntry file)
    {
        var video = new Mock<IVideo>();
        video.SetupGet(v => v.LocalID).Returns(file.VideoId);
        video.SetupGet(v => v.Files).Returns([.. file.AbsolutePaths.Select(path => Place(file.VideoId, path))]);
        return video.Object;
    }

    private static IVideoFile Place(int videoId, string path)
    {
        var place = new Mock<IVideoFile>();
        place.SetupGet(p => p.VideoID).Returns(videoId);
        place.SetupGet(p => p.Path).Returns(path);
        return place.Object;
    }

    private static IUser User(int id)
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.LocalID).Returns(id);
        return user.Object;
    }

    private static IUserService Users()
    {
        var users = new Mock<IUserService>();
        users.Setup(u => u.GetUserByID(1)).Returns(User(1));
        users.Setup(u => u.GetUserByID(2)).Returns(User(2));
        return users.Object;
    }

    private IUserDataService UserData()
    {
        var service = new Mock<IUserDataService>();
        service.Setup(s => s.GetVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>()))
            .Returns((IVideo video, IUser user) =>
            {
                _onShokoRead?.Invoke(user.LocalID);
                return DataOf(user.LocalID).GetValueOrDefault(video.LocalID)!;
            });
        service.Setup(s => s.GetVideoUserDataForUser(It.IsAny<IUser>())).Returns(() => [.. _data.Values]);
        service.Setup(s => s.SaveVideoUserData(It.IsAny<IVideo>(), It.IsAny<IUser>(), It.IsAny<VideoUserDataUpdate>(), It.IsAny<VideoUserDataSaveReason>(), It.IsAny<bool>()))
            .Returns((IVideo video, IUser user, VideoUserDataUpdate update, VideoUserDataSaveReason _, bool _) =>
            {
                var ms = (long)update.ProgressPosition!.Value.TotalMilliseconds;
                (user.LocalID == 1 ? _ownSaves : _partnerSaves).Add((video.LocalID, ms));
                var saved = SaveMs(video.LocalID, ms, user: user.LocalID);
                _duringOwnSave?.Invoke();
                return Task.FromResult<IVideoUserData>(saved);
            });
        return service.Object;
    }

    private Dictionary<int, Data> DataOf(int user) => user == 1 ? _data : _partnerData;

    /// <summary>Item <c>rk{n}</c> with Shoko file n. A position of 0 minutes is none; the times are hours before now.</summary>
    private void Add(int n, double plex = 0, double? viewed = null, double shoko = 0, double updated = 5)
    {
        _h.Shoko.MyList.Add(Ml(1000 + n, 50 + n));
        _h.AddFile(n, 1000 + n, 50 + n, $"/shoko/a/e{n}.mkv");
        _h.Plex.Items.Add(new PlexItem(
            $"rk{n}", 4, new[] { $"/plex/a/e{n}.mkv" }, 0, viewed is { } h ? Now.AddHours(-h) : null, $"Secret title {n}",
            ViewOffsetMs: Ms(plex), DurationMs: 24 * Minute));
        if (shoko > 0)
            _data[n] = new Data(1, n, TimeSpan.FromMinutes(shoko), Now.AddHours(-updated).UtcDateTime);
    }

    private static long Ms(double minutes) => (long)(minutes * Minute);

    private void Change(int n, Func<PlexItem, PlexItem> change)
    {
        var index = _h.Plex.Items.FindIndex(item => item.RatingKey == $"rk{n}");
        _h.Plex.Items[index] = change(_h.Plex.Items[index]);
    }

    /// <summary>A save of a player: Shoko raises its event inside it, as for the plugin's own.</summary>
    private Data Save(int n, double minutes) => SaveMs(n, Ms(minutes));

    private Data SaveMs(int n, long ms, TimeSpan? duration = null, int user = 1)
    {
        if (!DataOf(user).TryGetValue(n, out var saved))
            saved = DataOf(user)[n] = new Data(user, n, default, default);
        (saved.ProgressPosition, saved.LastUpdatedAt, saved.ProgressDuration) = (TimeSpan.FromMilliseconds(ms), _h.Clock.Now.UtcDateTime, duration);
        Plugin.OnPositionSaved(
            new VideoUserDataSavedEventArgs(VideoUserDataSaveReason.PlaybackProgress, User(user), Video(_h.Shoko.Files[n]), saved, null!),
            _h.Settings, _shoko, _h.Seen, _loop, _h.Clock, null);
        return saved;
    }

    /// <summary>Runs the request that is due first. The clock moves on to its time.</summary>
    private Task Next()
    {
        Assert.NotNull(_queue.NextDueAt);
        return _loop.RunNextAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private void AssertNothingCopied()
    {
        Assert.Empty(_h.Positions.PlexWrites);
        Assert.Empty(_ownSaves);
        Assert.Empty(_partnerSaves);
    }

    // ---- copying -------------------------------------------------------------------------------------------

    [Fact]
    public async Task AShokoStopReachesPlexWithoutARun()
    {
        Add(1);
        _h.Shoko.ThrowOnRead = new InvalidOperationException("the MyList was read");
        var status = _worker.Status;

        Save(1, 10);
        await Next();

        Assert.Equal([("rk1", Ms(10))], _h.Positions.PlexWrites);
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), _h.PositionStore.Get("rk1", Scope)?.StoredFor(1));
        Assert.Empty(_h.Plex.HistoryReads);
        Assert.Empty(_h.LedgerRows());
        Assert.False(Directory.Exists(_h.ReportsPath) && Directory.EnumerateFileSystemEntries(_h.ReportsPath).Any());
        Assert.Same(status, _worker.Status);
        Assert.Null(_queue.NextDueAt);
        Assert.DoesNotContain(_log.Entries, entry => entry.Level > LogLevel.Debug);
    }

    [Fact]
    public async Task TheOwnersRequestSaysWhatBecameOfIt()
    {
        Add(1);
        Save(1, 10);

        var outcome = await _h.PositionSync.SyncOneAsync(new PositionRequest(null, 1, null, null, Now, Now), Ct);
        var again = await _h.PositionSync.SyncOneAsync(new PositionRequest(null, 1, null, null, Now, Now), Ct);

        Assert.Equal((Status.Applied, Rule.R5, "rk1", 1), (outcome!.Status, outcome.Action.Rule, outcome.Action.RatingKey, outcome.Action.FileId));
        Assert.Null(again);
    }

    [Fact]
    public async Task TheLastPositionOfAPlaybackIsCopied()
    {
        Add(1);
        for (var second = 0; second <= 300; second += 5)
        {
            var at = Now.AddSeconds(second);
            _h.Clock.Now = at > _h.Clock.Now ? at : _h.Clock.Now;
            SaveMs(1, Ms(5) + (second * 1000));
            while (_queue.NextDueAt <= _h.Clock.Now)
                await Next();
        }
        while (_queue.NextDueAt is not null)
            await Next();

        Assert.InRange(_h.Positions.PlexWrites.Count, 5, 7);
        Assert.Equal(("rk1", Ms(10)), _h.Positions.PlexWrites[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShokoWinsOnlyWithAChangeThePluginSaw(bool seen)
    {
        Add(1, plex: 5, viewed: 3, shoko: 8);
        if (seen)
            Save(1, 8);
        _h.Clock.Now += TimeSpan.FromMinutes(1);

        Save(1, 10);
        await Next();

        Assert.Equal(seen ? [("rk1", Ms(10))] : [], _h.Positions.PlexWrites);
        Assert.Equal(seen ? 0 : 1, _h.PositionStore.Conflicts(Scope));
    }

    [Fact]
    public async Task OurOwnSavesAndWritesStartNothing()
    {
        Add(1, plex: 10, viewed: 1, shoko: 5, updated: 3);
        _loop.Enqueue(1);

        await Next();
        Assert.Equal([(1, Ms(10))], _ownSaves);
        Assert.Null(_queue.NextDueAt);

        _h.Clock.Now += TimeSpan.FromMinutes(10);
        Save(1, 12);
        await Next();
        Assert.Equal([("rk1", Ms(12))], _h.Positions.PlexWrites);
        Assert.Null(_queue.NextDueAt);
        Assert.Single(_ownSaves);
    }

    [Fact]
    public async Task AnotherPlayersSaveDuringOursIsNotOurs()
    {
        Add(1, plex: 10, viewed: 1, shoko: 5, updated: 3);
        _duringOwnSave = () => Save(1, 12);
        _loop.Enqueue(1);

        await Next();

        Assert.Equal([(1, Ms(10))], _ownSaves);
        Assert.Equal(Now.AddMinutes(1), _queue.NextDueAt);
        Assert.Equal(Now, _h.Seen.ChangedAt(1, 1, Ms(12)));

        // What was stored is the plugin's own position, so the other one still counts as a change.
        _duringOwnSave = null;
        await Next();
        Assert.Equal([("rk1", Ms(12))], _h.Positions.PlexWrites);
        Assert.Single(_ownSaves);
    }

    [Fact]
    public async Task AConflictIsStoredAndCounted()
    {
        Add(1, plex: 5, viewed: 3);
        Save(1, 10);

        var outcome = await _h.PositionSync.SyncOneAsync(new PositionRequest(null, 1, null, null, Now, Now), Ct);

        Assert.Equal((Status.Reported, Reasons.PositionConflict), (outcome!.Status, outcome.Action.Reason));
        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));
        AssertNothingCopied();
    }

    [Fact]
    public async Task NoWriteWhenMaxWritesIsZero()
    {
        Add(1);
        _h.Config.MaxWrites = 0;

        Save(1, 10);
        await Next();

        AssertNothingCopied();
    }

    // ---- the listing ---------------------------------------------------------------------------------------

    [Fact]
    public async Task AnUnknownFileListsTheLibrariesOncePerHour()
    {
        Add(1);
        _h.Plex.Items.Clear();

        _loop.Enqueue(1);
        await Next();
        Assert.Equal(1, _listings);

        _h.Clock.Now = Now.AddMinutes(59);
        _loop.Enqueue(1);
        await Next();
        Assert.Equal(1, _listings);

        _h.Clock.Now = Now.AddMinutes(60);
        _loop.Enqueue(1);
        await Next();
        Assert.Equal(2, _listings);
        AssertNothingCopied();
    }

    [Fact]
    public async Task AFailedListingCountsToo()
    {
        Add(1);
        _h.Plex.OnList = () => throw new PlexException("listing failed");
        Save(1, 10);
        await Next();
        _h.Plex.OnList = null;

        _h.Clock.Now = Now.AddMinutes(30);
        Save(1, 11);
        await Next();
        Assert.Equal(1, _listings);
        AssertNothingCopied();

        _h.Clock.Now = Now.AddMinutes(61);
        Save(1, 12);
        await Next();
        Assert.Equal(2, _listings);
        Assert.Equal([("rk1", Ms(12))], _h.Positions.PlexWrites);
    }

    [Theory]
    [InlineData("path map")]
    [InlineData("server")]
    [InlineData("library")]
    public async Task AChangedPathMapServerOrLibraryListsAgain(string changed)
    {
        Add(1);
        await _h.Run();
        ChangeSettings(changed);

        Save(1, 10);
        await Next();

        Assert.Equal(2, _listings);
        Assert.Equal([("rk1", Ms(10))], _h.Positions.PlexWrites);
    }

    private void ChangeSettings(string what)
    {
        switch (what)
        {
            case "path map": _h.Rules.PathMap.Add(new PathMapEntry("/other", "/shoko")); break;
            case "server": _h.Config.PlexUrl = "http://other:32400"; break;
            case "token": _h.Config.PlexToken = "other-token"; break;
            case "library": _h.Rules.PlexSections.Add(5); break;
            case "off": _h.Config.SyncResumePositions = false; break;
            case "no writes": _h.Config.MaxWrites = 0; break;
            case "confirmation": _h.Rules.ConfirmedSections = []; break;
        }
    }

    private void MakeFilm(int n, bool confirmed)
    {
        _h.Plex.Sections = [new(4, "Films", PlexSectionTypes.Movie)];
        Change(n, item => item with { IsFilm = true });
        if (confirmed)
            (_h.Rules.ConfirmedServer, _h.Rules.ConfirmedSections) = (Server, [4]);
    }

    // The listing may take minutes, and Plex is read from whatever server the settings name then.
    [Theory]
    [InlineData("path map")]
    [InlineData("server")]
    [InlineData("token")]
    [InlineData("library")]
    [InlineData("off")]
    [InlineData("no writes")]
    public async Task SettingsThatChangeWhileListingCopyNothing(string changed)
    {
        Add(1);
        _h.Plex.OnList = () => ChangeSettings(changed);

        Save(1, 10);
        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    // Both sides hold the same position, so nothing is written and only the store would change.
    [Fact]
    public async Task SettingsThatChangeWhileTheItemIsReadStoreNothing()
    {
        Add(1, plex: 10, viewed: 1);
        _h.Positions.HasPlay = (_, _) =>
        {
            ChangeSettings("path map");
            return false;
        };

        Save(1, 10);
        await Next();

        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Theory]
    [InlineData("path map")]
    [InlineData("server")]
    [InlineData("library")]
    [InlineData("off")]
    [InlineData("no writes")]
    [InlineData("confirmation")]
    public async Task SettingsThatChangeRightBeforeTheWriteStopIt(string changed)
    {
        Add(1);
        if (changed == "confirmation")
            MakeFilm(1, confirmed: true);
        var reads = 0;
        // The first read is of the item, the second right before the write.
        _h.Positions.OnGetItem = () =>
        {
            if (++reads == 2)
                ChangeSettings(changed);
        };

        Save(1, 10);
        await Next();

        Assert.Equal(2, reads);
        AssertNothingCopied();
    }

    // The write is made by then. Only another server or token makes what the read-back says worthless.
    [Theory]
    [InlineData("off", PositionRow.Applied)]
    [InlineData("path map", PositionRow.Applied)]
    [InlineData("library", PositionRow.Applied)]
    [InlineData("no writes", PositionRow.Applied)]
    [InlineData("server", PositionRow.Failed)]
    [InlineData("token", PositionRow.Failed)]
    public async Task OnlyAnotherServerSpoilsTheReadBack(string changed, string result)
    {
        Add(1);
        _h.Positions.OnSaved = () => ChangeSettings(changed);

        Save(1, 10);
        await Next();

        Assert.Single(_h.Positions.PlexWrites);
        Assert.Equal(result, _h.PositionStore.Get("rk1", Scope)?.Result);
    }

    private void InLibrary5(int n)
    {
        if (!_h.Rules.PlexSections.Contains(5))
            _h.Rules.PlexSections.Add(5);
        Change(n, item => item with { Section = 5 });
    }

    private static readonly PlexSection[] OnlyLibrary4 = [new(4, "Shows", PlexSectionTypes.Show)];

    [Fact]
    public async Task ARunsIncompleteListingIsUsed()
    {
        Add(1);
        Add(2);
        InLibrary5(2);
        _h.Plex.Sections = OnlyLibrary4;
        await _h.Run();

        Save(1, 10);
        await Next();

        Assert.Equal(1, _listings);
        Assert.Equal([("rk1", Ms(10))], _h.Positions.PlexWrites);
    }

    // Else an item scanned anew would not be found again for as long as a selected library is missing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnItemScannedAnewIsFoundWhileALibraryIsMissing(bool aRunListsAgain)
    {
        Add(1);
        Add(2);
        InLibrary5(2);
        await _h.Run();
        _h.Plex.Sections = OnlyLibrary4;
        Change(1, item => item with { RatingKey = "rk9" });
        if (aRunListsAgain)
            await _h.Run();

        Save(1, 10);
        await Next();

        Assert.Equal(2, _listings);
        Assert.Equal([("rk9", Ms(10))], _h.Positions.PlexWrites);
    }

    [Theory]
    [InlineData("rating key", "rk9")]
    [InlineData("paths", "rk1")]
    public async Task AnItemWithANewRatingKeyIsFoundByListingAgain(string change, string key)
    {
        Add(1);
        _h.Shoko.Files[1] = _h.Shoko.Files[1] with { AbsolutePaths = new[] { "/shoko/a/e1.mkv", "/shoko/copy/e1.mkv" } };
        await _h.Run();
        Change(1, item => change == "paths" ? item with { Paths = new[] { "/plex/copy/e1.mkv" } } : item with { RatingKey = "rk9" });

        Save(1, 10);
        await Next();

        Assert.Equal(2, _listings);
        Assert.Equal([(key, Ms(10))], _h.Positions.PlexWrites);
    }

    // Two episodes in one file always look like that, so listing again would find the same.
    [Fact]
    public async Task AFileOfTwoItemsWaitsForTheNextListing()
    {
        Add(1);
        _h.AddItem("rk2", "/plex/a/e1.mkv");
        await _h.Run();
        _h.Plex.Items.RemoveAt(1);

        Save(1, 10);
        await Next();
        _h.Clock.Now = Now.AddHours(2);
        Save(1, 11);
        await Next();
        Assert.Equal(1, _listings);
        AssertNothingCopied();

        await _h.Run();
        Assert.Equal([("rk1", Ms(11))], _h.Positions.PlexWrites);
        _h.Clock.Now = Now.AddHours(3);
        Save(1, 12);
        await Next();
        Assert.Equal(2, _listings);
        Assert.Equal([("rk1", Ms(11)), ("rk1", Ms(12))], _h.Positions.PlexWrites);
    }

    [Fact]
    public async Task AClockSetBackDoesNotHoldBackTheListing()
    {
        Add(1);
        _h.Plex.Items.Clear();
        _loop.Enqueue(1);
        await Next();

        _h.Clock.Now = Now.AddDays(-1);
        _loop.Enqueue(1);
        await Next();

        Assert.Equal(2, _listings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunsListingIsUsed(bool apply)
    {
        Add(1);
        await _h.Run(apply);

        Save(1, 10);
        await Next();

        Assert.Equal(1, _listings);
        Assert.Equal([("rk1", Ms(10))], _h.Positions.PlexWrites);
    }

    // ---- which items ---------------------------------------------------------------------------------------

    [Fact]
    public async Task AFileOfTwoItemsIsLeftAlone()
    {
        Add(1);
        _h.AddItem("rk2", "/plex/a/e1.mkv");

        Save(1, 10);
        await Next();

        AssertNothingCopied();
    }

    [Fact]
    public async Task AnItemOfTwoFilesIsLeftAlone()
    {
        Add(1);
        _h.AddFile(2, 1002, 52, "/shoko/a/e2.mkv");
        Change(1, item => item with { Paths = new[] { "/plex/a/e1.mkv", "/plex/a/e2.mkv" } });

        Save(1, 10);
        await Next();

        AssertNothingCopied();
    }

    [Fact]
    public async Task APathOfTwoShokoFilesIsLeftAlone()
    {
        Add(1);
        _h.AddFile(2, 1002, 52, "/shoko/a/e1.mkv");

        Save(1, 10);
        await Next();

        AssertNothingCopied();
    }

    // Until the libraries may be listed again.
    [Fact]
    public async Task AnItemWhosePathsChangedSinceTheListingIsLeftAlone()
    {
        Add(1);
        _h.Shoko.Files[1] = _h.Shoko.Files[1] with { AbsolutePaths = new[] { "/shoko/a/e1.mkv", "/shoko/copy/e1.mkv" } };
        _loop.Enqueue(1);
        await Next();
        Change(1, item => item with { Paths = new[] { "/plex/copy/e1.mkv" } });

        Save(1, 10);
        await Next();

        Assert.Equal(1, _listings);
        AssertNothingCopied();
    }

    [Theory]
    [InlineData("moved to a library that is not selected", false)]
    [InlineData("film", false)]
    [InlineData("film of a confirmed library", true)]
    public async Task AnUnselectedOrUnconfirmedLibraryIsLeftAlone(string library, bool copied)
    {
        Add(1);
        if (library.StartsWith("film", StringComparison.Ordinal))
            MakeFilm(1, confirmed: copied);
        await _h.Run();
        if (library.StartsWith("moved", StringComparison.Ordinal))
            Change(1, item => item with { Section = 5 });

        Save(1, 10);
        await Next();

        Assert.Equal(copied ? 1 : 0, _h.Positions.PlexWrites.Count);
        Assert.Equal(copied ? 1 : 0, _h.PositionStore.All(Scope).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnItemWithAnOldPlayIsLeftAlone(bool viewCount)
    {
        Add(1);
        if (viewCount)
            Change(1, item => item with { ViewCount = 1 });
        else
            _h.Positions.HasPlay = (key, account) => (key, account) == ("rk1", PlexClient.OwnerAccountId);

        Save(1, 10);
        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Fact]
    public async Task AnUnreadableHistoryCopiesNothing()
    {
        Add(1);
        _h.Positions.HasPlay = (_, _) => throw new PlexException("history failed");

        Save(1, 10);
        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.PositionStore.All(Scope));
        Assert.Equal("The resume position of Shoko file 1 was not copied (history failed)", Assert.Single(_log.Entries).Message);
    }

    [Fact]
    public async Task AnUnreadablePositionCopiesNothing()
    {
        Add(1);
        Change(1, item => item with { ViewOffsetMs = null });

        Save(1, 10);
        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Fact]
    public void APositionWithItsOwnDurationQueuesNothing()
    {
        Add(1);

        SaveMs(1, Ms(10), duration: TimeSpan.FromMinutes(48));

        Assert.Null(_queue.NextDueAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileWatchedOrOnItsOwnTimelineSinceTheSaveIsLeftAlone(bool watched)
    {
        Add(1);
        Save(1, 10);
        _data[1] = watched ? _data[1] with { IsWatched = true } : _data[1] with { ProgressDuration = TimeSpan.FromMinutes(48) };

        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("no token")]
    [InlineData("no address")]
    [InlineData("no library")]
    public async Task WithTheSettingOffAWaitingRequestDoesNothing(string setting)
    {
        Add(1);
        Save(1, 10);
        switch (setting)
        {
            case "off": _h.Config.SyncResumePositions = false; break;
            case "no token": _h.Config.PlexToken = ""; break;
            case "no address": _h.Config.PlexUrl = ""; break;
            case "no library": _h.Rules.PlexSections.Clear(); break;
        }

        await Next();

        Assert.Equal(0, _listings);
        Assert.Empty(_h.Positions.Calls);
        AssertNothingCopied();
    }

    // ---- a webhook of the owner (T-2) ------------------------------------------------------------------------

    private void OwnerStops(int n) => Assert.True(_loop.Enqueue($"rk{n}", _h.Config.PlexUrl, null, null));

    [Fact]
    public async Task AnOwnersStopReachesShokoTenSecondsLater()
    {
        Add(1, viewed: 1);
        OwnerStops(1);
        Assert.Equal(Now.AddSeconds(10), _queue.NextDueAt);
        // Plex saves the position only after it has sent the webhook.
        Change(1, item => item with { ViewOffsetMs = Ms(10) });

        await Next();

        Assert.Equal([(1, Ms(10))], _ownSaves);
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), _h.PositionStore.Get("rk1", Scope)?.StoredFor(1));
        Assert.Empty(_h.Plex.HistoryReads);
        Assert.Null(_queue.NextDueAt);
        Assert.DoesNotContain(_log.Entries, entry => entry.Level > LogLevel.Debug);
    }

    [Fact]
    public async Task AStopSoonAfterAPauseIsReadTenSecondsAfterTheStop()
    {
        Add(1, plex: 10, viewed: 1);
        OwnerStops(1);
        _h.Clock.Now = Now.AddSeconds(9);
        OwnerStops(1);

        Assert.Equal(Now.AddSeconds(19), _queue.NextDueAt);
        _h.Positions.OnGetItem = () => Assert.True(_h.Clock.Now >= Now.AddSeconds(19));
        await Next();

        Assert.Equal([(1, Ms(10))], _ownSaves);
        Assert.Null(_queue.NextDueAt);
    }

    // Plex may send a stop for the plugin's own timeline write.
    [Fact]
    public async Task AStopThatOurOwnWriteRaisesEndsAfterOneComparison()
    {
        Add(1);
        _h.Positions.OnSaved = () => OwnerStops(1);
        Save(1, 10);
        await Next();
        Assert.Equal([("rk1", Ms(10))], _h.Positions.PlexWrites);
        Assert.NotNull(_queue.NextDueAt);

        await Next();

        Assert.Null(_queue.NextDueAt);
        Assert.Single(_h.Positions.PlexWrites);
        Assert.Empty(_ownSaves);
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), _h.PositionStore.Get("rk1", Scope)?.StoredFor(1));
    }

    [Fact]
    public async Task AStopForEachOfOurWritesDoesNotMakeThemMoreOften()
    {
        Add(1);
        var writes = new List<DateTimeOffset>();
        _h.Positions.OnSaved = () =>
        {
            writes.Add(_h.Clock.Now);
            OwnerStops(1);
        };
        for (var second = 0; second <= 300; second += 5)
        {
            var at = Now.AddSeconds(second);
            _h.Clock.Now = at > _h.Clock.Now ? at : _h.Clock.Now;
            SaveMs(1, Ms(5) + (second * 1000));
            while (_queue.NextDueAt <= _h.Clock.Now)
                await Next();
        }
        while (_queue.NextDueAt is not null)
            await Next();

        Assert.InRange(writes.Count, 5, 7);
        Assert.All(writes.Zip(writes.Skip(1)), pair => Assert.True(pair.Second - pair.First >= TimeSpan.FromMinutes(1)));
        Assert.Equal(("rk1", Ms(10)), _h.Positions.PlexWrites[^1]);
        Assert.Empty(_ownSaves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARealStopSoonAfterOurWriteIsHeldUntilAMinuteAfterIt(bool alreadyWaiting)
    {
        Add(1);
        if (alreadyWaiting)
            OwnerStops(1);
        Save(1, 10);
        await Next();
        Assert.Equal([("rk1", Ms(10))], _h.Positions.PlexWrites);

        _h.Clock.Now = Now.AddSeconds(20);
        Change(1, item => item with { ViewOffsetMs = Ms(15), LastViewedAt = _h.Clock.Now });
        if (!alreadyWaiting)
            OwnerStops(1);
        else
            await Next();
        Assert.Equal(Now.AddMinutes(1), _queue.NextDueAt);
        Assert.Empty(_ownSaves);

        await Next();

        Assert.Equal([(1, Ms(15))], _ownSaves);
        Assert.Single(_h.Positions.PlexWrites);
        Assert.Null(_queue.NextDueAt);
    }

    [Fact]
    public async Task AWriteThatPlexDidNotSaveHoldsTheNextOneToo()
    {
        Add(1);
        _h.Positions.ThrowOnPlexSave = new PlexException("timeline failed");
        Save(1, 10);
        await Next();

        _h.Clock.Now = Now.AddSeconds(20);
        OwnerStops(1);

        Assert.Equal(Now.AddMinutes(1), _queue.NextDueAt);
    }

    // It is the same item, so the save of a player must not write to it again either.
    [Fact]
    public async Task ASaveSoonAfterAWriteForAStopIsHeldToo()
    {
        Add(1);
        _data[1] = new Data(1, 1, TimeSpan.FromMinutes(10), Now.UtcDateTime);
        OwnerStops(1);
        await Next();
        Assert.Equal([("rk1", Ms(10))], _h.Positions.PlexWrites);

        _h.Clock.Now = Now.AddSeconds(30);
        Save(1, 11);

        Assert.Equal(Now.AddSeconds(70), _queue.NextDueAt);
    }

    [Theory]
    [InlineData("copied to Shoko")]
    [InlineData("nothing copied")]
    [InlineData("clock set back")]
    public async Task OnlyAWriteToPlexHoldsTheNextStop(string before)
    {
        Add(1, plex: before == "copied to Shoko" ? 10 : 0, viewed: 1);
        if (before == "clock set back")
        {
            Save(1, 10);
            await Next();
            Assert.Single(_h.Positions.PlexWrites);
            _h.Clock.Now = Now.AddDays(-1);
        }
        else
        {
            OwnerStops(1);
            await Next();
            Assert.Equal(before == "copied to Shoko" ? 1 : 0, _ownSaves.Count);
        }
        var now = _h.Clock.Now;

        OwnerStops(1);

        Assert.Equal(now.AddSeconds(10), _queue.NextDueAt);
        await Next();
        Assert.Null(_queue.NextDueAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnItemTheOwnerPlayedIsLeftAloneAfterAStop(bool viewCount)
    {
        Add(1, plex: 10, viewed: 1);
        if (viewCount)
            Change(1, item => item with { ViewCount = 1 });
        else
            _h.Positions.HasPlay = (key, account) => (key, account) == ("rk1", PlexClient.OwnerAccountId);

        OwnerStops(1);
        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    // ---- the item a webhook names (I-1, T-5) ----------------------------------------------------------------

    [Theory]
    [InlineData("unknown to Plex")]
    [InlineData("library not selected")]
    [InlineData("film of an unconfirmed library")]
    [InlineData("unknown to Shoko")]
    public async Task AnItemThatIsNotSyncedListsNothing(string item)
    {
        Add(1, plex: 10, viewed: 1);
        switch (item)
        {
            case "unknown to Plex": _h.Plex.Items.Clear(); break;
            case "library not selected": Change(1, i => i with { Section = 5 }); break;
            case "unknown to Shoko": _h.Shoko.Files.Clear(); break;
            default: MakeFilm(1, confirmed: false); break;
        }

        OwnerStops(1);
        await Next();

        Assert.Equal(0, _listings);
        AssertNothingCopied();
    }

    [Fact]
    public async Task AWebhooksItemOfASharedFileIsLeftAlone()
    {
        Add(1, plex: 10, viewed: 1);
        _h.AddItem("rk2", "/plex/a/e1.mkv");

        OwnerStops(1);
        await Next();

        Assert.Equal(1, _listings);
        AssertNothingCopied();
    }

    // The item of the listing still uses the file, or the webhook's took its place.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWebhooksItemThatIsNewerThanTheListingListsAgain(bool besideTheOldOne)
    {
        Add(1);
        await _h.Run();
        Change(1, item => item with { ViewOffsetMs = Ms(10), LastViewedAt = Now.AddHours(-1) });
        if (besideTheOldOne)
            _h.Plex.Items.Add(_h.Plex.Items[0] with { RatingKey = "rk9" });
        else
            Change(1, item => item with { RatingKey = "rk9" });

        OwnerStops(9);
        await Next();

        Assert.Equal(2, _listings);
        Assert.Equal(besideTheOldOne ? [] : [(1, Ms(10))], _ownSaves);
    }

    // Listing can take minutes, and the position may move meanwhile.
    [Fact]
    public async Task TheItemIsReadAgainAfterAListing()
    {
        Add(1, plex: 10, viewed: 1);
        _h.Plex.OnList = () => Change(1, item => item with { ViewOffsetMs = Ms(12) });

        OwnerStops(1);
        await Next();

        Assert.Equal([(1, Ms(12))], _ownSaves);
    }

    // ---- a paired user (B) ------------------------------------------------------------------------------------

    private const long PartnerAccount = 20;

    /// <summary>Pairs account 20 with Shoko's user 2, who has a position saved an hour ago unless it is 0.</summary>
    private void PairPartner(double shoko = 0)
    {
        _h.Shoko.Users.AddRange([new ShokoUserInfo(1, "owner", false), new ShokoUserInfo(2, "partner", false)]);
        _h.Rules.UserMappings = [null!, new UserMapping(PartnerAccount, "partner", 2)];
        if (shoko > 0)
            _partnerData[1] = new Data(2, 1, TimeSpan.FromMinutes(shoko), Now.AddHours(-1).UtcDateTime);
    }

    private void PartnerStops(double minutes) =>
        Assert.True(_loop.Enqueue("rk1", _h.Config.PlexUrl, new SyncUser(PartnerAccount, "partner", 2), Ms(minutes)));

    [Fact]
    public async Task TheirPositionGoesToTheirShokoUserOnly()
    {
        Add(1, plex: 5, viewed: 1, shoko: 8);
        PairPartner();

        PartnerStops(10);
        Assert.Equal(Now, _queue.NextDueAt);
        await Next();

        Assert.Equal([(1, Ms(10))], _partnerSaves);
        Assert.Empty(_ownSaves);
        Assert.Empty(_h.Positions.PlexWrites);
        Assert.Empty(_h.PositionStore.All(Scope));
        Assert.Empty(_h.PositionStore.All(new PositionScope(Server, 2)));
        Assert.Null(_queue.NextDueAt);
        Assert.Equal([(LogLevel.Debug, "Plex item rk1: position_plex_newer, applied (Plex 0:10:00, Shoko none)")], _log.Entries);
        Assert.Empty(_h.PositionLog.Entries);
        Assert.Equal([new PairedCopy(Server, "rk1", PartnerAccount, Ms(10), 0, Now, Applied: true)], _h.PairedCopies.Latest(Server));
    }

    [Fact]
    public async Task TheOwnersStateSaysNothingAboutAPairedUser()
    {
        Add(1);
        Change(1, item => item with { ViewCount = 3, ViewOffsetMs = null, LastViewedAt = Now });
        _data[1] = new Data(1, 1, TimeSpan.FromMinutes(10), Now.UtcDateTime, IsWatched: true);
        _h.Positions.HasPlay = (_, account) => account == PlexClient.OwnerAccountId;
        PairPartner();

        PartnerStops(10);
        await Next();

        Assert.Equal([(1, Ms(10))], _partnerSaves);
    }

    [Fact]
    public async Task AnEarlierPositionIsWrittenToo()
    {
        Add(1);
        PairPartner(shoko: 10);

        PartnerStops(5);
        await Next();

        Assert.Equal([(1, Ms(5))], _partnerSaves);
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(10.05)]
    public async Task NoPositionOrTheSameOneIsNotWritten(double minutes)
    {
        Add(1);
        PairPartner(shoko: 10);

        PartnerStops(minutes);
        await Next();

        AssertNothingCopied();
    }

    [Theory]
    [InlineData("watched")]
    [InlineData("own timeline")]
    [InlineData("play")]
    [InlineData("history unreadable")]
    public async Task AWatchedFileOrAPlayInTheirHistoryIsLeftAlone(string state)
    {
        Add(1);
        PairPartner(shoko: 5);
        switch (state)
        {
            case "watched": _partnerData[1] = _partnerData[1] with { IsWatched = true }; break;
            case "own timeline": _partnerData[1].ProgressDuration = TimeSpan.FromMinutes(48); break;
            case "play": _h.Positions.HasPlay = (key, account) => (key, account) == ("rk1", PartnerAccount); break;
            default: _h.Positions.HasPlay = (_, _) => throw new PlexException("history failed"); break;
        }

        PartnerStops(10);
        await Next();

        AssertNothingCopied();
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(-119, false)]
    [InlineData(-120, true)]
    public async Task ANewerSaveInShokoWins(int secondsAfterArrival, bool written)
    {
        Add(1);
        PairPartner(shoko: 5);

        PartnerStops(10);
        _partnerData[1].LastUpdatedAt = Now.AddSeconds(secondsAfterArrival).UtcDateTime;
        // It waited behind a run: what counts is when it arrived.
        _h.Clock.Now = Now.AddMinutes(30);
        await Next();

        Assert.Equal(written ? [(1, Ms(10))] : [], _partnerSaves);
    }

    // Nobody knows then which one is newer.
    [Fact]
    public async Task APositionWithoutATimeIsNotReplaced()
    {
        Add(1);
        PairPartner(shoko: 5);
        _partnerData[1].LastUpdatedAt = default;

        PartnerStops(10);
        await Next();

        AssertNothingCopied();
    }

    [Fact]
    public async Task AWriteToPlexDoesNotHoldAPairedUser()
    {
        Add(1);
        PairPartner();
        Save(1, 10);
        await Next();
        Assert.Single(_h.Positions.PlexWrites);

        PartnerStops(12);
        Assert.Equal(_h.Clock.Now, _queue.NextDueAt);
        await Next();

        Assert.Equal([(1, Ms(12))], _partnerSaves);
    }

    [Fact]
    public async Task TheStopIsCopiedWhenTheClockWasSetBackAfterThePause()
    {
        Add(1);
        PairPartner();
        PartnerStops(10);
        _h.Clock.Now = Now.AddMinutes(-30);
        PartnerStops(12);

        await Next();

        Assert.Equal([(1, Ms(12))], _partnerSaves);
        Assert.Null(_queue.NextDueAt);
    }

    [Fact]
    public async Task APauseAndAStopAreBothCopied()
    {
        Add(1);
        PairPartner();

        PartnerStops(10);
        await Next();
        _h.Clock.Now = Now.AddSeconds(30);
        PartnerStops(10.5);
        await Next();

        Assert.Equal([(1, Ms(10)), (1, Ms(10.5))], _partnerSaves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASubtitleChangeAfterOurSaveCountsAsShokos(bool anotherPositionDuringOurs)
    {
        Add(1);
        PairPartner();
        if (anotherPositionDuringOurs)
        {
            // Shoko's object changes before the plugin gets to read its time.
            _duringOwnSave = () => _partnerData[1].ProgressPosition = TimeSpan.FromMinutes(3);
        }
        PartnerStops(10);
        await Next();
        if (!anotherPositionDuringOurs)
            _partnerData[1].LastUpdatedAt = Now.AddSeconds(5).UtcDateTime;

        _h.Clock.Now = Now.AddSeconds(30);
        PartnerStops(10.5);
        await Next();

        Assert.Equal([(1, Ms(10))], _partnerSaves);
    }

    [Fact]
    public async Task AnOwnSaveIsForgottenWhenItsTimeIsNotKnownAnyMore()
    {
        Add(1);
        PairPartner();
        PartnerStops(10);
        await Next();
        _duringOwnSave = () => _partnerData[1].ProgressPosition = TimeSpan.FromMinutes(3);
        PartnerStops(11);
        await Next();
        _duringOwnSave = null;

        // Shoko's time is still that of the first save.
        PartnerStops(12);
        await Next();

        Assert.Equal([(1, Ms(10)), (1, Ms(11))], _partnerSaves);
    }

    // Else one is kept for every file they ever watch. A request that waits for a day loses to our own save then.
    [Theory]
    [InlineData(23, true)]
    [InlineData(25, false)]
    public async Task AnOwnSaveIsForgottenAfterADay(int hours, bool remembered)
    {
        Add(1);
        Add(2);
        PairPartner();
        var partner = new SyncUser(PartnerAccount, "partner", 2);
        PartnerStops(10);
        await Next();

        _h.Clock.Now = Now.AddHours(hours);
        Assert.True(_loop.Enqueue("rk2", Server, partner, Ms(5)));
        await Next();
        await _h.PositionSync.SyncOneAsync(new PositionRequest("rk1", null, partner, Ms(12), Now.AddSeconds(30), Now, Server), Ct);

        Assert.Equal(remembered ? [(1, Ms(10)), (2, Ms(5)), (1, Ms(12))] : [(1, Ms(10)), (2, Ms(5))], _partnerSaves);
    }

    [Theory]
    [InlineData(80, 19.1, true)]
    [InlineData(80, 19.2, false)]
    [InlineData(null, 21.5, true)]
    [InlineData(null, 21.6, false)]
    [InlineData(-1, 21.5, true)] // can't be read
    [InlineData(-1, 21.6, false)]
    public async Task APositionPastTheThresholdIsDropped(int? threshold, double minutes, bool written)
    {
        Add(1);
        PairPartner();
        _h.Positions.Threshold = threshold;
        if (threshold < 0)
            _h.Positions.ThrowOnThreshold = new PlexException("settings failed");

        PartnerStops(minutes);
        await Next();

        Assert.Equal(written ? 1 : 0, _partnerSaves.Count);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("other Shoko user")]
    [InlineData("list not valid")]
    [InlineData("Shoko user gone")]
    [InlineData("AniDB user")]
    [InlineData("the owner's user")]
    public async Task ARemovedPairIsLeftAlone(string change)
    {
        Add(1);
        PairPartner();
        PartnerStops(10);
        switch (change)
        {
            case "removed": _h.Rules.UserMappings.Clear(); break;
            case "other Shoko user":
                _h.Shoko.Users.Add(new ShokoUserInfo(3, "sam", false));
                _h.Rules.UserMappings = [new UserMapping(PartnerAccount, "partner", 3)];
                break;
            case "list not valid": _h.Rules.UserMappings.Add(new UserMapping(21, "sam", 2)); break;
            case "Shoko user gone": _h.Shoko.Users.RemoveAt(1); break;
            case "AniDB user": _h.Shoko.Users[1] = _h.Shoko.Users[1] with { IsAnidbUser = true }; break;
            default: _h.Shoko.OwnerId = 2; break;
        }

        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.Positions.Calls);
    }

    [Theory]
    [InlineData("pair")]
    [InlineData("server")]
    [InlineData("off")]
    [InlineData("no writes")]
    public async Task SettingsThatChangeWhileTheirHistoryIsReadStopTheSave(string changed)
    {
        Add(1);
        PairPartner();
        _h.Positions.HasPlay = (_, _) =>
        {
            if (changed == "pair")
                _h.Rules.UserMappings.Clear();
            else
                ChangeSettings(changed);
            return false;
        };

        PartnerStops(10);
        await Next();

        AssertNothingCopied();
    }

    [Fact]
    public async Task NoSaveForAPairedUserWhenMaxWritesIsZero()
    {
        Add(1);
        PairPartner();
        _h.Config.MaxWrites = 0;

        PartnerStops(10);
        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.PairedCopies.Latest(Server));
    }

    // Shoko can save and then fail in what it does next.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedSaveCountsWhenShokoHasThePosition(bool kept)
    {
        Add(1);
        PairPartner();
        _duringOwnSave = () =>
        {
            if (!kept)
                _partnerData.Clear();
            throw new InvalidOperationException("boom at /secret/path");
        };

        PartnerStops(10);
        await Next();

        Assert.Contains(kept ? ", applied (" : ", failed (", Assert.Single(_log.Entries).Message);
        Assert.Equal(
            kept ? [] : ["The resume position of Plex item rk1 and Shoko file 1 was not copied (saving the position failed (InvalidOperationException))"],
            _h.PositionLog.Entries.Select(entry => entry.Message));
        Assert.Equal(kept, Assert.Single(_h.PairedCopies.Latest(Server)).Applied);
    }

    [Fact]
    public async Task TheOwnersCopyIsNotAmongThoseOfPairedUsers()
    {
        Add(1, plex: 10, viewed: 1);

        Assert.True(_loop.Enqueue("rk1", Server, null, null));
        await Next();

        Assert.Equal([(1, Ms(10))], _ownSaves);
        Assert.Empty(_h.PairedCopies.Latest(Server));
    }

    [Theory]
    [InlineData("pair")]
    [InlineData("server")]
    [InlineData("off")]
    [InlineData("no writes")]
    [InlineData("shutdown")]
    public async Task WhatChangesWhileTheirPositionIsReadStopsTheSave(string changed)
    {
        Add(1);
        PairPartner();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reads = 0;
        _onShokoRead = user =>
        {
            Assert.Equal(2, user);
            reads++;
            if (changed == "pair")
                _h.Rules.UserMappings.Clear();
            else if (changed == "shutdown")
                stop.Cancel();
            else
                ChangeSettings(changed);
        };

        PartnerStops(10);
        await _loop.RunNextAsync(stop.Token);

        Assert.Equal(1, reads);
        AssertNothingCopied();
        Assert.Empty(_h.PairedCopies.Latest(Server));
    }

    // Another server uses the same rating keys for other items.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWebhookOfAnotherServerIsDropped(bool owner)
    {
        Add(1, plex: 10, viewed: 1);
        PairPartner();
        if (owner)
            OwnerStops(1);
        else
            PartnerStops(10);
        _h.Config.PlexUrl = "http://another:32400";

        await Next();

        AssertNothingCopied();
        Assert.Empty(_h.Positions.Calls);
        Assert.Null(_queue.NextDueAt);
    }

    [Fact]
    public async Task AWebhookOfTheNewServerReplacesTheOldOnes()
    {
        Add(1);
        PairPartner();
        PartnerStops(10);
        _h.Config.PlexUrl = "http://another:32400";
        PartnerStops(12);

        await Next();

        Assert.Equal([(1, Ms(12))], _partnerSaves);
        Assert.Null(_queue.NextDueAt);
    }

    // ---- the loop ------------------------------------------------------------------------------------------

    [Fact]
    public async Task ItWaitsForARunToEnd()
    {
        Add(1);
        _h.NewWatch(2, 1002, 52, "rk2");
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Shoko.OnWriteAsync = _ =>
        {
            writing.SetResult();
            return release.Task;
        };
        var run = _worker.RunAndRecordAsync(true, RunScope.Full, "scheduled", Ct);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Save(1, 10);
        var next = Next();
        Assert.Equal(Now, _queue.NextDueAt); // it stays there until the loop has the turn
        Assert.False(next.IsCompleted);
        Assert.Empty(_h.Positions.Calls);

        release.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await next;

        // Only the light path asks for the history of one item, and the run had copied the position by then.
        Assert.Equal(nameof(IPlexPositions.HasPlayOfAsync), _h.Positions.Calls[^1]);
        Assert.Single(_h.Positions.PlexWrites);
    }

    [Fact]
    public async Task TwoRequestsBehindALongRunAreAMinuteApart()
    {
        Add(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = _worker.RunExclusiveAsync(_ => release.Task, Ct);
        Save(1, 10);
        var first = Next();
        _h.Clock.Now += TimeSpan.FromMinutes(5);
        Save(1, 15);
        release.SetResult();
        await run;
        var began = _h.Clock.Now;
        await first;
        Assert.Equal([("rk1", Ms(15))], _h.Positions.PlexWrites);

        Save(1, 16);
        Assert.Equal(began.AddMinutes(1), _queue.NextDueAt);

        await Next();
        Assert.Equal([("rk1", Ms(15)), ("rk1", Ms(16))], _h.Positions.PlexWrites);
        Assert.Null(_queue.NextDueAt);
    }

    /// <summary>Other work that has the run turn until the source is completed.</summary>
    private (TaskCompletionSource Release, Task Run) HoldTheTurn()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (release, _worker.RunExclusiveAsync(_ => release.Task, Ct));
    }

    // Plex may not have saved the stop yet when the run ends (T-2).
    [Fact]
    public async Task AStopBehindARunIsHandledInPlaceOfThePause()
    {
        Add(1);
        var (release, run) = HoldTheTurn();
        OwnerStops(1);
        var next = Next();
        Assert.Equal(Now.AddSeconds(10), _h.Clock.Now);
        OwnerStops(1);

        release.SetResult();
        await run;
        await next;

        Assert.Empty(_h.Positions.Calls);
        Assert.Equal(Now.AddSeconds(20), _queue.NextDueAt);
        Change(1, item => item with { ViewOffsetMs = Ms(10) });
        await Next();
        Assert.Equal([(1, Ms(10))], _ownSaves);
        Assert.Null(_queue.NextDueAt);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(0.5)] // counts as none, so nothing is copied
    public async Task APairedUsersStopBehindARunReplacesThePause(double stop)
    {
        Add(1);
        PairPartner();
        var (release, run) = HoldTheTurn();
        PartnerStops(10);
        var next = Next();
        PartnerStops(stop);

        release.SetResult();
        await run;
        await next;

        Assert.Equal(stop >= 1 ? [(1, Ms(stop))] : Array.Empty<(int, long)>(), _partnerSaves);
        Assert.Null(_queue.NextDueAt);
    }

    [Theory]
    [InlineData(null, 1, PositionQueue.MaxPending)]
    [InlineData("rk1", null, PositionQueue.MaxPendingItems)]
    public async Task AHeldRequestKeepsItsPlaceInAFullQueue(string? key, int? file, int places)
    {
        Add(1);
        Save(1, 10);
        await Next();
        Assert.Single(_h.Positions.PlexWrites);
        var now = _h.Clock.Now;
        // As if it had been queued before the write.
        _queue.Add(new PositionRequest(key, file, null, null, now, now, key is null ? null : Server));
        var (release, run) = HoldTheTurn();
        var next = Next();
        for (var i = 0; i < places; i++)
            _queue.Add(new PositionRequest(key is null ? null : $"other{i}", key is null ? 1000 + i : null, null, null, now, now.AddDays(1)));

        release.SetResult();
        await run;
        await next;

        Assert.Equal(Now.AddMinutes(1), _queue.NextDueAt);
        await Next();
        Assert.Equal(nameof(IPlexPositions.HasPlayOfAsync), _h.Positions.Calls[^1]);
        Assert.DoesNotContain(_log.Entries, entry => entry.Message.Contains("not queued", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARunThatWaitsGetsTheTurnBetweenTwoRequests()
    {
        Add(1);
        Add(2);
        var order = new List<string>();
        _h.Positions.HasPlay = (key, _) =>
        {
            order.Add(key);
            return true;
        };
        var (release, holder) = HoldTheTurn();
        Save(1, 10);
        Save(2, 10);
        var requests = Both();
        var run = _worker.RunExclusiveAsync(
            _ =>
            {
                order.Add("run");
                return Task.CompletedTask;
            },
            Ct);

        release.SetResult();
        await Task.WhenAll(holder, requests, run);

        Assert.Equal(["rk1", "run", "rk2"], order);

        async Task Both()
        {
            await Next();
            await Next();
        }
    }

    [Fact]
    public async Task AStopEndsTheWaitForTheRunTurn()
    {
        Add(1);
        var (release, run) = HoldTheTurn();
        _loop.Enqueue(1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var next = _loop.RunNextAsync(stop.Token);
        Assert.False(next.IsCompleted);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(Now, _queue.NextDueAt);
        release.SetResult();
        await run;
        Assert.Empty(_h.Positions.Calls);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task ASaveSoonAfterAnAttemptIsDueAMinuteAfterItBegan()
    {
        Add(1);
        Save(1, 10);
        await Next();

        _h.Clock.Now = Now.AddSeconds(20);
        Save(1, 11);
        Assert.Equal(Now.AddMinutes(1), _queue.NextDueAt);
        await Next();

        _h.Clock.Now = Now.AddHours(1);
        Save(1, 12);
        Assert.Equal(Now.AddHours(1), _queue.NextDueAt);
    }

    [Fact]
    public async Task AClockSetBackDoesNotHoldBackAFile()
    {
        Add(1);
        Save(1, 10);
        await Next();

        _h.Clock.Now = Now.AddDays(-1);
        Save(1, 11);

        Assert.Equal(Now.AddDays(-1), _queue.NextDueAt);
        await Next();
        Assert.Null(_queue.NextDueAt);
    }

    private void FillQueue()
    {
        for (var i = 0; i < PositionQueue.MaxPending; i++)
            _queue.Add(new PositionRequest(null, 1000 + i, null, null, Now, Now.AddDays(1)));
    }

    private const string Refused = "The resume position of Shoko file 1 was not queued: too many others wait";

    [Fact]
    public void AFullQueueIsLogged()
    {
        Add(1);
        FillQueue();

        Save(1, 10);

        Assert.Equal([(LogLevel.Debug, Refused)], _log.Entries);
    }

    [Fact]
    public async Task WhatBecameOfARequestIsLogged()
    {
        Add(1);
        _h.Positions.Playing.Add("rk1");

        Save(1, 10);
        await Next();

        Assert.Equal(
            [(LogLevel.Debug, "Shoko file 1: position_shoko_newer, skipped (position_playing; Plex none, Shoko 0:10:00)")], _log.Entries);
    }

    [Fact]
    public async Task AFailureDoesNotEndTheLoop()
    {
        Add(1);
        Add(2);
        _h.Positions.HasPlay = (key, _) => key == "rk1" ? throw new InvalidOperationException("boom at /secret/path") : false;
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Positions.OnSaved = saved.SetResult;
        _data[1] = new Data(1, 1, TimeSpan.FromMinutes(10), Now.UtcDateTime);
        _data[2] = _data[1] with { VideoID = 2 };
        // The harness's clock ends every wait at once, so an idle loop would never rest on it.
        var queue = new PositionQueue(new FakeTimeProvider(Now));
        using var loop = Loop(_worker, queue);
        loop.Enqueue(1);
        loop.Enqueue(2);

        await loop.StartAsync(Ct);
        await saved.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await loop.StopAsync(Ct);

        Assert.True(loop.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal("rk2", Assert.Single(_h.Positions.PlexWrites).Key);
        Assert.Equal("The resume position of Shoko file 1 was not copied (InvalidOperationException)", Assert.Single(_log.Entries, entry => entry.Level > LogLevel.Debug).Message);
    }

    [Fact]
    public async Task AFailedStartOfShokoEndsTheLoopQuietly()
    {
        Add(1);
        var system = new Mock<ISystemService>();
        system.SetupGet(s => s.IsStarted).Returns(false);
        system.Setup(s => s.WaitForStartupAsync()).Returns(Task.FromException(new StartupFailedException("database is broken", new InvalidOperationException("boom"))));
        using var worker = Worker(system.Object);
        using var loop = Loop(worker, _queue);
        loop.Enqueue(1);

        await loop.StartAsync(Ct);
        await loop.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Empty(_log.Entries);
        Assert.Empty(_h.Positions.Calls);
    }

    // The request stays in the queue then, so a loop that went on would never rest.
    [Fact]
    public async Task AFailedWaitForShokosStartEndsTheLoop()
    {
        Add(1);
        var system = new Mock<ISystemService>();
        system.SetupGet(s => s.IsStarted).Returns(false);
        system.Setup(s => s.WaitForStartupAsync()).Returns(Task.FromException(new InvalidOperationException("boom at /secret/path")));
        using var worker = Worker(system.Object);
        using var loop = Loop(worker, _queue);
        loop.Enqueue(1);

        await loop.StartAsync(Ct);
        await loop.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(
            [(LogLevel.Error, "Resume positions are no longer copied without a run (InvalidOperationException)")], _log.Entries);
        Assert.Empty(_h.Positions.Calls);
    }
}
