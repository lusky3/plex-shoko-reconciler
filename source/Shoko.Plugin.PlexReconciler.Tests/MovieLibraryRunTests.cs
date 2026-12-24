using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Whole runs with a TV library (4) and a movie library (7) selected.</summary>
public sealed class MovieLibraryRunTests : IDisposable
{
    private const string Play = "2026-02-10T20:00:00+00:00";
    private const string PartnerPlay = "2026-02-12T20:00:00+00:00";

    private const string Server = "http://plex:32400";
    private const string OtherServer = "http://other:32400";

    private static readonly PlexSection Tv = new(4, "Anime", "show");

    private readonly RunnerHarness _h = new();

    public MovieLibraryRunTests()
    {
        _h.Plex.Sections = [Tv, new(7, "Films", "movie")];
        _h.Rules.PlexSections = [4, 7];
        _h.Rules.ConfirmedSections = [4, 7];
        _h.Config.PlexUrl = Server;
        _h.Rules.ConfirmedServer = Server;
    }

    public void Dispose() => _h.Dispose();

    private void AddFilm(string key, string[] paths, string? play = null)
    {
        _h.Plex.Items.Add(new PlexItem(
            key, Section: 7, paths, play is null ? 0 : 1, play is null ? null : Ts(play), $"{key} (1988)", IsFilm: true));
        if (play is not null)
            _h.AddPlay(key, play);
    }

    /// <summary>Film <c>film1</c> with Shoko file 11 of AniDB episode 111.</summary>
    private void AddKnownFilm(string? play = null)
    {
        _h.Shoko.MyList.Add(Ml(1011, 111));
        _h.AddFile(11, 1011, 111, "/shoko/films/f1.mkv");
        AddFilm("film1", ["/plex/films/f1.mkv"], play);
    }

