using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Whole runs with other Plex accounts paired to their own Shoko users.</summary>
public sealed class MappedUserRunTests : IDisposable
{
    private const string OwnerPlay = "2026-02-10T20:00:00+00:00";
    private const string PartnerPlay = "2026-02-12T20:00:00+00:00";
    private const string KidPlay = "2026-02-14T20:00:00+00:00";

    private readonly RunnerHarness _h = new();
    private readonly TempDirectory _tmp = new();

    public void Dispose()
    {
        _h.Dispose();
        _tmp.Dispose();
    }

    /// <summary>File <paramref name="id"/> of its own episode with Plex item rk<c>id</c>, which the owner has not played.</summary>
    private void Unplayed(int id)
    {
        _h.Shoko.MyList.Add(Ml(1000 + id, 100 + id));
        _h.AddFile(id, 1000 + id, 100 + id, $"/shoko/u/e{id}.mkv");
        _h.AddItem($"rk{id}", $"/plex/u/e{id}.mkv");
    }

    private void MapKid() => _h.MapUser(30, "kid", 3);

    private static List<(string Rule, string Status, string Reason, string Detail)> Rows(RunResult result) =>
        [.. RunnerHarness.Rows(result).Select(r => (r["rule"], r["status"], r["reason"], r["detail"]))];

