using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Whole runs with several releases of an AniDB episode that was watched before, each played again. Once a later play is
/// written, an earlier one no longer counts as a re-watch, so the later one has to wait for it.
/// </summary>
public sealed class WatchDateOrderRunTests : IDisposable
{
    private const string Before = "2026-01-05T10:00:00+00:00";
    private const string First = "2026-02-10T20:00:00+00:00";
    private const string Second = "2026-02-12T20:00:00+00:00";
    private const string Third = "2026-02-14T20:00:00+00:00";
    private const int Partner = 2;

    private static readonly (string, string, string) Applied = ("R3", "applied", "");
    private static readonly (string, string, string) Waits = ("R3", "skipped", "prerequisite_not_applied");
    private static readonly (string, string, string) Failed = ("R3", "failed", "saving failed");

    private readonly RunnerHarness _h = new();

    public void Dispose() => _h.Dispose();

    /// <summary>An older release of the episode, watched in January by the owner, or by the paired user only.</summary>
    private void WatchedBefore(int eid, bool partner = false)
    {
        if (!partner)
        {
            _h.Shoko.MyList.Add(Ml(9000 + eid, eid, Before));
            return;
        }
        if (_h.Rules.UserMappings.Count == 0)
            _h.MapUser(shokoUser: Partner);
        if (!_h.Shoko.UserEpisodes.TryGetValue(Partner, out var episodes))
            _h.Shoko.UserEpisodes[Partner] = episodes = [];
        episodes.Add(new EpisodeWatch(eid, Ts(Before)));
    }

    /// <summary>Shoko file <paramref name="id"/>, item rk<c>id</c>, played by the owner or by the paired user only.</summary>
    private void Release(int id, string play, int[] eids, bool partner = false)
    {
        _h.Shoko.MyList.AddRange(eids.Select(eid => Ml(1000 + id, eid)));
        _h.AddFile(id, 1000 + id, eids[0], $"/shoko/a/r{id}.mkv");
        _h.Shoko.Files[id] = _h.Shoko.Files[id] with { EpisodeIds = eids };
        _h.AddItem($"rk{id}", $"/plex/a/r{id}.mkv", views: partner ? 0 : 1);
        if (partner)
            _h.AddUserPlay($"rk{id}", play);
        else
            _h.AddPlay($"rk{id}", play);
    }

    /// <summary>File 11 (episode 111) was played first, then file 1, which has episode 112 too.</summary>
    private void TwoRewatches(bool partner = false, string firstPlay = First, string secondPlay = Second)
    {
        WatchedBefore(111, partner);
        WatchedBefore(112, partner);
        Release(11, firstPlay, [111], partner);
        Release(1, secondPlay, [111, 112], partner);
    }

    /// <summary>A run, after which Shoko shows what was written for the paired user. The owner's writes are in the ledger.</summary>
    private async Task<RunResult> Run(bool apply = true, RunScope? scope = null)
    {
        var result = await _h.Run(apply, scope: scope);
        foreach (var (user, file, when) in _h.Shoko.UserWrites)
            _h.Shoko.UserStats[(user, file)] = new ShokoUserStats(1, when);
        return result;
    }

    private static RunScope Only(string key) => new(RatingKeys: new HashSet<string> { key });

    private List<(int File, DateTimeOffset When)> Written(bool partner = false) =>
        partner ? [.. _h.Shoko.UserWrites.Select(w => (w.FileId, w.When))] : _h.Shoko.Writes;

    /// <summary>The rows in the order the run decided them.</summary>
    private static List<(string Rule, string Status, string Detail)> Rows(RunResult result) =>
        [.. RunnerHarness.Rows(result).Select(r => (r["rule"], r["status"], r["detail"]))];

    private void FailWrite(int file) => _h.Shoko.ThrowOnWrite[file] = new ShokoException("saving failed");

    // ---- the two ways an earlier play was lost -----------------------------------------------------------------

