using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Whole runs with a TV library (4) and a movie library (7) selected.</summary>
public sealed class MovieLibraryRunTests : IDisposable
{
    private const string Play = "2026-02-10T20:00:00+00:00";
    private const string PartnerPlay = "2026-02-12T20:00:00+00:00";

    private static readonly PlexSection Tv = new(4, "Anime", "show");

    private readonly RunnerHarness _h = new();

    public MovieLibraryRunTests()
    {
        _h.Plex.Sections = [Tv, new(7, "Films", "movie")];
        _h.Rules.PlexSections = [4, 7];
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
    public async Task ATvLibraryWithoutAMatchGetsNoSuchRow()
    {
        _h.AddItem("rk1", "/plex/a/e1.mkv");

        var result = await _h.Run();

        Assert.Equal(["no_shoko_match"], Rows(result).Select(r => r["reason"]));
    }

    // ---- quick actions -------------------------------------------------------------------------------------

    [Fact]
    public async Task AQuickActionRunHasNoLibraryRows()
    {
        _h.Plex.Sections = [Tv];

        var result = await _h.Run(scope: new RunScope(Eids: new HashSet<int> { 50 }), source: RunSources.QuickAction);

        Assert.Empty(result.Counts);
        Assert.Empty(Rows(result));
    }
}
