using System.Text.Json;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// The runner's behaviour on top of the planner (PXAR test_runner.py and the runner scenarios S5, S9, S10, S11, S12),
/// with Plex and Shoko doubles and a real ledger and report writer.
/// </summary>
public sealed class ReconcileRunnerTests : IDisposable
{
    private readonly RunnerHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static HashSet<(string Rule, string Status, string Reason, string Detail)> Reasons(RunResult result) =>
        Rows(result).Select(r => (r["rule"], r["status"], r["reason"], r["detail"])).ToHashSet();

    [Fact]
    public async Task NewWatchIsWrittenAndLedgered()
    {
        _h.NewWatch();
        var result = await _h.Run();
        var write = Assert.Single(_h.Shoko.Writes);
        Assert.Equal((1, Ts("2026-02-10T20:00:00+00:00")), write);
        Assert.Equal(1, result.Counts["applied"]);
        Assert.True(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 1));
        Assert.Equal(SnapshotState.Ok, result.Snapshot);
        await _h.Run();
        Assert.Single(_h.Shoko.Writes); // the ledger blocks a second write
    }

    [Fact]
    public async Task LedgerAuditHoldsBeforeAndAfter()
    {
        _h.NewWatch();
        await _h.Run();
        var row = Assert.Single(_h.Ledger.AppliedSets());
        Assert.Equal(1, row.FileId);
        var ledger = Assert.Single(_h.LedgerRows());
        Assert.Equal(("set_file_watched", "applied"), (ledger.Kind, ledger.Status));
        var before = JsonDocument.Parse(ledger.Before!).RootElement;
        Assert.Equal(0, before.GetProperty("plex_view_count").GetInt32() - 1);
        Assert.True(before.TryGetProperty("shoko_watched_count", out _));
        Assert.NotNull(ledger.After);
        Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(ledger.After!).RootElement.ValueKind);
    }

    // S9 --------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S9ShokoChangedBetweenPlanAndWriteFailsWithoutWriting()
    {
        _h.NewWatch();
        _h.Shoko.Live[1] = _h.Shoko.Files[1] with { AniDBFileId = 99999 }; // re-linked since planning
        var result = await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R2", "failed", "new_watch", "shoko_changed"), Reasons(result));
        Assert.Equal(1, result.Counts["shoko_changed"]);
        Assert.False(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 1)); // failed rows never count as success
    }

    [Theory]
    [InlineData("path")]
    [InlineData("manual")]
    [InlineData("unmanual")]
    [InlineData("eids")]
    public async Task ShokoChangedForEveryDrift(string drift)
    {
        if (drift == "unmanual")
            ManualLinkWatch();
        else
            _h.NewWatch();
        var file = _h.Shoko.Files[1];
        _h.Shoko.Live[1] = drift switch
        {
            "unmanual" => file with { ManualLink = false, AniDBFileId = 12345 },
            "path" => file with { AbsolutePaths = new[] { "/shoko/other/e1.mkv" } },
            "manual" => file with { ManualLink = true },
            _ => file with { EpisodeIds = new[] { 50, 51 } },
        };
        var result = await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(1, result.Counts["shoko_changed"]);
    }

    /// <summary>One new Plex watch of an unwatched episode backed by a manual link (no fid).</summary>
    private void ManualLinkWatch()
    {
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.Shoko.Files[1] = _h.Shoko.Files[1] with { AniDBFileId = null, ManualLink = true };
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: "2026-02-10T20:00:00+00:00");
        _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
    }

    [Fact]
    public async Task ManualLinkSetIsWrittenWhenNothingChanged()
    {
        ManualLinkWatch();
        var result = await _h.Run();
        Assert.Single(_h.Shoko.Writes);
        Assert.Equal(1, result.Counts["applied"]);
    }

    [Fact]
    public async Task AppliedManualLinkSetRunsGenericSyncAndRecordsItInDetail()
    {
        ManualLinkWatch();
        var result = await _h.Run();
        Assert.Equal(1, result.Counts["applied"]);
        Assert.Equal([1], _h.Shoko.Syncs);
        Assert.Contains(("R2", "applied", "new_watch", "anidb_generic_queued"), Reasons(result));
        Assert.Equal("applied", Assert.Single(_h.LedgerRows()).Status);
    }

    [Fact]
    public async Task RecognisedFileSetNeverRunsGenericSync()
    {
        _h.NewWatch();
        await _h.Run();
        Assert.Single(_h.Shoko.Writes);
        Assert.Empty(_h.Shoko.Syncs);
    }

    [Fact]
    public async Task ShokoAlreadyWatchedManualLinkStillSyncs()
    {
        ManualLinkWatch();
        _h.Shoko.Stats[1] = new ShokoUserStats(1, Ts("2025-06-01T00:00:00+00:00"));
        var result = await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R2", "skipped", "new_watch", "shoko_already_watched"), Reasons(result));
        Assert.Equal([1], _h.Shoko.Syncs);
        await _h.Run(); // no ledger row, so the same state plans again, but the sync is not repeated within a day
        Assert.Equal([1], _h.Shoko.Syncs);
        _h.Clock.Now += TimeSpan.FromHours(24);
        await _h.Run();
        Assert.Equal([1, 1], _h.Shoko.Syncs);
    }

    // A sync that changes nothing on AniDB (not the AniDB user, nothing planned, busy, failed) leaves the same SET to
    // be planned again. It must not take the only write slot run after run.
    [Theory]
    [InlineData("anidb_not_anidb_user")]
    [InlineData("anidb_nothing_planned")]
    [InlineData("anidb_sync_failed")]
    [InlineData("anidb_generic_queued")]
    public async Task AnAlreadyWatchedManualLinkDoesNotBlockALaterWriteOnTheNextRun(string syncResult)
    {
        AlreadyWatchedManualLink(1);
        _h.NewWatch(shokoId: 2, fid: 1002, eid: 52, key: "rk2");
        _h.Config.MaxWrites = 1;
        _h.Shoko.SyncResult = syncResult;

        var first = await _h.Run();
        Assert.Equal([1], _h.Shoko.Syncs);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(1, first.Counts["capped"]);

        var second = await _h.Run();
        Assert.Equal([1], _h.Shoko.Syncs); // not synced again, and no budget used
        Assert.Equal(2, Assert.Single(_h.Shoko.Writes).FileId);
        Assert.Contains(("R2", "skipped", "new_watch", "shoko_already_watched"), Reasons(second));
        Assert.False(second.Counts.ContainsKey("capped"));
    }

    // Busy means Shoko's own MyList sync holds the lock: nothing was tried, so it uses no budget and is not
    // remembered. The later write goes through in the same run, and the link is tried again on the next.
    [Fact]
    public async Task ABusySyncOfAnAlreadyWatchedManualLinkUsesNoBudgetAndIsTriedAgainNextRun()
    {
        AlreadyWatchedManualLink(1);
        _h.NewWatch(shokoId: 2, fid: 1002, eid: 52, key: "rk2");
        _h.Config.MaxWrites = 1;
        _h.Shoko.SyncResult = Domain.Reasons.AnidbSyncBusy;

        var first = await _h.Run();
        Assert.Equal([1], _h.Shoko.Syncs);
        Assert.Equal(2, Assert.Single(_h.Shoko.Writes).FileId);
        Assert.False(first.Counts.ContainsKey("capped"));

        _h.Shoko.SyncResult = Domain.Reasons.AnidbGenericQueued;
        await _h.Run();
        Assert.Equal([1, 1], _h.Shoko.Syncs);
    }

    // While Shoko's MyList sync holds the lock every file would wait and retry in turn (about 4 s each). After the
    // first busy answer of a run the rest get one look each; waiting comes back once a sync gets through.
    [Fact]
    public async Task AfterABusySyncTheRestOfTheRunDoesNotWaitAndRetry()
    {
        for (var i = 1; i <= 3; i++)
        {
            _h.AddFile(i, 12000 + i, 50 + i, $"/shoko/a/e{i}.mkv");
            _h.Shoko.Files[i] = _h.Shoko.Files[i] with { AniDBFileId = null, ManualLink = true };
            _h.AddItem($"rk{i}", $"/plex/a/e{i}.mkv", views: 1, last: "2026-02-10T20:00:00+00:00");
            _h.AddPlay($"rk{i}", "2026-02-10T20:00:00+00:00");
        }
        _h.Shoko.SyncResult = Domain.Reasons.AnidbSyncBusy;

        var result = await _h.Run();

        Assert.Equal(3, result.Count(Status.Applied));
        Assert.Equal([true, false, false], _h.Shoko.SyncRetries);

        // a later run starts over, and a sync that gets through turns waiting back on
        _h.Clock.Now += TimeSpan.FromMinutes(1);
        for (var i = 4; i <= 5; i++)
        {
            _h.AddFile(i, 12000 + i, 50 + i, $"/shoko/a/e{i}.mkv");
            _h.Shoko.Files[i] = _h.Shoko.Files[i] with { AniDBFileId = null, ManualLink = true };
            _h.AddItem($"rk{i}", $"/plex/a/e{i}.mkv", views: 1, last: "2026-02-10T20:00:00+00:00");
            _h.AddPlay($"rk{i}", "2026-02-10T20:00:00+00:00");
        }
        _h.Shoko.SyncResult = Domain.Reasons.AnidbGenericQueued;
        await _h.Run();
        Assert.Equal([true, false, false, true, true], _h.Shoko.SyncRetries);
    }

    // Only a sync that got through shows that Shoko's lock is free again. A failure (for example a video that
    // disappeared, answered before the lock is even asked for) shows nothing, so waiting stays off after it.
    [Theory]
    [InlineData("anidb_sync_failed", false)]
    [InlineData("anidb_nothing_planned", false)]
    [InlineData("anidb_not_anidb_user", false)]
    [InlineData("anidb_generic_queued", true)]
    public async Task WithinARunWaitingComesBackOnlyAfterASyncThatGotThrough(string second, bool thirdWaits)
    {
        for (var i = 1; i <= 3; i++)
        {
            _h.AddFile(i, 12000 + i, 50 + i, $"/shoko/a/e{i}.mkv");
            _h.Shoko.Files[i] = _h.Shoko.Files[i] with { AniDBFileId = null, ManualLink = true };
            _h.AddItem($"rk{i}", $"/plex/a/e{i}.mkv", views: 1, last: "2026-02-10T20:00:00+00:00");
            _h.AddPlay($"rk{i}", "2026-02-10T20:00:00+00:00");
        }
        _h.Shoko.SyncResults.Enqueue(Domain.Reasons.AnidbSyncBusy);
        _h.Shoko.SyncResults.Enqueue(second);
        _h.Shoko.SyncResults.Enqueue(Domain.Reasons.AnidbSyncBusy);

        await _h.Run();

        Assert.Equal([true, false, thirdWaits], _h.Shoko.SyncRetries);
    }

    [Fact]
    public async Task ABacklogOfAlreadyWatchedManualLinksIsWorkedThroughAcrossRuns()
    {
        for (var i = 1; i <= 3; i++)
            AlreadyWatchedManualLink(i);
        _h.Config.MaxWrites = 2;

        await _h.Run();
        Assert.Equal([1, 2], _h.Shoko.Syncs);
        await _h.Run();
        Assert.Equal([1, 2, 3], _h.Shoko.Syncs);
        await _h.Run();
        Assert.Equal([1, 2, 3], _h.Shoko.Syncs);
    }

    /// <summary>A manual link for Shoko file <paramref name="id"/> (one episode each) that Shoko already has watched.</summary>
    private void AlreadyWatchedManualLink(int id)
    {
        _h.AddFile(id, 12000 + id, 50 + id, $"/shoko/a/e{id}.mkv");
        _h.Shoko.Files[id] = _h.Shoko.Files[id] with { AniDBFileId = null, ManualLink = true };
        _h.AddItem($"rk{id}", $"/plex/a/e{id}.mkv", views: 1, last: "2026-02-10T20:00:00+00:00");
        _h.AddPlay($"rk{id}", "2026-02-10T20:00:00+00:00");
        _h.Shoko.Stats[id] = new ShokoUserStats(1, Ts("2025-06-01T00:00:00+00:00"));
    }

    [Fact]
    public async Task AlreadyWatchedManualLinkSyncsAreBoundedByTheWriteCap()
    {
        for (var i = 1; i <= 3; i++)
            AlreadyWatchedManualLink(i);
        _h.Config.MaxWrites = 2;
        var result = await _h.Run();
        Assert.Equal(2, _h.Shoko.Syncs.Count);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(1, result.Counts["capped"]);
    }

    [Fact]
    public async Task AlreadyWatchedManualLinkSyncUsesTheBudgetOfALaterSet()
    {
        AlreadyWatchedManualLink(1);
        _h.NewWatch(shokoId: 2, fid: 1002, eid: 52, key: "rk2");
        _h.Config.MaxWrites = 1;
        var result = await _h.Run();
        Assert.Equal([1], _h.Shoko.Syncs);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(1, result.Counts["capped"]);
    }

    [Fact]
    public async Task GenericSyncReceivesTheRunsStopToken()
    {
        ManualLinkWatch();
        using var cts = new CancellationTokenSource();
        await _h.Run(ct: cts.Token);
        Assert.Equal(cts.Token, Assert.Single(_h.Shoko.SyncTokens));
    }

    [Fact]
    public async Task DryRunManualLinkNeverSyncs()
    {
        ManualLinkWatch();
        var result = await _h.Run(apply: false);
        Assert.Contains(("R2", "dry_run"), Reasons(result).Select(r => (r.Rule, r.Status)));
        Assert.Empty(_h.Shoko.Syncs);
    }

    [Fact]
    public async Task GenericSyncFailureKeepsSetApplied()
    {
        ManualLinkWatch();
        _h.Shoko.SyncResult = "anidb_sync_failed";
        var result = await _h.Run();
        Assert.Contains(("R2", "applied", "new_watch", "anidb_sync_failed"), Reasons(result));
        Assert.Single(_h.Shoko.Writes);
    }

    [Fact]
    public async Task GenericSyncThatThrowsNeverChangesTheAppliedStatus()
    {
        ManualLinkWatch();
        _h.Shoko.ThrowOnSync = true;
        var result = await _h.Run();
        Assert.Contains(("R2", "applied", "new_watch", "anidb_sync_failed"), Reasons(result));
        Assert.True(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 1));
    }

    [Fact]
    public async Task FailedShokoWriteNeverSyncs()
    {
        ManualLinkWatch();
        _h.Shoko.ThrowOnWrite[1] = new ShokoException("save failed");
        var result = await _h.Run();
        Assert.Contains(Rows(result), r => r["rule"] == "R2" && r["status"] == "failed");
        Assert.Empty(_h.Shoko.Syncs);
    }

    [Fact]
    public async Task ShokoChangedWhenTheVideoIsGone()
    {
        _h.NewWatch();
        _h.Shoko.GoneAfterRead.Add(1);
        var result = await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R2", "failed", "new_watch", "shoko_changed"), Reasons(result));
    }

    // S5 --------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S5ShokoAlreadyWatchedIsSkippedNeverOverwritten()
    {
        _h.NewWatch();
        _h.Shoko.Stats[1] = new ShokoUserStats(1, Ts("2025-06-01T00:00:00+00:00"));
        var result = await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R2", "skipped", "new_watch", "shoko_already_watched"), Reasons(result));
        Assert.False(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 1)); // CSV only, no ledger row
        Assert.False(result.Counts.ContainsKey("applied"));
    }

    [Fact]
    public async Task PlaybackCountAloneCountsAsWatched()
    {
        _h.NewWatch();
        _h.Shoko.Stats[1] = new ShokoUserStats(2, null);
        await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
    }

    // R1 --------------------------------------------------------------------------------------------------------
    private void AnidbWatched()
    {
        _h.Shoko.MyList.Add(Ml(12345, 50, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv");
    }

    [Fact]
    public async Task R1HasPendingLedgerRowBeforeTheScrobbleThenApplied()
    {
        AnidbWatched();
        IReadOnlySet<string>? markedDuringScrobble = null;
        _h.Plex.OnScrobble = _ => markedDuringScrobble = _h.Ledger.R1MarkedKeys();
        var result = await _h.Run();
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Contains("rk1", markedDuringScrobble!);
        Assert.True(_h.Ledger.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"));
        Assert.Equal(1, result.Counts["applied"]);
        await _h.Run();
        Assert.Single(_h.Plex.Scrobbles);
    }

    [Fact]
    public async Task R1ScrobbleFailureIsFailedButKeyStaysMarked()
    {
        AnidbWatched();
        _h.Plex.FailFor.Add("rk1");
        var result = await _h.Run();
        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Contains(("R1", "failed", "anidb_episode_watched", "scrobble failed"), Reasons(result));
        Assert.Contains("rk1", _h.Ledger.R1MarkedKeys()); // Plex may have applied it before the timeout
        Assert.False(_h.Ledger.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1")); // so it is retried next run
    }

    // S12 -------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S12MaxWritesCapsAppliedWritesAndTheRestIsCapped()
    {
        for (var i = 1; i <= 3; i++)
            _h.NewWatch(shokoId: i, fid: 1000 + i, eid: 50 + i, key: $"rk{i}");
        _h.Config.MaxWrites = 2;
        var result = await _h.Run();
        Assert.Equal(2, _h.Shoko.Writes.Count);
        Assert.Equal(2, result.Counts["applied"]);
        Assert.Equal(1, result.Counts["capped"]);
        await _h.Run(); // the capped write goes through next run
        Assert.Equal(3, _h.Shoko.Writes.Count);
    }

    [Fact]
    public async Task MaxWritesCapsAMixedR1R2AndR3RunInExecutionOrder()
    {
        TwoFilesOneEpisode(); // R2 for file 1, R3 for file 2
        _h.Shoko.MyList.Add(Ml(12345, 60, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(3, 12345, 60, "/shoko/a/e3.mkv");
        _h.AddItem("rk3", "/plex/a/e3.mkv"); // R1
        _h.Config.MaxWrites = 2;
        var result = await _h.Run();
        Assert.Equal(["rk3"], _h.Plex.Scrobbles); // R1 first
        Assert.Equal([1], _h.Shoko.Writes.Select(w => w.FileId)); // then R2; R3 is over the cap
        Assert.Equal(2, result.Counts["applied"]);
        Assert.Equal(1, result.Counts["capped"]);
        Assert.Contains(("R3", "capped"), Rows(result).Select(r => (r["rule"], r["status"])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the newer release also covers episode 51
    public async Task ARewatchTheCapCutsOffIsWrittenByTheNextRun(bool newerCoversTwoEpisodes)
    {
        int[] newerEids = newerCoversTwoEpisodes ? [50, 51] : [50];
        _h.Shoko.MyList.Add(Ml(999, 50, "2026-01-05T10:00:00+00:00"));
        _h.Shoko.MyList.Add(Ml(998, 51, "2026-01-06T10:00:00+00:00"));
        _h.Shoko.MyList.AddRange(newerEids.Select(eid => Ml(1001, eid)));
        _h.Shoko.MyList.Add(Ml(1002, 50));
        _h.AddFile(1, 1001, 50, "/shoko/a/newer.mkv");
        _h.Shoko.Files[1] = _h.Shoko.Files[1] with { EpisodeIds = newerEids };
        _h.AddFile(2, 1002, 50, "/shoko/a/older.mkv");
        // The rating keys sort the other way round than the plays.
        _h.AddItem("rk1", "/plex/a/newer.mkv", views: 1);
        _h.AddItem("rk2", "/plex/a/older.mkv", views: 1);
        _h.AddPlay("rk1", "2026-02-20T20:00:00+00:00");
        _h.AddPlay("rk2", "2026-02-10T20:00:00+00:00");
        _h.Config.MaxWrites = 1;

        var first = await _h.Run();

        Assert.Equal([(2, Ts("2026-02-10T20:00:00+00:00"))], _h.Shoko.Writes);
        Assert.Equal(1, first.Counts["capped"]);

        await _h.Run(); // the MyList does not show the first write yet; the ledger does

        Assert.Equal(
            [(2, Ts("2026-02-10T20:00:00+00:00")), (1, Ts("2026-02-20T20:00:00+00:00"))], _h.Shoko.Writes);
    }

    /// <summary>Two releases (files 1 and 2) of episode 50, which was watched in January, each played again.</summary>
    private void TwoRewatchedReleases(string firstPlay, string secondPlay)
    {
        _h.Shoko.MyList.Add(Ml(999, 50, "2026-01-05T10:00:00+00:00"));
        foreach (var (id, play) in new[] { (1, firstPlay), (2, secondPlay) })
        {
            _h.Shoko.MyList.Add(Ml(1000 + id, 50));
            _h.AddFile(id, 1000 + id, 50, $"/shoko/a/r{id}.mkv");
            _h.AddItem($"rk{id}", $"/plex/a/r{id}.mkv", views: 1);
            _h.AddPlay($"rk{id}", play);
        }
    }

    // A known limit (SPEC.md, section 5.4): only a play after the latest known watch counts as a re-watch.
    [Fact]
    public async Task ARewatchWithTheDateOfAWrittenOneIsNotPlannedAgainAfterTheCap()
    {
        TwoRewatchedReleases("2026-02-10T20:00:00+00:00", "2026-02-10T20:00:00+00:00");
        _h.Config.MaxWrites = 1;

        var first = await _h.Run();
        var second = await _h.Run();

        Assert.Equal((1, 1), (first.Counts["applied"], first.Counts["capped"]));
        Assert.Equal([1], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Contains(("R3", "reported", "no_playback", ""), Reasons(second));
    }

    // The same limit, reached by a failed write.
    [Fact]
    public async Task AFailedRewatchIsNotPlannedAgainOnceANewerOneIsWritten()
    {
        TwoRewatchedReleases("2026-02-10T20:00:00+00:00", "2026-02-20T20:00:00+00:00");
        _h.Shoko.ThrowOnWrite[1] = new ShokoException("saving failed");

        var first = await _h.Run();
        _h.Shoko.ThrowOnWrite.Clear();
        var second = await _h.Run();

        Assert.Equal((1, 1), (first.Counts["applied"], first.Counts["failed"]));
        Assert.Equal([2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Contains(("R3", "reported", "no_playback", ""), Reasons(second));
    }

    [Fact]
    public async Task LimitLowersTheCapButNeverRaisesIt()
    {
        for (var i = 1; i <= 3; i++)
            _h.NewWatch(shokoId: i, fid: 1000 + i, eid: 50 + i, key: $"rk{i}");
        _h.Config.MaxWrites = 2;
        await _h.Run(limit: 1);
        Assert.Single(_h.Shoko.Writes);
        await _h.Run(limit: 10);
        Assert.Equal(3, _h.Shoko.Writes.Count); // 1 + the cap of 2 minus the already ledgered one
    }

    // S10 -------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S10ScopedRunActsOnAndListsOnlyThoseItems()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        var result = await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk2" }));
        Assert.Equal([2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Equal(["rk2"], Rows(result).Select(r => r["rating_key"]).Distinct());
        var meta = Storage.ReportWriter.LoadRunMeta(Path.ChangeExtension(result.ReportPath, ".json"));
        Assert.False(meta!.Full);
    }

    [Fact]
    public async Task S10ScopedRunStillActsOnAMergedSetItsItemSourced()
    {
        // two Plex items map to one Shoko file: a trigger for either must write the one merged SET
        _h.Shoko.MyList.Add(Ml(1001, 51));
        _h.AddFile(1, 1001, 51, "/shoko/a/e1.mkv");
        _h.Plex.Items.Add(new PlexItem("rk1", 4, new[] { "/plex/a/e1.mkv" }, 1, Ts("2026-02-10T20:00:00+00:00")));
        _h.Plex.Items.Add(new PlexItem("rk2", 4, new[] { "/plex/a/e1.mkv" }, 1, Ts("2026-02-12T20:00:00+00:00")));
        _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        _h.AddPlay("rk2", "2026-02-12T20:00:00+00:00");
        await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk2" }));
        Assert.Equal((1, Ts("2026-02-10T20:00:00+00:00")), Assert.Single(_h.Shoko.Writes));
    }

    [Fact]
    public async Task AScopedRunReportsAnItemTouchingAnUncertainEpisodeAndWritesNothing()
    {
        // L-6: the MyList cache holds only eid 52 of file 1 (eids 51 and 52), so eid 51 is uncertain. rk2 plays
        // file 2 (eid 51 only); without the rule that play is an R2.
        _h.Shoko.MyList.Add(Ml(1001, 52, "2026-01-01T00:00:00+00:00"));
        _h.Shoko.Files[1] = new ShokoVideoEntry(
            1, 1001, new[] { 51, 52 }, false, new[] { "/shoko/a/e1.mkv" }, Ts("2025-01-01T00:00:00+00:00"), 700, "G1001");
        _h.NewWatch(2, 1002, 51, "rk2");
        var result = await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk2" }));
        Assert.Empty(_h.Shoko.Writes);
        var row = Assert.Single(Rows(result));
        Assert.Equal(("rk2", "R4", "reported", "snapshot_incomplete_multi_episode"), (row["rating_key"], row["rule"], row["status"], row["reason"]));
    }

    [Fact]
    public async Task RuleAndFileScopesLimitWritesOnly()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        var result = await _h.Run(scope: new RunScope(FileId: 2));
        Assert.Equal([2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Equal(["rk2"], Rows(result).Select(r => r["rating_key"])); // only executable writes are filtered; reports stay
        Assert.DoesNotContain("applied", (await _h.Run(scope: new RunScope(Rules: new HashSet<Rule> { Rule.R1 }))).Counts.Keys);
        Assert.Single(_h.Shoko.Writes);
    }

    // S11 -------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S11PlanRunReportsDryRunAndWritesNothing()
    {
        _h.NewWatch();
        _h.Shoko.MyList.Add(Ml(2002, 60, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(2, 2002, 60, "/shoko/b/e1.mkv");
        _h.AddItem("rk9", "/plex/b/e1.mkv");
        var result = await _h.Run(apply: false);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
        var statuses = Reasons(result).Select(r => (r.Rule, r.Status));
        Assert.Contains(("R2", "dry_run"), statuses);
        Assert.Contains(("R1", "dry_run"), statuses);
        Assert.False(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 1));
        Assert.Empty(_h.Ledger.R1MarkedKeys()); // a plan never leaves a ledger row
        Assert.Equal("plan", Storage.ReportWriter.LoadRunMeta(Path.ChangeExtension(result.ReportPath, ".json"))!.Mode);
    }

    // R3 ordering ----------------------------------------------------------------------------------------------
    private void TwoFilesOneEpisode()
    {
        _h.Shoko.MyList.AddRange([Ml(11, 50), Ml(12, 50)]);
        _h.AddFile(1, 11, 50, "/shoko/a/e1.mkv");
        _h.AddFile(2, 12, 50, "/shoko/a/e1b.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", 1, "2026-02-10T20:00:00+00:00");
        _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        _h.AddItem("rk2", "/plex/a/e1b.mkv", 1, "2026-02-12T20:00:00+00:00");
        _h.AddPlay("rk2", "2026-02-12T20:00:00+00:00");
    }

    [Fact]
    public async Task R3RunsAfterItsR2Prerequisite()
    {
        TwoFilesOneEpisode();
        var result = await _h.Run();
        Assert.Equal([1, 2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Contains(("R3", "applied", "rewatch_new_release", ""), Reasons(result));
    }

    [Fact]
    public async Task R3IsSkippedWhenItsPrerequisiteDidNotApply()
    {
        TwoFilesOneEpisode();
        _h.Shoko.Live[1] = _h.Shoko.Files[1] with { ManualLink = true };
        var result = await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R3", "skipped", "rewatch_new_release", "prerequisite_not_applied"), Reasons(result));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R3IsSkippedWhenTheScopeLeavesItsPrerequisiteOut(bool apply)
    {
        // a trigger for rk2 alone: the R2 of file 1 (rk1) is not part of this run, so the re-watch date of file 2
        // must not be written ahead of the first-watch date
        TwoFilesOneEpisode();
        var result = await _h.Run(apply, scope: new RunScope(RatingKeys: new HashSet<string> { "rk2" }));
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal([("R3", "skipped", "rewatch_new_release", "prerequisite_not_applied")], Reasons(result));
        Assert.False(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 2));
    }

    [Fact]
    public void NoStatusIsTheDefaultValue() =>
        // a status that was never recorded (default) must not read as any real outcome, least of all Applied
        Assert.False(Enum.IsDefined(default(Status)));

    [Fact]
    public void ExecutionOrderPutsR1ThenR2ThenR3()
    {
        ReconcileAction Act(ActionKind kind, Rule rule) =>
            new(kind, rule, "rk", 1, 1, EquatableArray<int>.Empty, Ts("2026-01-01T00:00:00+00:00"), "x");
        var ordered = ReconcileRunner.ExecutionOrder(
            [Act(ActionKind.SetFileWatched, Rule.R3), Act(ActionKind.Report, Rule.R4), Act(ActionKind.SetFileWatched, Rule.R2), Act(ActionKind.MarkPlexPlayed, Rule.R1)],
            RunScope.Full);
        Assert.Equal([Rule.R1, Rule.R2, Rule.R3], ordered.Select(a => a.Rule));
    }

    [Fact]
    public void ExecutionOrderSortsEveryUsersRewatchesByDate()
    {
        static List<int?> Order(SyncUser? user)
        {
            ReconcileAction Act(int file, Rule rule, int day) => new(
                ActionKind.SetFileWatched, rule, $"rk{file}", file, file, EquatableArray<int>.Empty,
                new DateTimeOffset(2026, 2, day, 0, 0, 0, TimeSpan.Zero), "x") { User = user };
            return [.. ReconcileRunner.ExecutionOrder(
                [Act(1, Rule.R3, 20), Act(2, Rule.R3, 10), Act(3, Rule.R2, 28), Act(4, Rule.R3, 10), Act(5, Rule.R2, 1)],
                RunScope.Full).Select(a => a.FileId)];
        }

        Assert.Equal([3, 5, 2, 4, 1], Order(new SyncUser(20, "partner", 2)));
        Assert.Equal([3, 5, 2, 4, 1], Order(null));
    }

    // snapshot --------------------------------------------------------------------------------------------------
    [Fact]
    public async Task StaleSnapshotGatesR2AndWritesNothing()
    {
        _h.NewWatch();
        _h.Shoko.Fresh = false;
        var result = await _h.Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(SnapshotState.Stale, result.Snapshot);
        Assert.Contains(("R4", "reported", "stale_snapshot", ""), Reasons(result));
    }

    [Fact]
    public async Task UnavailableSnapshotPlansNothingAndNeverTouchesPlex()
    {
        _h.NewWatch();
        _h.Shoko.Unavailable = true;
        var result = await _h.Run();
        Assert.Equal(SnapshotState.Unavailable, result.Snapshot);
        Assert.Equal(1, result.Counts["snapshot_unavailable"]);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.Empty(Rows(result));
        Assert.Equal("unavailable", Storage.ReportWriter.LoadRunMeta(Path.ChangeExtension(result.ReportPath, ".json"))!.Snapshot);
    }

    [Fact]
    public async Task NotReadySnapshotPropagatesAndWritesNoReport()
    {
        _h.NewWatch();
        _h.Shoko.ThrowOnRead = new ShokoNotReadyException("Shoko is still starting", new InvalidOperationException("inner"));

        await Assert.ThrowsAsync<ShokoNotReadyException>(() => _h.Run());

        Assert.Equal(0, _h.Plex.Reads);
        Assert.False(Directory.Exists(_h.ReportsPath) && Directory.GetFiles(_h.ReportsPath).Length > 0);
    }

    // unexpected exceptions -------------------------------------------------------------------------------------
    [Theory]
    [InlineData("get_video")]
    [InlineData("read_stats")]
    [InlineData("write")]
    public async Task UnexpectedExceptionInOneSetFailsThatActionAndTheRunGoesOn(string stage)
    {
        for (var i = 1; i <= 3; i++)
            _h.NewWatch(shokoId: i, fid: 1000 + i, eid: 50 + i, key: $"rk{i}");
        var hook = stage switch
        {
            "get_video" => _h.Shoko.ThrowOnGetVideo,
            "read_stats" => _h.Shoko.ThrowOnReadStats,
            _ => _h.Shoko.ThrowOnWrite,
        };
        hook[1] = new InvalidOperationException("boom");
        var result = await _h.Run();
        Assert.Equal([2, 3], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Contains(("R2", "failed", "new_watch", "InvalidOperationException"), Reasons(result));
        Assert.Equal((1, 2), (result.Counts["failed"], result.Counts["applied"]));
        Assert.True(File.Exists(result.ReportPath));
        Assert.False(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 1)); // retried next run
        Assert.Contains(("set_file_watched", "failed"), _h.LedgerRows().Select(r => (r.Kind, r.Status)));
    }

    [Fact]
    public async Task UnexpectedExceptionInAScrobbleFailsThatActionAndNeverLeavesAPendingRow()
    {
        AnidbWatched();
        _h.Shoko.MyList.Add(Ml(2002, 60, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(2, 2002, 60, "/shoko/b/e1.mkv");
        _h.AddItem("rk2", "/plex/b/e1.mkv");
        _h.Plex.ThrowFor["rk1"] = new InvalidOperationException("boom");
        var result = await _h.Run();
        Assert.Equal(["rk2"], _h.Plex.Scrobbles);
        Assert.Contains(("R1", "failed", "anidb_episode_watched", "InvalidOperationException"), Reasons(result));
        Assert.Equal(["failed", "applied"], _h.LedgerRows().Select(r => r.Status));
        Assert.Contains("rk1", _h.Ledger.R1MarkedKeys()); // Plex may have applied it before throwing
    }

    [Fact]
    public async Task CancelledWriteCallIsAFailedActionNotAnAbortedRun()
    {
        // writes are never given the stop token, so a cancellation coming out of one is that call's own timeout
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        _h.Shoko.ThrowOnWrite[1] = new TaskCanceledException();
        var result = await _h.Run();
        Assert.Equal([2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Contains(("R2", "failed", "new_watch", "TaskCanceledException"), Reasons(result));
    }

    [Fact]
    public async Task ReportIsPublishedWhenTheRunFailsPartway()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        _h.Shoko.OnWrite = _ => _h.Ledger.Dispose(); // the ledger breaks while the first write is in flight
        await Assert.ThrowsAnyAsync<Exception>(() => _h.Run());
        Assert.Single(_h.Shoko.Writes); // no further write without a working ledger
        var report = Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.csv"));
        var row = Assert.Single(Csv.Read(report));
        // The save reached Shoko, so the row says so; the detail says the ledger did not record it.
        Assert.Equal(("rk1", "applied", "ledger_write_failed"), (row["rating_key"], row["status"], row["detail"]));
    }

    [Fact]
    public async Task AScrobbleThatLandedBeforeTheLedgerFailedIsReportedAsApplied()
    {
        AnidbWatched();
        _h.Plex.OnScrobble = _ => _h.Ledger.Dispose(); // the pending row is in; the ledger breaks before its outcome
        await Assert.ThrowsAnyAsync<Exception>(() => _h.Run());
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        var row = Assert.Single(Csv.Read(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.csv"))));
        Assert.Equal(("R1", "rk1", "applied", "ledger_write_failed"), (row["rule"], row["rating_key"], row["status"], row["detail"]));
    }

    [Fact]
    public async Task AWriteThatFailedBeforeTheLedgerFailedKeepsItsOwnReason()
    {
        AnidbWatched();
        _h.Plex.FailFor.Add("rk1");
        _h.Plex.OnScrobble = _ => _h.Ledger.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => _h.Run());
        var row = Assert.Single(Csv.Read(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.csv"))));
        Assert.Equal(("rk1", "failed", "scrobble failed"), (row["rating_key"], row["status"], row["detail"]));
    }

    [Fact]
    public async Task ALedgerFailureBeforeAnyWriteIsReportedAsFailed()
    {
        _h.NewWatch();
        _h.Plex.OnList = () => _h.Ledger.Dispose(); // after the ledger was read, before the first action
        await Assert.ThrowsAnyAsync<Exception>(() => _h.Run());
        Assert.Empty(_h.Shoko.Writes);
        var row = Assert.Single(Csv.Read(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.csv"))));
        Assert.Equal(("rk1", "failed", "ObjectDisposedException"), (row["rating_key"], row["status"], row["detail"]));
    }

    // graceful cancellation -------------------------------------------------------------------------------------
    [Fact]
    public async Task CancellationBetweenWritesSkipsTheRestAsShutdown()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        using var cts = new CancellationTokenSource();
        _h.Shoko.OnWrite = _ => cts.Cancel(); // shutdown arrives while the first write is in flight
        var result = await _h.Run(ct: (CancellationToken?)cts.Token);
        Assert.Single(_h.Shoko.Writes); // the in-flight write completed
        Assert.Equal(1, result.Counts["applied"]);
        Assert.Equal(1, result.Counts["skipped"]);
        Assert.Contains(("R2", "skipped", "new_watch", "shutdown"), Reasons(result));
        Assert.True(File.Exists(result.ReportPath)); // the report is still published
        Assert.Single(_h.Ledger.AppliedSets()); // the skipped one has no ledger row and is re-planned next run
    }

    [Fact]
    public async Task CancellationDuringAScrobbleNeverLeavesAPendingRow()
    {
        AnidbWatched();
        _h.Shoko.MyList.Add(Ml(2002, 60, "2026-02-01T10:00:00+00:00"));
        _h.AddFile(2, 2002, 60, "/shoko/b/e1.mkv");
        _h.AddItem("rk2", "/plex/b/e1.mkv");
        using var cts = new CancellationTokenSource();
        _h.Plex.OnScrobble = _ => cts.Cancel();
        var result = await _h.Run(ct: (CancellationToken?)cts.Token);
        Assert.Single(_h.Plex.Scrobbles);
        Assert.Equal(1, result.Counts["applied"]);
        Assert.Equal(1, result.Counts["skipped"]);
        var applied = _h.Plex.Scrobbles.Single();
        Assert.True(_h.Ledger.SeenSuccess(ActionKind.MarkPlexPlayed, applied)); // finished, not pending
    }

    /// <summary>Three episodes AniDB has as watched and Plex does not (three R1 marks), on a linked server.</summary>
    private void ThreeMarksOnALinkedServer()
    {
        _h.Config.PlexUrl = "http://plex-a:32400";
        _h.Config.PlexToken = "token-a";
        for (var i = 1; i <= 3; i++)
        {
            _h.Shoko.MyList.Add(Ml(2000 + i, 60 + i, "2026-02-01T10:00:00+00:00"));
            _h.AddFile(i, 2000 + i, 60 + i, $"/shoko/b/e{i}.mkv");
            _h.AddItem($"rk{i}", $"/plex/b/e{i}.mkv");
        }
    }

    [Theory]
    [InlineData("url")]
    [InlineData("token")]
    public async Task APlexServerChangedMidRunSkipsEveryLaterMarkAndKeepsTheWatchDates(string changed)
    {
        ThreeMarksOnALinkedServer();
        _h.NewWatch(shokoId: 4, fid: 3004, eid: 74, key: "rk4"); // an R2 of the same run
        _h.Plex.OnScrobble = _ =>
        {
            // an admin points the plugin at another server while the first mark is in flight
            if (changed == "url")
                _h.Config.PlexUrl = "http://plex-b:32400";
            else
                _h.Config.PlexToken = "token-b";
        };

        var result = await _h.Run();

        var marked = Assert.Single(_h.Plex.Scrobbles); // the mark in flight went to the server the run read from
        var skipped = Rows(result).Where(r => r["detail"] == "plex_server_changed").ToList();
        Assert.Equal(2, skipped.Count);
        Assert.All(skipped, r => Assert.Equal(("R1", "skipped"), (r["rule"], r["status"])));
        Assert.Equal([marked], _h.Ledger.R1MarkedKeys()); // a skipped mark leaves no pending row
        Assert.Equal([4], _h.Shoko.Writes.Select(w => w.FileId)); // watch dates are not affected
        Assert.Equal(2, result.Counts["applied"]);
        Assert.Equal(2, result.Counts["skipped"]);
    }

    [Fact]
    public async Task APlexServerChangedBeforeTheFirstMarkMakesNoCallAtAll()
    {
        ThreeMarksOnALinkedServer();
        // Settings reads of a run with one library: its start (two), after the library list, after the library,
        // after all planning reads, then before each mark. The server changes when planning is done.
        var reads = 0;
        _h.Settings.OnRead = () =>
        {
            if (++reads == 6)
                _h.Config.PlexUrl = "http://plex-b:32400";
        };

        var result = await _h.Run();

        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Equal(3, result.Counts["skipped"]);
        Assert.Empty(_h.Ledger.R1MarkedKeys());
    }

    [Fact]
    public async Task APlexServerChangedAndChangedBackStillSkipsTheLaterMarks()
    {
        ThreeMarksOnALinkedServer();
        var readsSinceTheChange = -1;
        _h.Plex.OnScrobble = _ =>
        {
            _h.Config.PlexToken = "token-b";
            readsSinceTheChange = 0;
        };
        // The check before the second mark sees the other server; from the next read on the first one is back.
        _h.Settings.OnRead = () =>
        {
            if (readsSinceTheChange >= 0 && readsSinceTheChange++ >= 1)
                _h.Config.PlexToken = "token-a";
        };

        var result = await _h.Run();

        Assert.Single(_h.Plex.Scrobbles);
        Assert.Equal(2, Rows(result).Count(r => r["status"] == "skipped" && r["detail"] == "plex_server_changed"));
    }

    [Fact]
    public async Task TheNextRunMarksWhatAServerChangeHeldBack()
    {
        ThreeMarksOnALinkedServer();
        _h.Plex.OnScrobble = _ => _h.Config.PlexToken = "token-b";
        await _h.Run();
        Assert.Single(_h.Plex.Scrobbles);

        _h.Plex.OnScrobble = null;
        var next = await _h.Run(); // reads the new server at its start, so its marks go there

        Assert.Equal(3, _h.Plex.Scrobbles.Count);
        Assert.Equal(2, next.Counts["applied"]);
    }

    /// <summary>Two libraries on a linked server, with marks and a watch date to write for the owner and one for a mapped user.</summary>
    private void WritesForEveryoneOnALinkedServer()
    {
        ThreeMarksOnALinkedServer();
        _h.Rules.PlexSections = [4, 5];
        _h.NewWatch(shokoId: 4, fid: 3004, eid: 74, key: "rk4");
        _h.MapUser();
        _h.AddUserPlay("rk4", "2026-02-12T20:00:00+00:00");
    }

    private void ChangeServer(string what)
    {
        if (what == "url")
            _h.Config.PlexUrl = "http://plex-b:32400";
        else if (what == "token")
            _h.Config.PlexToken = "token-b";
        else
            _h.Settings.Throw = new InvalidOperationException("settings gone");
    }

    private async Task AssertStopsBeforeAnyWrite(bool apply)
    {
        var ex = await Assert.ThrowsAsync<PlexException>(() => _h.Run(apply));

        Assert.Equal(
            "The Plex address or token changed while the run was reading. Nothing was written; the next run uses the new settings.",
            ex.Message);
        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Shoko.UserWrites);
        Assert.Empty(_h.LedgerRows());
        Assert.False(Directory.Exists(_h.ReportsPath) && Directory.EnumerateFiles(_h.ReportsPath).Any());
        Assert.DoesNotContain(_h.Log.Entries, e => e.Message.Contains("token-") || e.Message.Contains("plex-"));
    }

    [Theory]
    [InlineData("url", true)]
    [InlineData("url", false)]
    [InlineData("token", true)]
    [InlineData("token", false)]
    [InlineData("unreadable", true)]
    [InlineData("unreadable", false)]
    public async Task APlexServerChangedBetweenTheItemsAndTheHistoryStopsTheRun(string changed, bool apply)
    {
        WritesForEveryoneOnALinkedServer();
        _h.Plex.OnHistory = () => ChangeServer(changed);

        await AssertStopsBeforeAnyWrite(apply);

        Assert.Equal(1, _h.Plex.Reads); // the second library is not asked for
        Assert.Empty(_h.Plex.AccountReads);
        Assert.Equal(
            changed == "unreadable"
                ? ["the plugin settings could not be read to check the Plex address and token; they count as changed"]
                : [],
            _h.Log.Entries.Select(e => e.Message));
    }

    [Theory]
    [InlineData("url")]
    [InlineData("token")]
    public async Task APlexServerChangedBetweenTwoLibrariesStopsTheRun(string changed)
    {
        WritesForEveryoneOnALinkedServer();
        _h.Plex.OnList = () =>
        {
            if (_h.Plex.Reads == 2)
                ChangeServer(changed);
        };

        await AssertStopsBeforeAnyWrite(apply: true);

        Assert.Equal(2, _h.Plex.Reads);
    }

    [Theory]
    [InlineData("url", false)]
    [InlineData("token", false)]
    [InlineData("unreadable", false)]
    [InlineData("token", true)] // the new server refuses the read, which would only leave the user out
    public async Task APlexServerChangedWhileAMappedUserIsReadStopsTheRun(string changed, bool readFails)
    {
        WritesForEveryoneOnALinkedServer();
        _h.Plex.OnAccountRead = _ => ChangeServer(changed);
        if (readFails)
            _h.Plex.FailForAccount.Add(20);

        await AssertStopsBeforeAnyWrite(apply: true);

        Assert.NotEmpty(_h.Plex.AccountReads);
    }

    [Fact]
    public async Task AnotherSettingSavedWhileTheRunReadsDoesNotStopIt()
    {
        WritesForEveryoneOnALinkedServer();
        _h.Plex.OnHistory = () => _h.Config.PollMinutes = 30;

        var result = await _h.Run();

        Assert.Equal(5, result.Counts["applied"]);
        Assert.Equal(3, _h.Plex.Scrobbles.Count);
        Assert.Single(_h.Shoko.Writes);
        Assert.Single(_h.Shoko.UserWrites);
    }

    [Fact]
    public async Task TheRunAfterAStoppedOneWritesEverything()
    {
        WritesForEveryoneOnALinkedServer();
        _h.Plex.OnHistory = () => ChangeServer("url");
        await AssertStopsBeforeAnyWrite(apply: true);

        var next = await _h.Run(); // starts with the new address, so nothing changes under it

        Assert.Equal(5, next.Counts["applied"]);
    }

    [Fact]
    public async Task CancellationWhileReadingPlexWritesNothing()
    {
        _h.NewWatch();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.Run(ct: cts.Token));
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Ledger.R1MarkedKeys());
    }

    [Theory]
    [InlineData("webhook", "webhook")]
    [InlineData(" poll ", "poll")]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public async Task TheRunMetaSaysWhatStartedTheRun(string? source, string? stored)
    {
        _h.NewWatch();

        var result = await _h.Run(apply: false, source: source);

        Assert.Equal(stored, RunnerHarness.Meta(result)?.Source);
    }

    [Fact]
    public async Task TheRunMetaRecordsHowManyMyListRowsAndListsTheRunRead()
    {
        // One MyList id covering two episodes comes back as two rows: a full read has more rows than lists.
        _h.Shoko.MyList.Add(new MyListSnapshotEntry(1001, 51, 1, null, "HDD", MylistId: 900));
        _h.Shoko.MyList.Add(new MyListSnapshotEntry(1001, 52, 1, null, "HDD", MylistId: 900));
        _h.Shoko.MyList.Add(new MyListSnapshotEntry(1002, 53, 1, null, "HDD", MylistId: 901));

        var result = await _h.Run(apply: false);

        var meta = RunnerHarness.Meta(result);
        Assert.Equal(3, meta?.MylistRows);
        Assert.Equal(2, meta?.MylistIds);
    }

    [Fact]
    public async Task ARunWithoutASnapshotRecordsNoMyListCounts()
    {
        _h.Shoko.Unavailable = true;

        var result = await _h.Run();

        Assert.Null(RunnerHarness.Meta(result)?.MylistRows);
        Assert.Null(RunnerHarness.Meta(result)?.MylistIds);
    }

    [Fact]
    public async Task ARunWithoutASnapshotStillRecordsItsSource()
    {
        _h.Shoko.Unavailable = true;

        var result = await _h.Run(source: "shoko_event");

        Assert.Equal(SnapshotState.Unavailable, result.Snapshot);
        Assert.Equal("shoko_event", RunnerHarness.Meta(result)?.Source);
    }

    // ---- a write that keeps failing ---------------------------------------------------------------------------

    [Fact]
    public async Task AShokoSaveThatFailsEveryRunKeepsOneLedgerRow()
    {
        _h.NewWatch();
        _h.Shoko.ThrowOnWrite[1] = new ShokoException("save failed");

        for (var run = 0; run < 3; run++)
            Assert.Contains(("R2", "failed", "new_watch", "save failed"), Reasons(await _h.Run()));

        var row = Assert.Single(_h.Ledger.Page(0, 10));
        Assert.Equal(("failed", "save failed", 3), (row.Status, row.Detail, row.Attempts));
    }

    [Fact]
    public async Task AShokoChangedFileKeepsOneLedgerRowOverThreeRuns()
    {
        _h.NewWatch();
        _h.Shoko.Live[1] = _h.Shoko.Files[1] with { AniDBFileId = 99999 };

        for (var run = 0; run < 3; run++)
            Assert.Equal(1, (await _h.Run()).ShokoChanged);

        var row = Assert.Single(_h.Ledger.Page(0, 10));
        Assert.Equal(("failed", "shoko_changed", 3), (row.Status, row.Detail, row.Attempts));
        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public async Task AScrobbleThatFailsEveryRunKeepsOneLedgerRowAndTheKeyStaysMarked()
    {
        AnidbWatched();
        _h.Plex.FailFor.Add("rk1");

        for (var run = 0; run < 3; run++)
            await _h.Run();

        var row = Assert.Single(_h.Ledger.Page(0, 10));
        Assert.Equal(("failed", "scrobble failed", 3), (row.Status, row.Detail, row.Attempts));
        Assert.Contains("rk1", _h.Ledger.R1MarkedKeys());
    }

    [Fact]
    public async Task AWriteThatSucceedsAfterFailuresIsRecordedAsApplied()
    {
        _h.NewWatch();
        _h.Shoko.ThrowOnWrite[1] = new ShokoException("save failed");
        await _h.Run();
        await _h.Run();
        _h.Shoko.ThrowOnWrite.Clear();

        var result = await _h.Run();

        Assert.Equal(1, result.Count(Status.Applied));
        Assert.Equal([("failed", 2), ("applied", 1)], _h.Ledger.Page(0, 10).Reverse().Select(r => (r.Status, r.Attempts)));
        Assert.True(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 1));
    }

    [Fact]
    public async Task AShokoChangedFileDoesNotUseTheWriteCap()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        _h.Shoko.Live[1] = _h.Shoko.Files[1] with { AniDBFileId = 99999 }; // fails the re-check: nothing is written
        _h.Config.MaxWrites = 1;

        var result = await _h.Run();

        Assert.Equal([2], _h.Shoko.Writes.Select(w => w.FileId));
        Assert.Equal((1, 1, 0), (result.ShokoChanged, result.Count(Status.Applied), result.Count(Status.Capped)));
    }

    [Fact]
    public async Task AFailedSaveStillUsesTheWriteCap()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        _h.NewWatch(2, 1002, 52, "rk2");
        _h.Shoko.ThrowOnWrite[1] = new ShokoException("save failed");
        _h.Config.MaxWrites = 1;

        var result = await _h.Run();

        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal((1, 1), (result.Count(Status.Failed), result.Count(Status.Capped)));
    }

    // an unreadable applied row ---------------------------------------------------------------------------------

    /// <summary>
    /// File 1 of episode 50 was written by an earlier run and its ledger row is then damaged. Its Plex item is gone,
    /// the MyList does not show the watch yet, and a second file of the episode has a play: without the row that
    /// play looks like a first watch. An unplayed item of an episode watched on AniDB (an R1 mark) sits beside it.
    /// </summary>
    private async Task ASecondFileBehindAnUnreadableRow()
    {
        _h.NewWatch();
        await _h.Run();
        Assert.Single(_h.Shoko.Writes);
        _h.ExecLedger("UPDATE actions SET eids = '50,x' WHERE id = 1");
        _h.Plex.Items.Clear();
        _h.Shoko.MyList.Add(Ml(12346, 50));
        _h.AddFile(2, 12346, 50, "/shoko/a/e1b.mkv");
        _h.AddItem("rk2", "/plex/a/e1b.mkv", 1, "2026-02-12T20:00:00+00:00");
        _h.AddPlay("rk2", "2026-02-12T20:00:00+00:00");
        _h.Shoko.MyList.Add(Ml(2001, 60, "2026-01-05T10:00:00+00:00"));
        _h.AddFile(3, 2001, 60, "/shoko/b/e1.mkv");
        _h.AddItem("rk3", "/plex/b/e1.mkv");
    }

    [Fact]
    public async Task AnUnreadableAppliedRowHoldsBackEveryShokoWriteOfTheRunAndNamesTheRow()
    {
        await ASecondFileBehindAnUnreadableRow();

        var result = await _h.Run();

        Assert.Single(_h.Shoko.Writes); // only the write of the earlier run
        Assert.Equal([1L], result.UnreadableLedgerRows);
        Assert.Contains(("R2", "skipped", "new_watch", "ledger_row_unreadable"), Reasons(result));
        Assert.False(_h.Ledger.SeenSuccess(ActionKind.SetFileWatched, 2));
        // The Plex mark does not depend on the missing row: fewer known watches can only plan fewer marks.
        Assert.Equal(["rk3"], _h.Plex.Scrobbles);
        Assert.Contains(("R1", "applied", "anidb_episode_watched", ""), Reasons(result));
    }

    [Fact]
    public async Task ADryRunShowsTheHeldBackWritesTheSameWay()
    {
        await ASecondFileBehindAnUnreadableRow();

        var result = await _h.Run(apply: false);

        Assert.Equal([1L], result.UnreadableLedgerRows);
        Assert.Contains(("R2", "skipped", "new_watch", "ledger_row_unreadable"), Reasons(result));
        Assert.Contains(("R1", "dry_run", "anidb_episode_watched", ""), Reasons(result));
        Assert.Empty(_h.Plex.Scrobbles);
    }

    [Fact]
    public async Task ShokoWritesResumeOnceTheRowIsRepaired()
    {
        await ASecondFileBehindAnUnreadableRow();
        await _h.Run();
        _h.ExecLedger("UPDATE actions SET eids = '50' WHERE id = 1");

        var result = await _h.Run();

        Assert.Empty(result.UnreadableLedgerRows);
        // With the row readable the second file is a re-watch of a newer release, not a first watch.
        Assert.Contains(("R3", "applied", "rewatch_new_release", ""), Reasons(result));
    }

    [Fact]
    public async Task AReadableLedgerReportsNoUnreadableRows()
    {
        _h.NewWatch();
        Assert.Empty((await _h.Run()).UnreadableLedgerRows);
    }

    [Fact]
    public async Task AnUnavailableLedgerFailsTheRunBeforeAnythingIsReadOrWritten()
    {
        _h.NewWatch(); // an R2 for Shoko
        _h.Shoko.MyList.Add(RunnerHarness.Ml(2002, 60, "2026-01-01T00:00:00+00:00"));
        _h.AddFile(2, 2002, 60, "/shoko/a/e2.mkv");
        _h.AddItem("rk2", "/plex/a/e2.mkv"); // an R1 for Plex
        var garbage = new byte[8192];
        new Random(7).NextBytes(garbage);
        File.WriteAllBytes(_h.LedgerPath, garbage);

        var ex = await Assert.ThrowsAsync<LedgerUnavailableException>(() => _h.Run());

        Assert.Equal(LedgerUnavailableException.Corrupt, ex.Cause);
        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(0, _h.Plex.Reads);
        Assert.False(Directory.Exists(_h.ReportsPath) && Directory.EnumerateFiles(_h.ReportsPath).Any());
        Assert.Equal(garbage, File.ReadAllBytes(_h.LedgerPath));
    }

    [Fact]
    public async Task TheRunWorksAgainOnceTheLedgerCanBeOpened()
    {
        _h.NewWatch();
        File.WriteAllBytes(_h.LedgerPath, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20]);
        await Assert.ThrowsAsync<LedgerUnavailableException>(() => _h.Run());

        File.Delete(_h.LedgerPath);
        var result = await _h.Run();

        Assert.Equal(1, result.Count(Status.Applied));
        Assert.Single(_h.Shoko.Writes);
    }

    [Fact]
    public async Task ConcurrentRunsAreSerialized()
    {
        _h.NewWatch();
        var inWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Shoko.OnWriteAsync = async _ =>
        {
            inWrite.TrySetResult();
            await release.Task;
        };
        var first = _h.Run();
        await inWrite.Task; // the first run is held inside its write
        var second = _h.Run();
        Assert.False(second.IsCompleted);
        Assert.Equal(1, _h.Plex.Reads); // the second run has not even started reading
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, _h.Plex.Reads);
        Assert.Single(_h.Shoko.Writes); // the second run found the ledger row
    }

    // ---- unplayed requested keys (D-1) --------------------------------------------------------------------------

    /// <summary>
    /// rk1: in Plex, never played, no action: unplayed. rk2: a new watch. rk3: not in Plex. rk4: viewCount 0 but a
    /// history play. rk5: never played in Plex, but AniDB has it watched, so the run lists an R1 mark for it.
    /// </summary>
    private void FiveRequestedKeys()
    {
        _h.Shoko.MyList.Add(Ml(1001, 51));
        _h.AddFile(1, 1001, 51, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv");
        _h.NewWatch(2, 1002, 52, "rk2");
        _h.Shoko.MyList.Add(Ml(1004, 54));
        _h.AddFile(4, 1004, 54, "/shoko/a/e4.mkv");
        _h.AddItem("rk4", "/plex/a/e4.mkv");
        _h.AddPlay("rk4", "2026-02-10T20:00:00+00:00");
        _h.Shoko.MyList.Add(Ml(1005, 55, "2026-01-05T20:00:00+00:00"));
        _h.AddFile(5, 1005, 55, "/shoko/a/e5.mkv");
        _h.AddItem("rk5", "/plex/a/e5.mkv");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AScopedRunReturnsTheRequestedKeysPlexHasNotPlayedAndNoActionListed(bool apply)
    {
        FiveRequestedKeys();
        var result = await _h.Run(apply, scope: new RunScope(RatingKeys: new HashSet<string> { "rk1", "rk2", "rk3", "rk4", "rk5" }));

        Assert.Equal(["rk1"], result.UnplayedRequested);
        Assert.Contains(Rows(result), r => r["rating_key"] == "rk5"); // the R1 mark is what keeps rk5 out
    }

    [Fact]
    public async Task AFullRunReturnsNoUnplayedKeysUnlessItIsGivenThePendingRechecks()
    {
        FiveRequestedKeys();
        Assert.Empty((await _h.Run(apply: false)).UnplayedRequested);

        var watched = await _h.Run(apply: false, scope: RunScope.Full with { PendingRechecks = new HashSet<string> { "rk1", "rk2", "rk3", "rk4", "rk5" } });
        Assert.Equal(["rk1"], watched.UnplayedRequested);
    }

    [Fact]
    public async Task ARunWithoutASnapshotReturnsNoUnplayedKeys()
    {
        FiveRequestedKeys();
        _h.Shoko.Unavailable = true;
        var result = await _h.Run(scope: new RunScope(RatingKeys: new HashSet<string> { "rk1" }));
        Assert.Equal(SnapshotState.Unavailable, result.Snapshot);
        Assert.Empty(result.UnplayedRequested);
    }

    [Fact]
    public void ARunScopeCarriesNoRecheckAttemptsByDefault()
    {
        Assert.Null(RunScope.Full.RecheckAttempts);
        var scope = new RunScope(
            RatingKeys: new HashSet<string> { "rk1" }, RecheckAttempts: new Dictionary<string, int> { ["rk1"] = 2 });
        Assert.Equal(2, scope.RecheckAttempts!["rk1"]);
    }

    // ---- deferral rows (D-2) --------------------------------------------------------------------------------------

    private void OneUnplayedItem()
    {
        _h.Shoko.MyList.Add(Ml(1001, 51));
        _h.AddFile(1, 1001, 51, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", title: "Show S01E01 Pilot");
    }

    private static RunScope Keys(params string[] keys) => new(RatingKeys: keys.ToHashSet(StringComparer.Ordinal));

    private static RunScope Attempt(string key, int attempt) =>
        new(RatingKeys: new HashSet<string> { key }, RecheckAttempts: new Dictionary<string, int> { [key] = attempt });

    private static Dictionary<string, string> Only(RunResult result) => Assert.Single(Rows(result));

    [Theory]
    [InlineData(RunSources.PlexWebhook)]
    [InlineData(RunSources.TriggerToken)]
    public async Task AFirstTriggerForAnUnplayedItemListsOneDeferredRowForAttemptOne(string source)
    {
        OneUnplayedItem();
        var result = await _h.Run(scope: Keys("rk1"), source: source);

        var row = Only(result);
        Assert.Equal(("R4", "reported", "rk1", "deferred_not_played_yet", "attempt 1/3", "Show S01E01 Pilot"),
            (row["rule"], row["status"], row["rating_key"], row["reason"], row["detail"], row["title"]));
        Assert.Equal("report", row["kind"]);
        Assert.Empty(_h.Shoko.Writes);
        Assert.False(result.Counts.ContainsKey("failed"));
        Assert.Equal(1, result.Counts["reported"]);
    }

    [Theory]
    [InlineData(1, "deferred_not_played_yet", "attempt 2/3")]
    [InlineData(2, "deferred_not_played_yet", "attempt 3/3")]
    [InlineData(3, "recheck_gave_up", "after 3 re-checks")]
    public async Task ARecheckListsTheNextAttemptOrGivesUp(int attempt, string reason, string detail)
    {
        OneUnplayedItem();
        var result = await _h.Run(scope: Attempt("rk1", attempt), source: RunSources.Recheck);

        var row = Only(result);
        Assert.Equal(("R4", "reported", "rk1", reason, detail), (row["rule"], row["status"], row["rating_key"], row["reason"], row["detail"]));
        Assert.Empty(_h.Shoko.Writes);
    }

    [Fact]
    public async Task APlayedItemListsNoDeferralRow()
    {
        _h.NewWatch(2, 1002, 52, "rk2");
        var result = await _h.Run(scope: Keys("rk2"), source: RunSources.PlexWebhook);
        Assert.DoesNotContain(Rows(result), r => r["reason"] is "deferred_not_played_yet" or "recheck_gave_up");
    }

    [Theory]
    [InlineData(RunSources.PlexWebhook)]
    [InlineData(RunSources.Recheck)]
    public async Task ADryRunListsNoDeferralRow(string source)
    {
        OneUnplayedItem();
        var result = await _h.Run(apply: false, scope: Attempt("rk1", 1), source: source);
        Assert.Empty(Rows(result));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(RunSources.Poll)]
    [InlineData("quick_action")]
    public async Task AFullRunOrAnotherSourceListsNoDeferralRow(string? source)
    {
        OneUnplayedItem();
        Assert.Empty(Rows(await _h.Run(source: source)));
        Assert.Empty(Rows(await _h.Run(scope: Keys("rk1"), source: source)));
        var pending = RunScope.Full with { PendingRechecks = new HashSet<string> { "rk1" } };
        Assert.Empty(Rows(await _h.Run(scope: pending, source: source)));
    }

    [Fact]
    public async Task ADeferralRowIsCountedAsAReasonAndExportedInTheCsv()
    {
        OneUnplayedItem();
        var result = await _h.Run(scope: Keys("rk1"), source: RunSources.PlexWebhook);

        var reader = new ReportReader(new ReportWriter(_h.ReportsPath));
        var summary = Assert.IsType<RunSummary>(reader.Summary(result.RunId));
        Assert.Equal(1, summary.Reasons[("R4", "deferred_not_played_yet")]);
        Assert.Equal(1, summary.Counts["reported"]);
        Assert.Contains("deferred_not_played_yet", ReportReader.ToCsv(reader.Rows(result.RunId)!));
    }

    [Fact]
    public async Task ADeferralRowIsNotAddedTwiceForOneKey()
    {
        OneUnplayedItem();
        var result = await _h.Run(scope: Keys("rk1", "rk1"), source: RunSources.PlexWebhook);
        Assert.Single(Rows(result));
    }
}