    [Theory]
    [InlineData("rating key", false)]
    [InlineData("rating key", true)]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("quick action", false)]
    [InlineData("quick action", true)]
    public async Task ARunThatLeavesTheEarlierPlayOutDoesNotWriteTheLaterOne(string covers, bool partner)
    {
        TwoRewatches(partner);
        var scope = covers switch
        {
            "file" => new RunScope(FileId: 1),
            "quick action" => new RunScope(Eids: new HashSet<int> { 112 }),
            _ => Only("rk1"),
        };

        var scoped = await Run(scope: scope);

        Assert.Empty(Written(partner));
        Assert.Equal([Waits], Rows(scoped));

        await Run();
        Assert.Equal([(11, Ts(First)), (1, Ts(Second))], Written(partner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaterPlayWaitsWhileTheWriteOfTheEarlierOneFails(bool partner)
    {
        TwoRewatches(partner);
        FailWrite(11);

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal([Failed, Waits], Rows(await Run()));
            Assert.Empty(Written(partner));
        }

        _h.Shoko.ThrowOnWrite.Clear();
        await Run();
        Assert.Equal([(11, Ts(First)), (1, Ts(Second))], Written(partner));
    }

    // ---- which outcomes of the earlier play make the later one wait --------------------------------------------

    [Fact]
    public async Task ALaterPlayWaitsForOneOverTheCap()
    {
        TwoRewatches();
        Release(2, Third, [111]);
        _h.Config.MaxWrites = 1;

        Assert.Equal([Applied, ("R3", "capped", ""), Waits], Rows(await Run()));
        await Run();
        await Run();

        Assert.Equal([(11, Ts(First)), (1, Ts(Second)), (2, Ts(Third))], Written());
    }

    [Fact]
    public async Task ALaterPlayWaitsForAFileThatChangedInShokoOnlyWhileItIsPlanned()
    {
        TwoRewatches();
        _h.Shoko.GoneAfterRead.Add(11);

        Assert.Equal([("R3", "failed", "shoko_changed"), Waits], Rows(await Run()));

        _h.Shoko.Files.Remove(11); // the next run sees that it is gone
        await Run();
        Assert.Equal([(1, Ts(Second))], Written());
    }

    [Fact]
    public async Task AnEarlierPlayOfAFileShokoAlreadyHasWatchedHoldsNothingBack()
    {
        TwoRewatches();
        _h.Shoko.Stats[11] = new ShokoUserStats(1, Ts(Before)); // the file never gets the date of this play

        var result = await Run();

        Assert.Equal([("R3", "skipped", "shoko_already_watched"), Applied], Rows(result));
        Assert.Equal([(1, Ts(Second))], Written());
    }

    [Fact]
    public async Task AFirstWatchShokoAlreadyHasStillHoldsBackTheRewatchThatDependsOnIt()
    {
        Release(11, First, [111]);
        Release(1, Second, [111]);
        _h.Shoko.Stats[11] = new ShokoUserStats(1, Ts(Before));

        var result = await Run();

        Assert.Equal([("R2", "skipped", "shoko_already_watched"), Waits], Rows(result));
        Assert.Empty(Written());
    }

    [Fact]
    public async Task AnEarlierPlayTheLedgerHasAsWrittenHoldsNothingBack()
    {
        TwoRewatches(partner: true);
        await Run(scope: Only("rk11"));
        _h.Shoko.UserStats.Clear(); // unmarked in Shoko since, so it is planned again and never written again

        await Run(scope: Only("rk1"));

        Assert.Equal([(11, Ts(First)), (1, Ts(Second))], Written(partner: true));
    }

    // ---- what does not wait ------------------------------------------------------------------------------------

    [Fact]
    public async Task AnEarlierPlayIsWrittenByItsOwnRun()
    {
        TwoRewatches();

        await Run(scope: Only("rk11"));
        Assert.Equal([(11, Ts(First))], Written());

        await Run(scope: Only("rk1"));
        Assert.Equal([(11, Ts(First)), (1, Ts(Second))], Written());
    }

    [Fact]
    public async Task APlayAtTheSameTimeDoesNotWait()
    {
        TwoRewatches(secondPlay: First); // the episode gets the date it would get from file 11

        await Run(scope: Only("rk1"));

        Assert.Equal([(1, Ts(First))], Written());
    }

    [Fact]
    public async Task OtherEpisodesAndOtherUsersDoNotWait()
    {
        TwoRewatches();
        WatchedBefore(113);
        Release(2, Third, [113]);
        WatchedBefore(111, partner: true);
        WatchedBefore(112, partner: true);
        _h.AddUserPlay("rk1", Third);
        FailWrite(11);

        var result = await Run();

        Assert.Equal([Failed, Waits, Applied, Applied], Rows(result));
        Assert.Equal([(2, Ts(Third))], Written());
        Assert.Equal([(1, Ts(Third))], Written(partner: true));
    }

    // ---- a play that waits is itself waited for ----------------------------------------------------------------

    [Fact]
    public async Task APlayThatWaitsHoldsBackTheLaterOnesOfItsOtherEpisode()
    {
        TwoRewatches();
        Release(2, Third, [112]); // shares no episode with file 11
        FailWrite(11);

        Assert.Equal([Failed, Waits, Waits], Rows(await Run()));
        Assert.Equal([Waits], Rows(await Run(scope: Only("rk2"))));
        Assert.Empty(Written());

        _h.Shoko.ThrowOnWrite.Clear();
        await Run();
        Assert.Equal([(11, Ts(First)), (1, Ts(Second)), (2, Ts(Third))], Written());
    }

    // ---- dry runs ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADryRunListsWhatAnApplyRunOfTheSameScopeWouldDo(bool partner)
    {
        TwoRewatches(partner);
        (string, string, string) planned = ("R3", "dry_run", "");

        Assert.Equal([Waits], Rows(await Run(apply: false, scope: Only("rk1"))));
        Assert.Equal([planned], Rows(await Run(apply: false, scope: Only("rk11"))));
        Assert.Equal([planned, planned], Rows(await Run(apply: false)));
        Assert.Empty(Written(partner));
    }

    // ---- one release per episode -------------------------------------------------------------------------------

    [Fact]
    public async Task WithOneFilePerEpisodeNothingWaits()
    {
        WatchedBefore(112);
        Release(1, First, [111]);
        Release(2, Second, [112]);
        Release(3, Third, [113]);
        FailWrite(1);

        Assert.Equal([("R2", "applied", "")], Rows(await Run(scope: Only("rk3"))));
        Assert.Equal([("R2", "failed", "saving failed"), Applied], Rows(await Run()));

        Assert.Equal([(3, Ts(Third)), (2, Ts(Second))], Written());
    }
}