    private List<string> Warnings() => [.. _h.Log.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message)];

    /// <summary>The report rows about a library: reason, title and detail.</summary>
    private static List<(string Reason, string Title, string Detail)> LibraryRows(RunResult result)
    {
        var rows = Rows(result).Where(r => r["reason"].StartsWith("library_", StringComparison.Ordinal)).ToList();
        Assert.All(rows, r => Assert.Equal(
            ("R4", "report", "reported", "", "", ""),
            (r["rule"], r["kind"], r["status"], r["rating_key"], r["file_id"], r["path"])));
        return [.. rows.Select(r => (r["reason"], r["title"], r["detail"]))];
    }

    // ---- films under the rules -----------------------------------------------------------------------------

    [Fact]
    public async Task AFilmPlayedInPlexIsWrittenToShoko()
    {
        AddKnownFilm(Play);

        var result = await _h.Run();

        Assert.Equal([(11, Ts(Play))], _h.Shoko.Writes);
        var row = Assert.Single(Rows(result));
        Assert.Equal(("R2", "applied", "film1 (1988)"), (row["rule"], row["status"], row["title"]));
    }

    [Fact]
    public async Task AFilmWatchedOnAniDbIsMarkedPlayedInPlex()
    {
        _h.Shoko.MyList.Add(Ml(1011, 111, "2026-01-05T10:00:00+00:00"));
        _h.AddFile(11, 1011, 111, "/shoko/films/f1.mkv");
        AddFilm("film1", ["/plex/films/f1.mkv"]);

        await _h.Run();

        Assert.Equal(["film1"], _h.Plex.Scrobbles);
        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public async Task APairedUsersFilmPlayGoesToTheirShokoUser()
    {
        AddKnownFilm();
        _h.MapUser();
        _h.AddUserPlay("film1", PartnerPlay);

        await _h.Run();

        Assert.Equal([(2, 11, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public async Task AFilmWithTwoShokoFilesIsReportedAsMultiVersion()
    {
        _h.Shoko.MyList.AddRange([Ml(1011, 111), Ml(1012, 111)]);
        _h.AddFile(11, 1011, 111, "/shoko/films/f1.mkv");
        _h.AddFile(12, 1012, 111, "/shoko/films/f1-4k.mkv");
        AddFilm("film1", ["/plex/films/f1.mkv", "/plex/films/f1-4k.mkv"], Play);

        var result = await _h.Run();

        Assert.Equal(["multi_version", "multi_version"], Rows(result).Select(r => r["reason"]));
        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public async Task AFileInATvAndAMovieLibraryIsWrittenOnce()
    {
        AddKnownFilm(Play);
        _h.AddItem("rk1", "/plex/films/f1.mkv", views: 1, last: PartnerPlay);
        _h.AddPlay("rk1", PartnerPlay);

        await _h.Run();

        Assert.Equal((11, Ts(Play)), Assert.Single(_h.Shoko.Writes)); // the earlier of the two dates
    }

    [Fact]
    public async Task ATriggerForAFilmSyncsThatFilm()
    {
        AddKnownFilm(Play);
        _h.NewWatch();

        await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "film1" }));

        Assert.Equal([(11, Ts(Play))], _h.Shoko.Writes);
    }

    // ---- libraries that are left out -----------------------------------------------------------------------

    [Fact]
    public async Task ALibraryPlexNoLongerListsIsLeftOutAndTheRunGoesOn()
    {
        _h.Plex.Sections = [Tv];
        _h.NewWatch();

        var result = await _h.Run();

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
        Assert.Equal([("library_unavailable", "", "id 7")], LibraryRows(result));
        Assert.Contains("library 7", Assert.Single(Warnings()));
        Assert.Equal([4], _h.Plex.HistoryReads);
        Assert.Equal(1, _h.Plex.Reads);
    }

    [Fact]
    public async Task ALibraryOfAnotherTypeIsLeftOutAndTheRunGoesOn()
    {
        _h.Plex.Sections = [Tv, new(7, "Films", "artist")];
        _h.NewWatch();

        var result = await _h.Run();

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
        Assert.Equal([("library_unsupported", "Films", "id 7")], LibraryRows(result));
        var warning = Assert.Single(Warnings());
        Assert.Contains("library 7", warning);
        Assert.DoesNotContain("Films", warning);
        Assert.Equal([4], _h.Plex.HistoryReads);
        Assert.Equal(1, _h.Plex.Reads);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("artist")]
    public async Task ALibraryLeftOutDoesNotLeaveOutAPairedUser(string? type)
    {
        _h.Plex.Sections = type is null ? [Tv] : [Tv, new(7, "Films", type)];
        _h.NewWatch();
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);

        var result = await _h.Run();

        Assert.Equal([(2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Empty(result.LeftOutUsers);
        Assert.Equal([4, 4], _h.Plex.HistoryReads); // the owner's, then the paired user's
    }

    [Fact]
    public async Task ALibraryListedTwiceInTheSettingsIsReadAndReportedOnce()
    {
        _h.Rules.PlexSections = [4, 7, 8, 4, 7, 8];
        _h.Rules.ConfirmedSections = [];
        _h.NewWatch();

        var result = await _h.Run();

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
        Assert.Equal([4, 7], _h.Plex.HistoryReads);
        Assert.Equal(2, _h.Plex.Reads);
        Assert.Equal([("library_not_confirmed", "Films", "id 7"), ("library_unavailable", "", "id 8")], LibraryRows(result));
        Assert.Single(Warnings());
    }

    // ---- the library list itself ---------------------------------------------------------------------------

    [Fact]
    public async Task AFailedLibraryListFailsTheRun()
    {
        _h.NewWatch();
        var failure = new PlexException("no libraries");
        _h.Plex.OnSections = () => throw failure;

        Assert.Same(failure, await Assert.ThrowsAsync<PlexException>(() => _h.Run()));

        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.LedgerRows());
    }

    [Fact]
    public async Task AChangeOfServerWhileTheLibrariesAreListedStopsTheRun()
    {
        _h.NewWatch();
        _h.Plex.OnSections = () => _h.Config.PlexToken = "token-b";

        var ex = await Assert.ThrowsAsync<PlexException>(() => _h.Run());

        Assert.Equal(PlexFailureKind.ServerChanged, ex.Kind);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Empty(_h.Shoko.Writes);
    }

    // ---- a movie library Shoko knows nothing of ------------------------------------------------------------

    [Fact]
    public async Task AMovieLibraryWithoutAnyMatchGetsOneRow()
    {
        AddFilm("film1", ["/plex/films/f1.mkv"]);
        AddFilm("film2", ["/plex/films/f2.mkv"], Play);

        var result = await _h.Run();

        Assert.Equal([("library_without_match", "Films", "id 7")], LibraryRows(result));
        Assert.Equal(2, Rows(result).Count(r => r["reason"] == "film_not_in_shoko"));
        Assert.Equal(3, result.Count(Status.Reported));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMovieLibraryWithOneMatchOrNoFilmsGetsNoSuchRow(bool withFilms)
    {
        if (withFilms)
        {
            AddKnownFilm();
            AddFilm("film2", ["/plex/films/f2.mkv"]);
        }

        var result = await _h.Run();

        Assert.Equal(withFilms ? ["film_not_in_shoko"] : [], Rows(result).Select(r => r["reason"]));
        Assert.Contains(7, _h.Plex.HistoryReads);
        Assert.Equal(2, _h.Plex.Reads);
    }

    [Fact]
    public async Task FilmsWithoutAPathSayNothingAboutTheLibrary()
    {
        AddFilm("film1", []);
        Assert.Empty(LibraryRows(await _h.Run()));

        // Beside a film that has one they change nothing either.
        AddFilm("film2", ["/plex/films/f2.mkv"]);
        Assert.Equal([("library_without_match", "Films", "id 7")], LibraryRows(await _h.Run()));
    }

    [Fact]
    public async Task ATvLibraryWithoutAMatchGetsNoSuchRow()
    {
        _h.AddItem("rk1", "/plex/a/e1.mkv");

        var result = await _h.Run();

        Assert.Equal(["no_shoko_match"], Rows(result).Select(r => r["reason"]));
    }

    // ---- a movie library that is not confirmed --------------------------------------------------------------

    /// <summary>Film <c>film2</c>, unplayed in Plex and watched on AniDB: R1.</summary>
    private void AddFilmWatchedOnAniDb()
    {
        _h.Shoko.MyList.Add(Ml(1012, 112, "2026-01-05T10:00:00+00:00"));
        _h.AddFile(12, 1012, 112, "/shoko/films/f2.mkv");
        AddFilm("film2", ["/plex/films/f2.mkv"]);
    }

    /// <summary>Rule, status and detail of the rows about a film or episode, by rule.</summary>
    private static List<(string Rule, string Status, string Detail)> ItemRows(RunResult result) =>
        [.. Rows(result).Where(r => r["rating_key"] != "").Select(r => (r["rule"], r["status"], r["detail"])).Order()];

    private void AssertNothingWritten()
    {
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Empty(_h.Shoko.Syncs);
        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Empty(_h.LedgerRows());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a file edited by hand can hold no list at all
    public async Task AnUnconfirmedMovieLibraryIsNotWritten(bool noList)
    {
        _h.Rules.ConfirmedSections = noList ? null! : [];
        AddKnownFilm(Play);
        AddFilmWatchedOnAniDb();

        var result = await _h.Run();

        AssertNothingWritten();
        Assert.Equal(
            [("R1", "skipped", "library_not_confirmed"), ("R2", "skipped", "library_not_confirmed")], ItemRows(result));
        Assert.Equal([("library_not_confirmed", "Films", "id 7")], LibraryRows(result));
        Assert.Empty(Warnings()); // it would repeat on every poll
    }

    [Fact]
    public async Task ADryRunListsWhatAnUnconfirmedLibraryWouldDo()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);
        AddFilmWatchedOnAniDb();

        var result = await _h.Run(apply: false);

        AssertNothingWritten();
        Assert.Equal([("R1", "dry_run", ""), ("R2", "dry_run", "")], ItemRows(result));
        Assert.Equal([("library_not_confirmed", "Films", "id 7")], LibraryRows(result));
    }

    [Fact]
    public async Task APairedUsersFilmIsHeldBackToo()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm();
        _h.MapUser();
        _h.AddUserPlay("film1", PartnerPlay);

        var result = await _h.Run();

        AssertNothingWritten();
        Assert.Equal([("R2", "skipped", "library_not_confirmed")], ItemRows(result));
    }

    [Fact]
    public async Task APairedUsersRewatchOfAHeldBackFilmIsNotWritten()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm();
        _h.MapUser();
        _h.AddUserPlay("film1", PartnerPlay);
        _h.Shoko.UserEpisodes[2] = [new EpisodeWatch(111, Ts("2026-01-05T10:00:00+00:00"))]; // watched in another file

        var result = await _h.Run();

        AssertNothingWritten();
        Assert.Equal([("R3", "skipped", "library_not_confirmed")], ItemRows(result));
    }

    [Fact]
    public async Task AnEpisodeWatchedAfterAHeldBackFilmWaitsForIt()
    {
        // Another file of the film's AniDB episode is in the TV library, and was played after the film.
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);
        _h.NewWatch(eid: 111, play: PartnerPlay);

        var held = await _h.Run();

        AssertNothingWritten(); // its play as the first watch would be a wrong date
        Assert.Equal(
            [("R2", "skipped", "library_not_confirmed"), ("R3", "skipped", "library_not_confirmed")], ItemRows(held));

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([(11, Ts(Play)), (1, Ts(PartnerPlay))], _h.Shoko.Writes);
    }

    [Fact]
    public async Task AnEpisodeWatchedBeforeAHeldBackFilmIsWritten()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(PartnerPlay);
        _h.NewWatch(eid: 111, play: Play);

        var held = await _h.Run();

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
        Assert.Equal([("R2", "applied", ""), ("R3", "skipped", "library_not_confirmed")], ItemRows(held));

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([(1, Ts(Play)), (11, Ts(PartnerPlay))], _h.Shoko.Writes);
    }

    [Fact]
    public async Task ARewatchOfAHeldBackFilmIsNotWritten()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);
        _h.Shoko.MyList.Add(Ml(1099, 111, "2026-01-05T10:00:00+00:00")); // an older release, watched

        var result = await _h.Run();

        AssertNothingWritten();
        Assert.Equal([("R3", "skipped", "library_not_confirmed")], ItemRows(result));
    }

    [Fact]
    public async Task AnAlreadyWatchedManualLinkOfAHeldBackFilmIsNotSynced()
    {
        AddKnownFilm(Play);
        _h.Shoko.Files[11] = _h.Shoko.Files[11] with { AniDBFileId = null, ManualLink = true };
        _h.Shoko.Stats[11] = new ShokoUserStats(1, Ts(Play));
        _h.Rules.ConfirmedSections = [];

        await _h.Run();
        AssertNothingWritten();

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([11], _h.Shoko.Syncs);
    }

    [Fact]
    public async Task ATvLibraryNeedsNoConfirmation()
    {
        _h.Rules.ConfirmedSections = [];
        _h.NewWatch();

        var result = await _h.Run();

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
        Assert.Equal([("library_not_confirmed", "Films", "id 7")], LibraryRows(result));
    }

    [Fact]
    public async Task AHeldBackFilmDoesNotUseTheWriteCap()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);
        _h.NewWatch();

        await _h.Run(limit: 1);

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
    }

    [Theory]
    [InlineData(Play, PartnerPlay)]
    [InlineData(PartnerPlay, Play)]
    public async Task AFileAlsoInATvLibraryIsHeldBackWithItsFilm(string filmPlay, string episodePlay)
    {
        _h.Rules.ConfirmedSections = [4];
        AddKnownFilm(filmPlay);
        _h.AddItem("rk1", "/plex/films/f1.mkv", views: 1, last: episodePlay);
        _h.AddPlay("rk1", episodePlay);

        var result = await _h.Run();

        AssertNothingWritten();
        Assert.Equal([("R2", "skipped", "library_not_confirmed")], ItemRows(result));
    }

    [Fact]
    public async Task AConfirmedLibraryIsWrittenByTheNextRun()
    {
        _h.Rules.ConfirmedSections = [4];
        AddKnownFilm(Play);
        await _h.Run();
        AssertNothingWritten();

        _h.Rules.ConfirmedSections.Add(7);
        var result = await _h.Run();
        await _h.Run();

        Assert.Equal([(11, Ts(Play))], _h.Shoko.Writes);
        Assert.Empty(LibraryRows(result));
    }

    [Theory]
    [InlineData(OtherServer, Server)] // the address was changed in Shoko's settings, without the picker
    [InlineData("http://PLEX:32400", Server)]
    [InlineData("", "")] // no address confirms nothing
    [InlineData(null, null)] // a file edited by hand can hold no value
    [InlineData(Server, null)]
    public async Task ALibraryConfirmedForAnotherServerIsNotWritten(string? address, string? confirmed)
    {
        _h.Config.PlexUrl = address!;
        _h.Rules.ConfirmedServer = confirmed!;
        AddKnownFilm(Play);
        AddFilmWatchedOnAniDb();

        var result = await _h.Run();

        AssertNothingWritten();
        Assert.Equal(
            [("R1", "skipped", "library_not_confirmed"), ("R2", "skipped", "library_not_confirmed")], ItemRows(result));
        Assert.Equal([("library_not_confirmed", "Films", "id 7")], LibraryRows(result));
    }

    [Fact]
    public async Task ATvLibraryIsWrittenAtAnotherServerWithoutConfirmation()
    {
        _h.Config.PlexUrl = OtherServer;
        AddKnownFilm(Play);
        _h.NewWatch();

        await _h.Run();

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
    }

    [Fact]
    public async Task ARewatchBehindAHeldBackFilmNamesTheLibrary()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);
        _h.Shoko.MyList.Add(Ml(1012, 111));
        _h.AddFile(12, 1012, 111, "/shoko/films/f1-4k.mkv");
        AddFilm("film2", ["/plex/films/f1-4k.mkv"], PartnerPlay);

        var held = await _h.Run();
        var planned = await _h.Run(apply: false);

        AssertNothingWritten();
        Assert.Equal(
            [("R2", "skipped", "library_not_confirmed"), ("R3", "skipped", "library_not_confirmed")], ItemRows(held));
        Assert.Equal([("R2", "dry_run", ""), ("R3", "dry_run", "")], ItemRows(planned));
    }

    [Fact]
    public async Task AnUnreadableLedgerRowDoesNotHideThatTheLibraryIsNotConfirmed()
    {
        _h.NewWatch();
        await _h.Run();
        _h.ExecLedger("UPDATE actions SET when_ts = 'yesterday'");
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);

        var held = await _h.Run(scope: OnlyFilm1);
        var planned = await _h.Run(apply: false, scope: OnlyFilm1);

        Assert.Equal([("R2", "skipped", "library_not_confirmed")], ItemRows(held));
        Assert.Equal([("R2", "skipped", "ledger_row_unreadable")], ItemRows(planned)); // a dry run lists what it always did
    }

    // ---- plays after a held one -----------------------------------------------------------------------------

    private const string Earlier = "2026-01-05T10:00:00+00:00";
    private const string LaterPlay = "2026-02-14T20:00:00+00:00";
    private static readonly (string, string, string) HeldR3 = ("R3", "skipped", "library_not_confirmed");

    /// <summary>AniDB episode 111, watched in an older release. The film and Shoko file 1 (TV item rk1) are files of it.</summary>
    private void AddRewatches(string filmPlay, string episodePlay)
    {
        _h.Rules.ConfirmedSections = [];
        _h.Shoko.MyList.Add(Ml(1099, 111, Earlier));
        AddKnownFilm(filmPlay);
        _h.NewWatch(eid: 111, play: episodePlay);
    }

    /// <summary>The same for a paired user (Shoko user 2); the owner has watched nothing.</summary>
    private void AddUserRewatches(string filmPlay, string episodePlay)
    {
        _h.Rules.ConfirmedSections = [];
        _h.MapUser();
        _h.Shoko.UserEpisodes[2] = [new EpisodeWatch(111, Ts(Earlier))];
        AddKnownFilm();
        _h.Shoko.MyList.Add(Ml(12345, 111));
        _h.AddFile(1, 12345, 111, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv");
        _h.AddUserPlay("film1", filmPlay);
        _h.AddUserPlay("rk1", episodePlay);
    }

    [Theory]
    [InlineData("full", 2)]
    [InlineData("rating key", 1)]
    [InlineData("file", 1)]
    [InlineData("quick action", 1)]
    public async Task ARewatchAfterAHeldBackFilmWaitsForItWhateverTheRunCovers(string covers, int rows)
    {
        // Written now, the later play would become the date after which plays count, and the film's would be lost.
        AddRewatches(Play, PartnerPlay);
        if (covers == "quick action")
        {
            // File 1 also has episode 112, which the film does not have.
            _h.Shoko.MyList.AddRange([Ml(12345, 112), Ml(1098, 112, Earlier)]);
            _h.Shoko.Files[1] = _h.Shoko.Files[1] with { EpisodeIds = new[] { 111, 112 } };
        }
        var scope = covers switch
        {
            "rating key" => new RunScope(RatingKeys: new HashSet<string> { "rk1" }),
            "file" => new RunScope(FileId: 1),
            "quick action" => new RunScope(Eids: new HashSet<int> { 112 }),
            _ => RunScope.Full,
        };

        var held = await _h.Run(scope: scope);
        var planned = await _h.Run(apply: false, scope: scope);

        AssertNothingWritten();
        Assert.Equal(Enumerable.Repeat(HeldR3, rows), ItemRows(held));
        // With the library confirmed, a run that leaves the film out still has to wait for its play.
        Assert.Equal(
            covers == "full" ? [("R3", "dry_run", ""), ("R3", "dry_run", "")] : [("R3", "skipped", "prerequisite_not_applied")],
            ItemRows(planned));

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([(11, Ts(Play)), (1, Ts(PartnerPlay))], _h.Shoko.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APairedUsersRewatchAfterTheirHeldBackFilmWaitsForIt(bool onlyTheEpisode)
    {
        AddUserRewatches(Play, PartnerPlay);
        var scope = onlyTheEpisode ? new RunScope(RatingKeys: new HashSet<string> { "rk1" }, PlexAccountId: 20) : RunScope.Full;

        var held = await _h.Run(scope: scope);

        AssertNothingWritten();
        Assert.Equal(Enumerable.Repeat(HeldR3, onlyTheEpisode ? 1 : 2), ItemRows(held));

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([(2, 11, Ts(Play)), (2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
    }

    [Fact]
    public async Task AnEpisodeBehindAHeldBackFilmsFirstWatchIsHeldInItsOwnRunToo()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);
        _h.NewWatch(eid: 111, play: PartnerPlay);

        var held = await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk1" }));

        AssertNothingWritten();
        Assert.Equal([HeldR3], ItemRows(held));
    }

    [Fact]
    public async Task ARewatchBeforeAHeldBackFilmIsWritten()
    {
        AddRewatches(PartnerPlay, Play);

        await _h.Run();
        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([(1, Ts(Play)), (11, Ts(PartnerPlay))], _h.Shoko.Writes);
    }

    [Fact]
    public async Task ARewatchAtTheSameTimeAsAHeldBackFilmIsWritten()
    {
        AddRewatches(Play, Play); // the episode gets the date it would get from the film

        await _h.Run();

        Assert.Equal([(1, Ts(Play))], _h.Shoko.Writes);
    }

    [Fact]
    public async Task ARewatchWaitsForAHeldBackFilmOfTheSameTimeThatHasAnotherEpisodeToo()
    {
        AddRewatches(Play, Play);
        _h.Shoko.MyList.AddRange([Ml(1011, 112), Ml(1098, 112, Earlier)]);
        _h.Shoko.Files[11] = _h.Shoko.Files[11] with { EpisodeIds = new[] { 111, 112 } };

        var held = await _h.Run();

        AssertNothingWritten();
        Assert.Equal([HeldR3, HeldR3], ItemRows(held));

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([(11, Ts(Play)), (1, Ts(Play))], _h.Shoko.Writes);
    }

    [Fact]
    public async Task AHeldBackFilmHoldsNoOtherEpisodeAndNoOtherUser()
    {
        AddRewatches(Play, PartnerPlay);
        _h.NewWatch(shokoId: 2, fid: 222, key: "rk2", play: LaterPlay); // episode 50
        _h.MapUser();
        _h.Shoko.UserEpisodes[2] = [new EpisodeWatch(111, Ts(Earlier))];
        _h.AddUserPlay("rk1", LaterPlay);

        await _h.Run();

        Assert.Equal([(2, Ts(LaterPlay))], _h.Shoko.Writes);
        Assert.Equal([(2, 1, Ts(LaterPlay))], _h.Shoko.UserWrites);
    }

    [Fact]
    public async Task AFilmTheLedgerHasAsWrittenHoldsNothingBack()
    {
        AddUserRewatches(Play, PartnerPlay);
        _h.Rules.ConfirmedSections = [7];
        await _h.Run(scope: OnlyFilm1);
        Assert.Equal([(2, 11, Ts(Play))], _h.Shoko.UserWrites);
        _h.Shoko.UserStats.Clear(); // unmarked in Shoko since, so it is planned again

        _h.Rules.ConfirmedSections = [];
        var result = await _h.Run();

        Assert.Equal([(2, 11, Ts(Play)), (2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Equal([("R3", "applied", ""), ("R3", "skipped_ledger", "")], ItemRows(result));
    }

    [Fact]
    public async Task ARewatchThatWaitsHoldsTheOnesAfterItToo()
    {
        // File 1 has episodes 111 and 112 and waits for the film (111). Were file 2 (112) written now, its later date
        // would lose the play of file 1.
        AddRewatches(Play, PartnerPlay);
        _h.Shoko.MyList.AddRange([Ml(12345, 112), Ml(1098, 112, Earlier)]);
        _h.Shoko.Files[1] = _h.Shoko.Files[1] with { EpisodeIds = new[] { 111, 112 } };
        _h.NewWatch(shokoId: 2, fid: 222, eid: 112, key: "rk2", play: LaterPlay);

        var held = await _h.Run();

        AssertNothingWritten();
        Assert.Equal([HeldR3, HeldR3, HeldR3], ItemRows(held));

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([(11, Ts(Play)), (1, Ts(PartnerPlay)), (2, Ts(LaterPlay))], _h.Shoko.Writes);
    }

    [Fact]
    public async Task ARewatchWaitsForAHeldBackFilmThatNeedsSeveralFirstWatches()
    {
        // The film has both episodes, and its play is only reported until their first watches are written.
        _h.Rules.ConfirmedSections = [];
        _h.NewWatch(shokoId: 1, fid: 201, eid: 111, key: "rk1", play: "2026-02-01T20:00:00+00:00");
        _h.NewWatch(shokoId: 2, fid: 202, eid: 112, key: "rk2", play: "2026-02-02T20:00:00+00:00");
        _h.NewWatch(shokoId: 3, fid: 203, eid: 112, key: "rk3", play: "2026-02-03T20:00:00+00:00");
        AddKnownFilm(Play);
        _h.Shoko.MyList.Add(Ml(1011, 112));
        _h.Shoko.Files[11] = _h.Shoko.Files[11] with { EpisodeIds = new[] { 111, 112 } };
        _h.NewWatch(shokoId: 4, fid: 204, eid: 111, key: "rk4", play: LaterPlay);

        var held = await _h.Run();

        Assert.Contains(("R3", "reported", ""), ItemRows(held));
        Assert.Contains(HeldR3, ItemRows(held));
        Assert.Equal([1, 2, 3], _h.Shoko.Writes.Select(w => w.FileId));

        _h.Rules.ConfirmedSections = [7];
        await _h.Run();
        Assert.Equal([1, 2, 3, 11, 4], _h.Shoko.Writes.Select(w => w.FileId));
    }

    private static RunScope OnlyFilm1 => new(RatingKeys: new HashSet<string> { "film1" });

    // ---- quick actions -------------------------------------------------------------------------------------

    [Fact]
    public async Task AQuickActionRunHasNoLibraryRows()
    {
        _h.Plex.Sections = [Tv];

        var result = await _h.Run(scope: new RunScope(Eids: new HashSet<int> { 50 }), source: RunSources.QuickAction);

        Assert.Empty(result.Counts);
        Assert.Empty(Rows(result));
    }

    [Fact]
    public async Task AQuickActionRunHasNoRowForALibraryWithoutAMatch()
    {
        AddFilm("film1", ["/plex/films/f1.mkv"], Play);

        var result = await _h.Run(scope: new RunScope(Eids: new HashSet<int> { 50 }), source: RunSources.QuickAction);

        Assert.Empty(result.Counts);
        Assert.Empty(Rows(result));
    }

    [Fact]
    public async Task AQuickActionRunHasNoRowForAnUnconfirmedLibrary()
    {
        _h.Rules.ConfirmedSections = [];
        AddKnownFilm(Play);

        var nothing = await _h.Run(scope: new RunScope(Eids: new HashSet<int> { 50 }), source: RunSources.QuickAction);
        var film = await _h.Run(scope: new RunScope(Eids: new HashSet<int> { 111 }), source: RunSources.QuickAction);

        Assert.Empty(nothing.Counts);
        Assert.Empty(Rows(nothing));
        Assert.Equal([("R2", "skipped", "library_not_confirmed")], ItemRows(film));
        Assert.Empty(LibraryRows(film));
        AssertNothingWritten();
    }
}