    private List<string> Warnings() => [.. _h.Log.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message)];

    private void AssertNoNameIsLogged() =>
        Assert.DoesNotContain(_h.Log.Entries, e => e.Message.Contains("partner") || e.Message.Contains("kid"));

    // ---- no pairs ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("empty")]
    [InlineData("null list")]
    [InlineData("null entry")]
    public async Task WithoutPairsNothingNewIsAsked(string stored)
    {
        _h.NewWatch();
        if (stored == "null list")
            _h.Rules.UserMappings = null!;
        else if (stored == "null entry")
            _h.Rules.UserMappings.Add(null!);

        var result = await _h.Run();

        Assert.Equal([("R2", "applied", "new_watch", "")], Rows(result));
        Assert.Empty(result.LeftOutUsers);
        Assert.Empty(_h.Plex.AccountReads);
        Assert.Equal((0, 0), (_h.Shoko.UserListReads, _h.Shoko.UserReads));
    }

    [Fact]
    public async Task ANullEntryBesideAPairIsIgnored()
    {
        Unplayed(1);
        _h.Rules.UserMappings.Add(null!);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);

        var result = await _h.Run();

        Assert.Empty(result.LeftOutUsers);
        Assert.Single(_h.Shoko.UserWrites);
    }

    // ---- whose watch it is ---------------------------------------------------------------------------------

    [Fact]
    public async Task AMappedPlayIsWrittenForThatUserOnly()
    {
        Unplayed(1);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);

        var result = await _h.Run();

        Assert.Equal([(2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Equal([("R2", "applied", "new_watch", "")], Rows(result));
        AssertNoNameIsLogged();
    }

    [Fact]
    public async Task AMappedUsersLedgerRowHoldsNoneOfTheOwnersMyListState()
    {
        _h.NewWatch();
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);

        await _h.Run();

        var rows = _h.LedgerRows();
        Assert.Equal(["set_file_watched", "set_user_file_watched"], rows.Select(r => r.Kind));
        Assert.Contains("\"anidb_state\": \"HDD\"", rows[0].Before);
        Assert.Contains("\"anidb_state\": null", rows[1].Before);
        Assert.Contains("\"anidb_viewdate\": null", rows[1].Before);
    }

    [Fact]
    public async Task AnExistingWatchOfTheMappedUserIsReadFromThatUserAndKept()
    {
        // The owner has nothing on the file; the partner's own watch appears between planning and writing.
        Unplayed(1);
        Unplayed(2);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);
        _h.AddUserPlay("rk2", PartnerPlay);
        _h.Shoko.OnWrite = _ => _h.Shoko.UserStats[(2, 2)] = new ShokoUserStats(1, Ts(OwnerPlay));

        var result = await _h.Run();

        Assert.Equal([(2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Contains(("R2", "skipped", "new_watch", "shoko_already_watched"), Rows(result));
    }

    [Fact]
    public async Task TheSameEpisodePlayedByBothGetsEachTheirOwnDate()
    {
        using var alone = new RunnerHarness();
        alone.NewWatch(play: OwnerPlay);
        _h.NewWatch(play: OwnerPlay);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);

        var withPair = RunnerHarness.Rows(await _h.Run());

        Assert.Equal([(1, Ts(OwnerPlay))], _h.Shoko.Writes);
        Assert.Equal([(2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        var owner = Assert.Single(RunnerHarness.Rows(await alone.Run()));
        Assert.Equal(2, withPair.Count);
        Assert.Equal(owner, withPair[0]);

        await _h.Run();

        Assert.Single(_h.Shoko.Writes);
        Assert.Single(_h.Shoko.UserWrites);
        Assert.Empty(_h.Plex.Scrobbles);
    }

    [Fact]
    public async Task APartnersWatchNeverMarksPlexPlayed()
    {
        Unplayed(1);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);
        await _h.Run();
        Assert.Single(_h.Shoko.UserWrites);

        var next = await _h.Run();

        Assert.DoesNotContain(RunnerHarness.Rows(next), r => r["kind"] == "mark_plex_played");
        Assert.Empty(_h.Plex.Scrobbles);
    }

    [Fact]
    public async Task APartnersWatchDoesNotMoveTheOwnersRewatchCutoff()
    {
        // The owner watched another release of episode 50 in January; the partner played this file later than the owner.
        _h.NewWatch(play: OwnerPlay);
        _h.Shoko.MyList.Add(Ml(999, 50, "2026-01-05T10:00:00+00:00"));
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);
        var ownersPlays = _h.Plex.History["rk1"];
        _h.Plex.History.Remove("rk1");
        await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Single(_h.Shoko.UserWrites);
        _h.Plex.History["rk1"] = ownersPlays;

        var result = await _h.Run();

        Assert.Equal([(1, Ts(OwnerPlay))], _h.Shoko.Writes);
        Assert.Contains(("R3", "applied", "rewatch_new_release", ""), Rows(result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AManualLinkOfAMappedUserIsNotSyncedToAniDb(bool alreadyWatched)
    {
        foreach (var id in new[] { 1, 2 })
        {
            _h.AddItem($"rk{id}", $"/plex/m/e{id}.mkv");
            _h.Shoko.Files[id] = new ShokoVideoEntry(
                id, null, new[] { 50 + id }, true, new[] { $"/shoko/m/e{id}.mkv" }, Ts("2025-01-01T00:00:00+00:00"));
            _h.AddUserPlay($"rk{id}", PartnerPlay);
        }
        _h.MapUser();
        if (alreadyWatched) // the watch of file 2 appears after planning
            _h.Shoko.OnWrite = _ => _h.Shoko.UserStats[(2, 2)] = new ShokoUserStats(1, Ts(OwnerPlay));

        var result = await _h.Run();

        Assert.Equal(alreadyWatched ? 1 : 2, _h.Shoko.UserWrites.Count);
        Assert.Equal(alreadyWatched, Rows(result).Contains(("R2", "skipped", "new_watch", "shoko_already_watched")));
        Assert.Empty(_h.Shoko.Syncs);
        Assert.Empty(_h.Shoko.Writes);
    }

    // ---- order, limit and prerequisites ----------------------------------------------------------------------

    [Fact]
    public async Task TheOwnerGoesFirstAndAllShareTheLimit()
    {
        _h.Config.MaxWrites = 2;
        _h.NewWatch(play: OwnerPlay);
        _h.MapUser();
        MapKid();
        _h.AddUserPlay("rk1", PartnerPlay);
        _h.AddUserPlay("rk1", KidPlay, 30);
        var order = new List<string>();
        _h.Shoko.OnWrite = _ => order.Add($"{_h.Shoko.Writes.Count},{_h.Shoko.UserWrites.Count}");

        var result = await _h.Run();

        Assert.Equal(["0,0", "1,0"], order); // the owner's write is there before the partner's starts
        Assert.Equal([(2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Equal(["applied", "applied", "capped"], Rows(result).Select(r => r.Status));
        Assert.Equal("2026-02-14T20:00:00+00:00", RunnerHarness.Rows(result)[2]["when"]);
    }

    /// <summary>A second file of episode 50 beside the one of <see cref="RunnerHarness.NewWatch"/>, as item rk2.</summary>
    private void SecondRelease(string? ownerPlay)
    {
        _h.Shoko.MyList.Add(Ml(12346, 50));
        _h.AddFile(2, 12346, 50, "/shoko/a/e1b.mkv");
        _h.AddItem("rk2", "/plex/a/e1b.mkv", ownerPlay is null ? 0 : 1, ownerPlay);
        if (ownerPlay is not null)
            _h.AddPlay("rk2", ownerPlay);
    }

    [Fact]
    public async Task APrerequisiteOfAnotherUserDoesNotCount()
    {
        _h.NewWatch(play: OwnerPlay);
        SecondRelease(ownerPlay: KidPlay);
        _h.MapUser();
        _h.AddUserPlay("rk1", OwnerPlay);
        _h.AddUserPlay("rk2", PartnerPlay);
        _h.Shoko.FailUserWrites.Add((2, 1));

        var result = await _h.Run();

        Assert.Equal([1, 2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Equal(
            [
                ("R2", "applied", "new_watch", ""),
                ("R3", "applied", "rewatch_new_release", ""),
                ("R2", "failed", "new_watch", "saving watch data failed"),
                ("R3", "skipped", "rewatch_new_release", "prerequisite_not_applied"),
            ],
            Rows(result));
    }

    [Theory]
    [InlineData(true, "applied")]
    [InlineData(false, "dry_run")]
    public async Task APrerequisiteOfTheSameUserCounts(bool apply, string status)
    {
        Unplayed(1);
        _h.Shoko.MyList.Add(Ml(2001, 101));
        _h.AddFile(2, 2001, 101, "/shoko/u/e1b.mkv");
        _h.AddItem("rk2", "/plex/u/e1b.mkv");
        _h.MapUser();
        _h.AddUserPlay("rk1", OwnerPlay);
        _h.AddUserPlay("rk2", PartnerPlay);

        var result = await _h.Run(apply);

        Assert.Equal([("R2", status, "new_watch", ""), ("R3", status, "rewatch_new_release", "")], Rows(result));
        (int, int, DateTimeOffset)[] written = apply ? [(2, 1, Ts(OwnerPlay)), (2, 2, Ts(PartnerPlay))] : [];
        Assert.Equal(written, _h.Shoko.UserWrites);
    }

    [Fact]
    public async Task APrerequisiteOnlyTheOwnerWroteDoesNotCountForAUserWhoseOwnIsOutOfScope()
    {
        // Two Plex items show file 1. The scope names the one the owner played, so only the owner's R2 of file 1 runs.
        _h.NewWatch(play: OwnerPlay);
        _h.AddItem("rk1b", "/plex/a/e1.mkv");
        SecondRelease(ownerPlay: null);
        _h.MapUser();
        _h.AddUserPlay("rk1b", OwnerPlay);
        _h.AddUserPlay("rk2", PartnerPlay);

        var result = await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk1", "rk2" }));

        Assert.Equal([1], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Contains(("R3", "skipped", "rewatch_new_release", "prerequisite_not_applied"), Rows(result));
    }

    /// <summary>
    /// Three releases of episode 50, which was watched in January, played on 10, 20 and 15 February in the order of
    /// their rating keys.
    /// </summary>
    private void ThreeRewatchedReleases(Action<string, string> addPlay)
    {
        string[] plays = ["2026-02-10T20:00:00+00:00", "2026-02-20T20:00:00+00:00", "2026-02-15T20:00:00+00:00"];
        for (var id = 1; id <= plays.Length; id++)
        {
            _h.Shoko.MyList.Add(Ml(1000 + id, 50));
            _h.AddFile(id, 1000 + id, 50, $"/shoko/u/r{id}.mkv");
            _h.AddItem($"rk{id}", $"/plex/u/r{id}.mkv");
            addPlay($"rk{id}", plays[id - 1]);
        }
    }

    [Fact]
    public async Task AMappedUsersRewatchesOfOneEpisodeAreWrittenOldestFirst()
    {
        // Shoko copies each file date to the episode, so the newest play has to be written last.
        ThreeRewatchedReleases((key, when) => _h.AddUserPlay(key, when));
        _h.MapUser();
        _h.Shoko.UserEpisodes[2] = [new EpisodeWatch(50, Ts("2026-01-05T10:00:00+00:00"))];

        var result = await _h.Run();

        Assert.Equal(
            [
                (2, 1, Ts("2026-02-10T20:00:00+00:00")),
                (2, 3, Ts("2026-02-15T20:00:00+00:00")),
                (2, 2, Ts("2026-02-20T20:00:00+00:00")),
            ],
            _h.Shoko.UserWrites);
        Assert.All(Rows(result), r => Assert.Equal(("R3", "applied", "rewatch_new_release", ""), r));
        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public async Task TheOwnersRewatchesOfOneEpisodeAreWrittenOldestFirst()
    {
        ThreeRewatchedReleases(_h.AddPlay);
        for (var i = 0; i < _h.Plex.Items.Count; i++)
            _h.Plex.Items[i] = _h.Plex.Items[i] with { ViewCount = 1 };
        _h.Shoko.MyList.Add(Ml(999, 50, "2026-01-05T10:00:00+00:00"));

        var result = await _h.Run();

        Assert.Equal([1, 3, 2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.All(Rows(result), r => Assert.Equal(("R3", "applied", "rewatch_new_release", ""), r));
    }

    // ---- what holds back the owner ---------------------------------------------------------------------------

    [Fact]
    public async Task AnUnreadableOwnerRowHoldsBackOnlyTheOwner()
    {
        _h.NewWatch(play: OwnerPlay);
        await _h.Run();
        _h.ExecLedger("UPDATE actions SET eids = '50,x' WHERE id = 1");
        _h.NewWatch(shokoId: 2, fid: 222, eid: 60, key: "rk2", play: OwnerPlay);
        _h.MapUser();
        _h.AddUserPlay("rk2", PartnerPlay);

        var result = await _h.Run();

        Assert.Single(_h.Shoko.Writes); // the earlier run's
        Assert.Equal([(2, 2, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Contains(("R2", "skipped", "new_watch", "ledger_row_unreadable"), Rows(result));
        Assert.Contains(("R2", "applied", "new_watch", ""), Rows(result));
        Assert.Contains("Plex owner", Assert.Single(Warnings()));
    }

    [Fact]
    public async Task AWaitingPxarLedgerHoldsBackOnlyTheOwner()
    {
        _h.NewWatch(play: OwnerPlay);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);
        File.WriteAllText(_tmp.File(PxarLedgerDropIn.FileName), "not a database");
        var dropIn = new PxarLedgerDropIn(_tmp.Path, _h.Ledger, null);
        dropIn.Run();
        var runner = new ReconcileRunner(
            _h.Plex, _h.Shoko, _h.Shoko, _h.Shoko, _h.Shoko, _h.Ledger, new ReportWriter(_h.ReportsPath), _h.Settings,
            _h.Clock, _h.Log, dropIn);

        var result = await runner.RunAsync(apply: true, ct: TestContext.Current.CancellationToken);

        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal([(2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Equal(
            [("R2", "skipped", "new_watch", "pxar_ledger_not_imported"), ("R2", "applied", "new_watch", "")], Rows(result));
        Assert.Contains("Plex owner", Assert.Single(Warnings()));
    }

    // ---- users left out of a run -----------------------------------------------------------------------------

    private void PartnerAndKidPlayed()
    {
        _h.NewWatch(play: OwnerPlay);
        _h.MapUser();
        MapKid();
        _h.AddUserPlay("rk1", PartnerPlay);
        _h.AddUserPlay("rk1", KidPlay, 30);
    }

    private static readonly SyncUser Partner = new(20, "partner", 2);
    private static readonly SyncUser Kid = new(30, "kid", 3);

    [Theory]
    [InlineData("missing", "The Shoko user no longer exists.")]
    [InlineData("owner", "The Shoko user is the one the Plex owner syncs with.")]
    [InlineData("anidb", "The Shoko user is Shoko's AniDB user.")]
    public async Task AnInvalidPairIsLeftOutWithOneRow(string why, string detail)
    {
        PartnerAndKidPlayed();
        if (why == "owner")
            _h.Shoko.OwnerId = 2;
        else
            _h.Shoko.Users.RemoveAll(u => u.Id == 2);
        if (why == "anidb")
            _h.Shoko.Users.Add(new ShokoUserInfo(2, "shoko-2", IsAnidbUser: true));

        var result = await _h.Run();

        var row = Assert.Single(RunnerHarness.Rows(result), r => r["status"] == "reported");
        Assert.Equal(("R4", "report", "user_mapping_invalid", detail), (row["rule"], row["kind"], row["reason"], row["detail"]));
        Assert.Equal(("", "", ""), (row["rating_key"], row["file_id"], row["eids"]));
        Assert.Equal([new LeftOutUser(Partner, "user_mapping_invalid", detail)], result.LeftOutUsers);
        Assert.Equal([(3, 1, Ts(KidPlay))], _h.Shoko.UserWrites);
        Assert.Single(_h.Shoko.Writes);
        Assert.Equal([30L], _h.Plex.AccountReads);
        var warning = Assert.Single(Warnings());
        Assert.Contains("20", warning);
        Assert.Contains("user_mapping_invalid", warning);
        Assert.Contains(detail, warning);
        AssertNoNameIsLogged();
    }

    [Fact]
    public async Task TheReportShowsTheIdWhereANameDoesNotSayWhoseRowItIs()
    {
        _h.NewWatch(play: OwnerPlay);
        (long Account, string? Name, string Cell)[] accounts =
        [
            (20, "=sam", "'=sam (id 20)"), (30, "=sam", "'=sam (id 30)"), (40, "OWNER", "OWNER (id 40)"),
            (50, " owner ", "owner (id 50)"), (60, " ", "Plex account 60"), (70, null, "Plex account 70"),
            (80, "kid", "kid"), (90, "=max", "'=max"),
        ];
        foreach (var (account, name, _) in accounts)
        {
            _h.MapUser(account, name!, (int)account);
            _h.AddUserPlay("rk1", PartnerPlay, account);
        }

        var result = await _h.Run();

        Assert.Equal([.. accounts.Select(a => a.Cell).Prepend("")], RunnerHarness.Rows(result).Select(r => r["user"]));
        Assert.DoesNotContain(_h.Log.Entries, e => e.Message.Contains("sam") || e.Message.Contains("OWNER"));
    }

    [Fact]
    public async Task ChangingTheOwnerToAPairedUserLeavesThePairOut()
    {
        Unplayed(1);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);
        await _h.Run();
        Assert.Single(_h.Shoko.UserWrites);
        Unplayed(2);
        _h.AddUserPlay("rk2", PartnerPlay);
        _h.Shoko.OwnerId = 2;

        var result = await _h.Run();

        Assert.Equal("user_mapping_invalid", Assert.Single(result.LeftOutUsers).Reason);
        Assert.Single(_h.Shoko.UserWrites);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
    }

    [Theory]
    [InlineData("plex", nameof(PlexException))]
    [InlineData("plex timeout", nameof(TaskCanceledException))]
    [InlineData("shoko", nameof(ShokoException))]
    public async Task AFailedReadLeavesOutOnlyThatUser(string side, string detail)
    {
        PartnerAndKidPlayed();
        if (side == "plex")
            _h.Plex.FailForAccount.Add(20);
        else if (side == "plex timeout") // a cancellation that is not the run's own
            _h.Plex.OnAccountRead = account => { if (account == 20) throw new TaskCanceledException(); };
        else
            _h.Shoko.FailForUser.Add(2);

        var result = await _h.Run();

        Assert.Equal([new LeftOutUser(Partner, "user_read_failed", detail)], result.LeftOutUsers);
        Assert.Equal(("R4", "reported", "user_read_failed", detail), Assert.Single(Rows(result), r => r.Status == "reported"));
        Assert.Single(_h.Shoko.Writes);
        Assert.Equal([(3, 1, Ts(KidPlay))], _h.Shoko.UserWrites);
        Assert.Equal((WorkerStatus.Ok, null), ReconcileWorker.Classify(result));
        Assert.Single(Warnings());
        AssertNoNameIsLogged();
    }

    [Fact]
    public async Task WhenShokosUsersCannotBeListedEveryPairIsLeftOut()
    {
        PartnerAndKidPlayed();
        _h.Shoko.ThrowOnListUsers = new ShokoException("Shoko's users could not be listed");

        var result = await _h.Run();

        Assert.Equal(
            [
                new LeftOutUser(Partner, "user_read_failed", nameof(ShokoException)),
                new LeftOutUser(Kid, "user_read_failed", nameof(ShokoException)),
            ],
            result.LeftOutUsers);
        Assert.Single(_h.Shoko.Writes);
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Empty(_h.Plex.AccountReads);
        Assert.Equal((1, 2), (_h.Shoko.UserListReads, Warnings().Count));
        Assert.Equal((WorkerStatus.Ok, null), ReconcileWorker.Classify(result));
    }

    [Fact]
    public async Task AnOwnerReadFailureStillFailsTheRun()
    {
        PartnerAndKidPlayed();
        _h.Plex.OnList = () => throw new PlexException("library failed");

        await Assert.ThrowsAsync<PlexException>(() => _h.Run());

        Assert.Empty(_h.Plex.AccountReads);
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Equal(0, _h.Shoko.UserListReads);
    }

    [Fact]
    public async Task ACancelledUserReadStopsTheRun()
    {
        PartnerAndKidPlayed();
        using var cts = new CancellationTokenSource();
        _h.Plex.OnAccountRead = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.Run(ct: cts.Token));

        Assert.Equal([20L], _h.Plex.AccountReads);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Empty(Warnings());
    }

    [Theory]
    [InlineData("shoko read")]
    [InlineData("plex failure")]
    public async Task ARunCancelledOnTheLastUserEndsAsCancelled(string during)
    {
        PartnerAndKidPlayed();
        using var cts = new CancellationTokenSource();
        if (during == "shoko read") // the read has no token and succeeds
            _h.Shoko.OnReadWatches = user => { if (user == 3) cts.Cancel(); };
        else
            _h.Plex.OnAccountRead = account =>
            {
                if (account != 30)
                    return;
                cts.Cancel();
                throw new PlexException("history failed");
            };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.Run(ct: cts.Token));

        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Empty(Warnings());
    }

    [Fact]
    public async Task AStaleMyListHoldsBackOnlyTheOwnersWatchDates()
    {
        _h.NewWatch(play: OwnerPlay);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);
        _h.Shoko.Fresh = false;

        var result = await _h.Run();

        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal([(2, 1, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Equal([("R4", "reported", "stale_snapshot", ""), ("R2", "applied", "new_watch", "")], Rows(result));
    }

    // ---- scope and dry run -----------------------------------------------------------------------------------

    [Fact]
    public async Task AScopedRunPlansEveryUserForTheNamedItems()
    {
        PartnerAndKidPlayed();
        _h.NewWatch(shokoId: 2, fid: 222, eid: 60, key: "rk2", play: OwnerPlay);
        _h.AddUserPlay("rk2", PartnerPlay);
        _h.Shoko.FailForUser.Add(3);

        var result = await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk2" }));

        Assert.Equal([(2, Ts(OwnerPlay))], _h.Shoko.Writes);
        Assert.Equal([(2, 2, Ts(PartnerPlay))], _h.Shoko.UserWrites);
        Assert.Equal(["", "rk2", "rk2"], RunnerHarness.Rows(result).Select(r => r["rating_key"]).Order(StringComparer.Ordinal));
        Assert.Contains(("R4", "reported", "user_read_failed", nameof(ShokoException)), Rows(result));
    }

    [Theory]
    [InlineData("episode")]
    [InlineData("file")]
    [InlineData("rule")]
    public async Task ALeftOutUserIsListedUnderAnyScope(string kind)
    {
        PartnerAndKidPlayed();
        _h.Shoko.FailForUser.Add(2);
        var scope = kind switch
        {
            "episode" => new RunScope(Eids: new HashSet<int> { 999 }),
            "file" => new RunScope(FileId: 999),
            _ => new RunScope(Rules: new HashSet<Rule> { Rule.R1 }),
        };

        var result = await _h.Run(scope: scope);

        Assert.Equal([("R4", "reported", "user_read_failed", nameof(ShokoException))], Rows(result));
        Assert.Empty(_h.Shoko.UserWrites);
    }

    [Fact]
    public async Task ADryRunWritesNothingForMappedUsers()
    {
        PartnerAndKidPlayed();

        var result = await _h.Run(apply: false);

        Assert.Equal(["dry_run", "dry_run", "dry_run"], Rows(result).Select(r => r.Status));
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Equal(0, _h.Ledger.Count());
    }

    [Fact]
    public async Task AnItemOnlyThePartnerPlayedStillCountsAsUnplayedByTheOwner()
    {
        Unplayed(1);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);

        var result = await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk1" }));

        Assert.Single(_h.Shoko.UserWrites);
        Assert.Equal(["rk1"], result.UnplayedRequested);
    }

    // ---- not played yet, per account -------------------------------------------------------------------------

    private static RunScope For(long? account, int? attempt = null) => new(
        RatingKeys: new HashSet<string> { "rk1" },
        RecheckAttempts: attempt is { } n ? new Dictionary<string, int> { ["rk1"] = n } : null,
        PlexAccountId: account);

    [Theory]
    [InlineData(null, "plex_webhook", "deferred_not_played_yet", "attempt 1/3")]
    [InlineData(1, "recheck", "deferred_not_played_yet", "attempt 2/3")]
    [InlineData(3, "recheck", "recheck_gave_up", "after 3 re-checks")]
    public async Task AnItemOnlyTheOwnerPlayedIsDeferredForTheNamedAccount(int? attempt, string source, string reason, string detail)
    {
        _h.NewWatch(play: OwnerPlay);
        _h.MapUser();
        MapKid();

        var result = await _h.Run(scope: For(20, attempt), source: source);

        Assert.Empty(result.UnplayedRequested);
        Assert.Equal(["rk1"], Assert.Single(result.UserUnplayed, u => u.Key == 20).Value);
        Assert.Single(result.UserUnplayed); // the kid was not asked about
        var row = Assert.Single(RunnerHarness.Rows(result), r => r["status"] == "reported");
        Assert.Equal((reason, detail, "rk1", "partner"), (row["reason"], row["detail"], row["rating_key"], row["user"]));
        Assert.Single(_h.Shoko.Writes); // the run still plans the owner
        AssertNoNameIsLogged();
    }

    [Fact]
    public async Task AnItemOnlyTheNamedAccountPlayedIsNotDeferred()
    {
        Unplayed(1);
        _h.MapUser();
        _h.AddUserPlay("rk1", PartnerPlay);

        var result = await _h.Run(scope: For(20), source: RunSources.PlexWebhook);

        Assert.Empty(result.UnplayedRequested);
        Assert.Empty(result.UserUnplayed);
        Assert.Equal([("R2", "applied", "new_watch", "")], Rows(result));
    }

    [Theory]
    [InlineData("no such pair")]
    [InlineData("left out")]
    public async Task AnAccountTheRunDidNotPlanHasNoDeferralRow(string why)
    {
        Unplayed(1);
        if (why == "left out")
        {
            _h.MapUser();
            _h.Plex.FailForAccount.Add(20);
        }

        var result = await _h.Run(scope: For(20), source: RunSources.PlexWebhook);

        Assert.Empty(result.UnplayedRequested);
        Assert.Empty(result.UserUnplayed);
        Assert.DoesNotContain(Rows(result), r => r.Reason == "deferred_not_played_yet");
    }

    [Fact]
    public async Task ARequestWithoutAnAccountIsAboutTheOwnerOnly()
    {
        Unplayed(1);
        _h.MapUser();

        var result = await _h.Run(scope: For(null), source: RunSources.PlexWebhook);

        Assert.Equal(["rk1"], result.UnplayedRequested);
        Assert.Empty(result.UserUnplayed);
        Assert.Equal("", Assert.Single(RunnerHarness.Rows(result))["user"]);
    }

    [Fact]
    public async Task AFullRunTellsEachAccountsWaitingKeysItStillFindsUnplayed()
    {
        Unplayed(1);
        Unplayed(2);
        _h.MapUser();
        MapKid();
        _h.AddUserPlay("rk1", PartnerPlay);
        IReadOnlySet<string> both = new HashSet<string> { "rk1", "rk2", "missing" };
        var scope = RunScope.Full with
        {
            UserPendingRechecks = new Dictionary<long, IReadOnlySet<string>> { [20] = both, [30] = both, [40] = both },
        };

        var result = await _h.Run(scope: scope, source: RunSources.Poll);

        Assert.Empty(result.UnplayedRequested);
        Assert.Equal([20L, 30L], result.UserUnplayed.Keys.Order());
        Assert.Equal(["rk2"], result.UserUnplayed[20]);
        Assert.Equal(["rk1", "rk2"], result.UserUnplayed[30]);
        Assert.Equal([("R2", "applied", "new_watch", "")], Rows(result)); // a full run reports no deferral
    }
}
