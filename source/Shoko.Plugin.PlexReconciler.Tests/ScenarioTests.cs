using System.Text.RegularExpressions;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Real-world scenarios from PXAR's test_scenarios.py, run over several consecutive runs through the real
/// <see cref="Runtime.ReconcileRunner"/> against the stateful Plex and Shoko doubles of <see cref="RunnerHarness"/>:
/// scrobbles change the Plex item, and the ledger carries writes from one run to the next. The scenarios about the
/// runner's own steps (pre-write re-checks S5/S9, scoped triggers S10, dry-run statuses S11, the write cap S12) are in
/// <see cref="ReconcileRunnerTests"/>.
/// </summary>
public sealed class ScenarioTests : IDisposable
{
    private readonly RunnerHarness _h = new();

    public ScenarioTests() => _h.Plex.ScrobbleClock = _h.Clock;

    public void Dispose() => _h.Dispose();

    private static HashSet<(string, string, string, string)> Reasons(IEnumerable<Dictionary<string, string>> rows) =>
        rows.Select(r => (r["rule"], r["status"], r["reason"], r["detail"])).ToHashSet();

    /// <summary>One apply run, <paramref name="minutesLater"/> minutes after the scenario's start.</summary>
    private async Task<(RunResult Result, List<Dictionary<string, string>> Rows)> Run(int minutesLater = 0, bool apply = true)
    {
        _h.Clock.Now = Now.AddMinutes(minutesLater);
        var result = await _h.Run(apply);
        return (result, Rows(result));
    }

    // 1 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S1NewWatch()
    {
        _h.Shoko.MyList = [Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: "2026-02-10T20:30:00+00:00");
        _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        var (_, rows) = await Run();
        var put = Assert.Single(_h.Shoko.Writes);
        Assert.Equal((1, new DateTimeOffset(2026, 2, 10, 20, 0, 0, TimeSpan.Zero)), put);
        Assert.Contains(("R2", "applied", "new_watch", ""), Reasons(rows));
        var (_, rows2) = await Run(minutesLater: 15);
        Assert.Single(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
        // ledger pending watch makes fid 12345 count as watched -> nothing planned at all
        Assert.DoesNotContain(rows2, r => r["kind"] != "report");
    }

    // 2 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S2HeadlineAnidbWatchedPlexWipedManualMark()
    {
        _h.Shoko.MyList = [Ml(12345, 50, "2025-05-01T21:00:00+00:00")];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: "2026-02-20T10:00:00+00:00"); // manual mark, no history
        for (var i = 0; i < 2; i++)
            await Run(minutesLater: 15 * i);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
    }

    [Fact]
    public async Task S2bHeadlineButShokoFileDiffersAndPlexPlayAbsent()
    {
        // Variant: AniDB watched via the same episode but older fid; manual mark (no history) -> still nothing.
        _h.Shoko.MyList = [Ml(999, 50, "2025-05-01T21:00:00+00:00"), Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2025-12-01T00:00:00+00:00");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: "2026-02-20T10:00:00+00:00");
        await Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
    }

    [Fact]
    public async Task S2cSameFileAlreadyWatchedRealReplay2026()
    {
        // Same fid watched on AniDB 2025, Plex wiped, user really re-plays it in 2026 (history row) -> no write.
        _h.Shoko.MyList = [Ml(12345, 50, "2025-05-01T21:00:00+00:00")];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: "2026-02-20T10:30:00+00:00");
        _h.AddPlay("rk1", "2026-02-20T10:00:00+00:00");
        var (_, rows) = await Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Empty(rows);
    }

    // 3 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S3OldReleaseWatchedNewReleaseR1ThenNoWrite()
    {
        _h.Shoko.MyList = [Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2025-01-01T00:00:00+00:00");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 0);
        var (_, rows) = await Run();
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R1", "applied", "anidb_episode_watched", ""), Reasons(rows));
        // next runs: Plex now watched, lastViewedAt = scrobble time, no history row
        for (var i = 1; i < 3; i++)
            await Run(minutesLater: 15 * i);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
    }

    [Fact]
    public async Task S3bLedgerLostAfterR1()
    {
        // Even if the ledger is lost (no r1Marked memory), a scrobbled item with no history must not be dated.
        _h.Shoko.MyList = [Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2025-01-01T00:00:00+00:00");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 0);
        await Run();
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        _h.LoseLedger();
        await Run(minutesLater: 15);
        Assert.Empty(_h.Shoko.Writes);
    }

    // 4 ---------------------------------------------------------------------------------------------------------
    private void Remaster(string play)
    {
        _h.Shoko.MyList = [Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2026-01-15T00:00:00+00:00");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: play);
        _h.AddPlay("rk1", play);
    }

    [Fact]
    public async Task S4RemasterRewatchRecord()
    {
        Remaster("2026-02-05T20:00:00+00:00");
        var (_, rows) = await Run();
        var put = Assert.Single(_h.Shoko.Writes);
        Assert.Equal((1, new DateTimeOffset(2026, 2, 5, 20, 0, 0, TimeSpan.Zero)), put);
        Assert.Contains(("R3", "applied", "rewatch_new_release", ""), Reasons(rows));
        await Run(minutesLater: 15);
        Assert.Single(_h.Shoko.Writes);
    }

    [Fact]
    public async Task S4RemasterRewatchIgnore()
    {
        Remaster("2026-02-05T20:00:00+00:00");
        _h.Rules.R2bPolicy = R2bPolicy.Ignore;
        var (_, rows) = await Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R3", "reported", "ignore_policy", ""), Reasons(rows));
    }

    [Fact]
    public async Task S4RemasterPlayBeforeCreated()
    {
        Remaster("2026-01-10T20:00:00+00:00"); // before Created 2026-01-15
        var (_, rows) = await Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(("R3", "reported", "no_playback", ""), Reasons(rows));
    }

    // 6 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S6StaleSnapshot()
    {
        _h.Shoko.MyList =
        [
            Ml(999, 50, "2023-04-01T21:00:00+00:00"),
            Ml(12345, 51),
            Ml(888, 52, "2023-04-01T21:00:00+00:00"),
            Ml(777, 52),
        ];
        _h.Shoko.Fresh = false;
        _h.AddFile(1, 999, 50, "/shoko/a/e1.mkv"); // R1 candidate
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 0);
        _h.AddFile(2, 12345, 51, "/shoko/a/e2.mkv"); // R2 candidate
        _h.AddItem("rk2", "/plex/a/e2.mkv", views: 1, last: "2026-02-10T20:30:00+00:00");
        _h.AddPlay("rk2", "2026-02-10T20:00:00+00:00");
        _h.AddFile(3, 777, 52, "/shoko/a/e3.mkv", created: "2026-01-01T00:00:00+00:00"); // R3 candidate
        _h.AddItem("rk3", "/plex/a/e3.mkv", views: 1, last: "2026-02-10T20:30:00+00:00");
        _h.AddPlay("rk3", "2026-02-10T20:00:00+00:00");
        var (result, rows) = await Run();
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(SnapshotState.Stale, result.Snapshot);
        Assert.Contains(("R4", "reported", "stale_snapshot", ""), Reasons(rows));
        Assert.Contains(("R3", "reported", "stale_snapshot", ""), Reasons(rows));
    }

    // 7 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S7FallbackMatchOnly()
    {
        _h.Shoko.MyList = [Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 51)];
        _h.AddFile(1, 999, 50, "/elsewhere/Show/e1.mkv");
        _h.AddFile(2, 12345, 51, "/elsewhere/Show/e2.mkv");
        _h.AddItem("rk1", "/media/Show/e1.mkv", views: 0);
        _h.AddItem("rk2", "/media/Show/e2.mkv", views: 1, last: "2026-02-10T20:30:00+00:00");
        _h.AddPlay("rk2", "2026-02-10T20:00:00+00:00");
        _h.Rules.PathMap = [];
        var (_, rows) = await Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
        var fallback = rows.Where(r => r["reason"] == "fallback_match").Select(r => r["rating_key"]).ToHashSet();
        Assert.True(fallback.SetEquals(["rk1", "rk2"]));
    }

    // 8 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S8MultiVersion()
    {
        _h.Shoko.MyList = [Ml(111, 50), Ml(222, 50)];
        _h.AddFile(1, 111, 50, "/shoko/a/e1-v1.mkv");
        _h.AddFile(2, 222, 50, "/shoko/a/e1-v2.mkv");
        _h.AddItem("rk1", ["/plex/a/e1-v1.mkv", "/plex/a/e1-v2.mkv"], views: 1, last: "2026-02-10T20:30:00+00:00");
        _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        var (_, rows) = await Run();
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(["multi_version"], rows.Select(r => r["reason"]).Distinct());
    }

    // 13 --------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S13NeverUnwatchRuntime()
    {
        // AniDB unwatched but Plex watched with no date / Shoko watched but Plex unwatched / unwatched everywhere:
        // no write ever clears a watched state, and nothing is scrobbled.
        _h.Shoko.MyList = [Ml(12345, 50), Ml(222, 51, "2024-01-01T00:00:00+00:00"), Ml(333, 52)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 0); // Plex unwatched, AniDB unwatched
        _h.AddFile(2, 222, 51, "/shoko/a/e2.mkv");
        _h.AddItem("rk2", "/plex/a/e2.mkv", views: 1, last: "2026-02-01T00:00:00+00:00");
        _h.AddFile(3, 333, 52, "/shoko/a/e3.mkv");
        _h.AddItem("rk3", "/plex/a/e3.mkv", views: 0); // unwatched everywhere
        for (var i = 0; i < 2; i++)
            await Run(minutesLater: 15 * i);
        Assert.Empty(_h.Plex.Scrobbles);
        Assert.Empty(_h.Shoko.Writes);
    }

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Shoko.Plugin.PlexReconciler.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "source", "Shoko.Plugin.PlexReconciler");
    }

    private static IEnumerable<(string Where, string Line)> SourceLines() =>
        Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Order(StringComparer.Ordinal)
            .SelectMany(p => File.ReadAllLines(p).Select((line, n) => ($"{Path.GetFileName(p)}:{n + 1}: {line}", line)));

    // PXAR's patterns, with its Python `.delete(` (an HTTP DELETE call) spelled the C# HttpClient way.
    private static readonly Regex Unwatch = new(
        "unscrobble|viewed=0|\"viewed\"|/Watched|watched/false|watched=false|DeleteAsync\\(|HttpMethod\\.Delete|\"DELETE\"|WatchedCount\": 0",
        RegexOptions.IgnoreCase);

    private static readonly Regex Write = new("\"PUT\"|\"POST\"|HttpMethod\\.(Put|Post)|PutAsync|PostAsync|scrobble");

    [Fact]
    public void S13NeverUnwatchStatic()
    {
        // The one HTTP DELETE in the plugin is the plex.tv sign-out of a removed account token (G-X1): an account
        // call to plex.tv, not watch state. Any other match, or a DELETE to another path, still fails here.
        var signOut = Assert.Single(SourceLines().Where(l => Unwatch.IsMatch(l.Line)).Select(l => l.Where));
        Assert.StartsWith("PlexOAuthClient.cs:", signOut, StringComparison.Ordinal);
        Assert.Contains("HttpMethod.Delete, \"api/v2/users/signout\",", signOut);
        // only writes: Shoko SaveVideoUserData, Plex /:/scrobble and the resume position POST to Plex /:/timeline
        // (comments and doc comments aside)
        var writes = SourceLines()
            .Where(l => Write.IsMatch(l.Line) && !l.Line.TrimStart().StartsWith("//", StringComparison.Ordinal) && !l.Line.Contains("///"))
            .Select(l => l.Where)
            .ToList();
        // plus the plex.tv PIN creation (an account-link POST, not watch state)
        var other = writes
            .Where(w => !w.Contains("SaveVideoUserData") && !w.Contains("scrobble") && !w.StartsWith("PlexOAuthClient.cs:", StringComparison.Ordinal))
            .ToList();
        // One place writes a position: the POST in SavePositionAsync.
        var position = Assert.Single(other);
        Assert.StartsWith("PlexClient.Positions.cs:", position, StringComparison.Ordinal);
        Assert.Contains("HttpMethod.Post, TimelinePath,", position);
        var method = SourceLines()
            .Where(l => l.Where.StartsWith("PlexClient.Positions.cs:", StringComparison.Ordinal))
            .TakeWhile(l => l.Where != position)
            .Last(l => l.Line.StartsWith("    public ", StringComparison.Ordinal));
        Assert.Contains(" SavePositionAsync(", method.Line);
    }

    // 14/15 -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task S14R1MarkedItemNeverDatesAnidbWithTheScrobble()
    {
        // R1 marks the item played; later the old release's watched entry leaves MyList, so the episode reads as
        // unwatched again. Plex's only date is the reconciler's own scrobble (lastViewedAt) and there is no history
        // row: the r1Marked guard reports plex_marked_by_reconciler and nothing reaches AniDB.
        _h.Shoko.MyList = [Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 0);
        await Run();
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Equal((1, (DateTimeOffset?)Now), (_h.Plex.Items.Single().ViewCount, _h.Plex.Items.Single().LastViewedAt));
        Assert.Empty(_h.Plex.History);
        _h.Shoko.MyList = [Ml(12345, 50)]; // episode 50 no longer watched in the snapshot
        var (_, rows) = await Run(minutesLater: 15);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Equal([("R4", "reported", "plex_marked_by_reconciler", "")], Reasons(rows));
    }

    [Fact]
    public async Task S15LedgerLostAndFileReimportedAfterR1Scrobble()
    {
        // R1 marks the item; the ledger is lost; the old release's watched entry leaves MyList; Shoko re-imports the
        // file after the scrobble. With no history row the only date is the scrobble, which predates the file's
        // import: report predates_file, never a SET.
        _h.Shoko.MyList = [Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 0);
        await Run();
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        _h.LoseLedger();
        _h.Shoko.MyList = [Ml(12345, 50)];
        _h.Shoko.Files.Remove(1);
        _h.AddFile(2, 12345, 50, "/shoko/a/e1.mkv", created: IsoTime.Utc(Now.AddMinutes(5)));
        var (_, rows) = await Run(minutesLater: 15);
        Assert.Empty(_h.Shoko.Writes);
        Assert.Equal(["rk1"], _h.Plex.Scrobbles);
        Assert.Equal([("R4", "reported", "predates_file", "")], Reasons(rows));
    }

    [Fact]
    public async Task ReportsCarrySnapshotColumnsAndRunMeta()
    {
        _h.Shoko.MyList = [Ml(12345, 50)];
        _h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _h.AddItem("rk1", "/plex/a/e1.mkv", views: 1, last: "2026-02-10T20:30:00+00:00");
        _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        var (result, rows) = await Run(apply: false);
        var row = Assert.Single(rows);
        Assert.Equal(("dry_run", "700", "G12345", "HDD", ""), (row["status"], row["aid"], row["release_group"], row["anidb_state"], row["anidb_viewdate"]));
        var meta = ReportWriter.LoadRunMeta(Path.ChangeExtension(result.ReportPath, ".json"));
        Assert.Equal(("plan", true, "ok"), (meta!.Mode, meta.Full, meta.Snapshot));
        Assert.True(File.Exists(Path.ChangeExtension(result.ReportPath, ".html")));
        Assert.Empty(_h.Shoko.Writes);
    }
}
