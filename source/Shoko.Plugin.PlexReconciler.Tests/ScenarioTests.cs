using System.Text.RegularExpressions;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Real-world scenarios from PXAR's test_scenarios.py, run over several consecutive runs against a stateful fake Shoko +
/// Plex world: the real planner, ledger and report writer decide and record, and writes mutate the world so later runs
/// see them.
/// <para>
/// PXAR drives these through its runner. The plugin's runner (ReconcileRunner) arrives in Phase 2, so
/// <see cref="ScenarioWorld.Run"/> applies the plan the minimal way the runner does: R1 gets a pending ledger row
/// before the scrobble, SETs are recorded as applied, and actions already in the ledger are skipped. Scenarios that
/// exercise runner-only behaviour (pre-write re-checks S5/S9, scoped triggers S10, dry-run statuses S11, the write cap
/// S12) move to ReconcileRunnerTests with the runner.
/// </para>
/// </summary>
internal sealed class ScenarioWorld : IDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _tmp = new();
    private int _runs;

    public Dictionary<int, ShokoVideoEntry> Files { get; } = [];
    public Dictionary<string, (int ViewCount, DateTimeOffset? LastViewedAt, string[] Paths)> Items { get; } = [];
    public List<(string RatingKey, DateTimeOffset ViewedAt)> History { get; } = [];
    public List<(int FileId, DateTimeOffset LastWatchedAt)> Puts { get; } = [];
    public List<string> Scrobbles { get; } = [];
    public List<MyListSnapshotEntry> MyList { get; private set; } = [];
    public DateTimeOffset MyListFetchedAt { get; private set; } = Now;

    public string LedgerPath => _tmp.File("data", "ledger.sqlite");

    public string ReportsPath => _tmp.File("data", "reports");

    public void Dispose() => _tmp.Dispose();

    public static DateTimeOffset Ts(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    public static MyListSnapshotEntry Ml(int fid, int eid, string? viewed = null) =>
        new(fid, eid, 700, viewed is null ? null : Ts(viewed), "HDD", viewed is not null);

    public void WriteMyList(IEnumerable<MyListSnapshotEntry> entries, TimeSpan? age = null)
    {
        MyList = [.. entries];
        MyListFetchedAt = Now - (age ?? TimeSpan.Zero);
    }

    public void AddFile(int shokoId, int fid, int eid, string path, string created = "2025-01-01T00:00:00+00:00") =>
        Files[shokoId] = new ShokoVideoEntry(shokoId, fid, new[] { eid }, false, new[] { path }, Ts(created), 700, $"G{fid}");

    public void AddItem(string ratingKey, string[] paths, int views = 0, string? last = null) =>
        Items[ratingKey] = (views, last is null ? null : Ts(last), paths);

    public void AddPlay(string ratingKey, string when) => History.Add((ratingKey, Ts(when)));

    private void Scrobble(string ratingKey, DateTimeOffset clock)
    {
        Scrobbles.Add(ratingKey);
        var item = Items[ratingKey];
        // Plex: a scrobble sets lastViewedAt and adds no history row
        Items[ratingKey] = (item.ViewCount + 1, DateTimeOffset.FromUnixTimeSeconds(clock.ToUnixTimeSeconds()), item.Paths);
    }

    public (string ReportPath, SnapshotState Snapshot, List<Dictionary<string, string>> Rows) Run(
        bool apply = true, R2bPolicy policy = R2bPolicy.Record, PathMapEntry[]? pathMap = null, DateTimeOffset? at = null)
    {
        var now = at ?? Now;
        var items = Items.Select(kv => new PlexItem(kv.Key, 4, kv.Value.Paths, kv.Value.ViewCount, kv.Value.LastViewedAt)).ToList();
        var history = History
            .GroupBy(h => h.RatingKey)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<DateTimeOffset>)g.Select(h => h.ViewedAt).ToList());
        var matcher = new PathMatcher(Files.Values, pathMap ?? [new PathMapEntry("/plex", "/shoko")]);
        var mylist = new MyListIndex(MyList);
        var fresh = SnapshotFreshness.IsFresh(now - MyListFetchedAt, TimeSpan.FromHours(26));
        var runId = $"{now:yyyyMMdd'T'HHmmss'Z'}-{++_runs:D6}";

        var outcomes = new List<Outcome>();
        using (var ledger = new LedgerStore(LedgerPath))
        {
            var actions = ReconcilePlanner.Plan(items, history, matcher, mylist, policy, fresh, ledger.R1MarkedKeys(), ledger.AppliedSets());
            // R2s before the R2bs that depend on them
            foreach (var action in actions.OrderBy(a => a.DependsOnFileId is not null))
                outcomes.Add(Apply(action, ledger, runId, apply, now));
        }
        var report = new ReportWriter(ReportsPath).Publish(
            new RunMeta(runId, apply ? "apply" : "plan", true, (fresh ? SnapshotState.Ok : SnapshotState.Stale).Value()),
            outcomes,
            mylist.FileState);
        return (report, fresh ? SnapshotState.Ok : SnapshotState.Stale, Csv.Read(report));
    }

    private Outcome Apply(ReconcileAction action, LedgerStore ledger, string runId, bool apply, DateTimeOffset now)
    {
        if (action.Kind == ActionKind.Report)
            return new Outcome(action, Status.Reported);
        if (!apply)
            return new Outcome(action, Status.DryRun);
        if (action.Kind == ActionKind.MarkPlexPlayed)
        {
            if (ledger.SeenSuccess(action.Kind, action.RatingKey))
                return new Outcome(action, Status.SkippedLedger);
            var row = ledger.Start(runId, action);
            Scrobble(action.RatingKey!, now);
            ledger.Finish(row, Status.Applied, before: new Dictionary<string, object?> { ["plex_view_count"] = 0 }, after: new Dictionary<string, object?> { ["plex_played"] = true });
            return new Outcome(action, Status.Applied);
        }
        if (ledger.SeenSuccess(action.Kind, action.FileId))
            return new Outcome(action, Status.SkippedLedger);
        var when = DateTimeOffset.FromUnixTimeSeconds(action.When!.Value.ToUnixTimeSeconds()); // Shoko gets whole seconds
        Puts.Add((action.FileId!.Value, when));
        var after = new Dictionary<string, object?> { ["shoko_last_watched_at"] = IsoTime.Utc(when) };
        ledger.Record(runId, action, Status.Applied, after: after);
        return new Outcome(action, Status.Applied);
    }
}

public sealed class ScenarioTests : IDisposable
{
    private static readonly DateTimeOffset Now = ScenarioWorld.Now;
    private readonly ScenarioWorld _w = new();

    public void Dispose() => _w.Dispose();

    private static MyListSnapshotEntry Ml(int fid, int eid, string? viewed = null) => ScenarioWorld.Ml(fid, eid, viewed);

    private static HashSet<(string, string, string, string)> Reasons(IEnumerable<Dictionary<string, string>> rows) =>
        rows.Select(r => (r["rule"], r["status"], r["reason"], r["detail"])).ToHashSet();

    // 1 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public void S1NewWatch()
    {
        _w.WriteMyList([Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 1, last: "2026-02-10T20:30:00+00:00");
        _w.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        var (_, _, rows) = _w.Run();
        var put = Assert.Single(_w.Puts);
        Assert.Equal((1, new DateTimeOffset(2026, 2, 10, 20, 0, 0, TimeSpan.Zero)), put);
        Assert.Contains(("R2", "applied", "new_watch", ""), Reasons(rows));
        var (_, _, rows2) = _w.Run(at: Now.AddMinutes(15));
        Assert.Single(_w.Puts);
        Assert.Empty(_w.Scrobbles);
        // ledger pending watch makes fid 12345 count as watched -> nothing planned at all
        Assert.DoesNotContain(rows2, r => r["kind"] != "report");
    }

    // 2 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public void S2HeadlineAnidbWatchedPlexWipedManualMark()
    {
        _w.WriteMyList([Ml(12345, 50, "2025-05-01T21:00:00+00:00")]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 1, last: "2026-02-20T10:00:00+00:00"); // manual mark, no history
        for (var i = 0; i < 2; i++)
            _w.Run(at: Now.AddMinutes(15 * i));
        Assert.Empty(_w.Puts);
        Assert.Empty(_w.Scrobbles);
    }

    [Fact]
    public void S2bHeadlineButShokoFileDiffersAndPlexPlayAbsent()
    {
        // Variant: AniDB watched via the same episode but older fid; manual mark (no history) -> still nothing.
        _w.WriteMyList([Ml(999, 50, "2025-05-01T21:00:00+00:00"), Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2025-12-01T00:00:00+00:00");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 1, last: "2026-02-20T10:00:00+00:00");
        _w.Run();
        Assert.Empty(_w.Puts);
        Assert.Empty(_w.Scrobbles);
    }

    [Fact]
    public void S2cSameFileAlreadyWatchedRealReplay2026()
    {
        // Same fid watched on AniDB 2025, Plex wiped, user really re-plays it in 2026 (history row) -> no write.
        _w.WriteMyList([Ml(12345, 50, "2025-05-01T21:00:00+00:00")]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 1, last: "2026-02-20T10:30:00+00:00");
        _w.AddPlay("rk1", "2026-02-20T10:00:00+00:00");
        var (_, _, rows) = _w.Run();
        Assert.Empty(_w.Puts);
        Assert.Empty(_w.Scrobbles);
        Assert.Empty(rows);
    }

    // 3 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public void S3OldReleaseWatchedNewReleaseR1ThenNoWrite()
    {
        _w.WriteMyList([Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2025-01-01T00:00:00+00:00");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 0);
        var (_, _, rows) = _w.Run();
        Assert.Equal(["rk1"], _w.Scrobbles);
        Assert.Empty(_w.Puts);
        Assert.Contains(("R1", "applied", "anidb_episode_watched", ""), Reasons(rows));
        // next runs: Plex now watched, lastViewedAt = scrobble time, no history row
        for (var i = 1; i < 3; i++)
            _w.Run(at: Now.AddMinutes(15 * i));
        Assert.Empty(_w.Puts);
        Assert.Equal(["rk1"], _w.Scrobbles);
    }

    [Fact]
    public void S3bLedgerLostAfterR1()
    {
        // Even if the ledger is lost (no r1Marked memory), a scrobbled item with no history must not be dated.
        _w.WriteMyList([Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2025-01-01T00:00:00+00:00");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 0);
        _w.Run();
        Assert.Equal(["rk1"], _w.Scrobbles);
        File.Delete(_w.LedgerPath);
        _w.Run(at: Now.AddMinutes(15));
        Assert.Empty(_w.Puts);
    }

    // 4 ---------------------------------------------------------------------------------------------------------
    private void Remaster(string play)
    {
        _w.WriteMyList([Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv", created: "2026-01-15T00:00:00+00:00");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 1, last: play);
        _w.AddPlay("rk1", play);
    }

    [Fact]
    public void S4RemasterRewatchRecord()
    {
        Remaster("2026-02-05T20:00:00+00:00");
        var (_, _, rows) = _w.Run();
        var put = Assert.Single(_w.Puts);
        Assert.Equal((1, new DateTimeOffset(2026, 2, 5, 20, 0, 0, TimeSpan.Zero)), put);
        Assert.Contains(("R2b", "applied", "rewatch_new_release", ""), Reasons(rows));
        _w.Run(at: Now.AddMinutes(15));
        Assert.Single(_w.Puts);
    }

    [Fact]
    public void S4RemasterRewatchIgnore()
    {
        Remaster("2026-02-05T20:00:00+00:00");
        var (_, _, rows) = _w.Run(policy: R2bPolicy.Ignore);
        Assert.Empty(_w.Puts);
        Assert.Contains(("R2b", "reported", "ignore_policy", ""), Reasons(rows));
    }

    [Fact]
    public void S4RemasterPlayBeforeCreated()
    {
        Remaster("2026-01-10T20:00:00+00:00"); // before Created 2026-01-15
        var (_, _, rows) = _w.Run();
        Assert.Empty(_w.Puts);
        Assert.Contains(("R2b", "reported", "no_playback", ""), Reasons(rows));
    }

    // 6 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public void S6StaleSnapshot()
    {
        _w.WriteMyList(
            [
                Ml(999, 50, "2023-04-01T21:00:00+00:00"),
                Ml(12345, 51),
                Ml(888, 52, "2023-04-01T21:00:00+00:00"),
                Ml(777, 52),
            ],
            age: TimeSpan.FromHours(30));
        _w.AddFile(1, 999, 50, "/shoko/a/e1.mkv"); // R1 candidate
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 0);
        _w.AddFile(2, 12345, 51, "/shoko/a/e2.mkv"); // R2 candidate
        _w.AddItem("rk2", ["/plex/a/e2.mkv"], views: 1, last: "2026-02-10T20:30:00+00:00");
        _w.AddPlay("rk2", "2026-02-10T20:00:00+00:00");
        _w.AddFile(3, 777, 52, "/shoko/a/e3.mkv", created: "2026-01-01T00:00:00+00:00"); // R2b candidate
        _w.AddItem("rk3", ["/plex/a/e3.mkv"], views: 1, last: "2026-02-10T20:30:00+00:00");
        _w.AddPlay("rk3", "2026-02-10T20:00:00+00:00");
        var (_, snapshot, rows) = _w.Run();
        Assert.Equal(["rk1"], _w.Scrobbles);
        Assert.Empty(_w.Puts);
        Assert.Equal(SnapshotState.Stale, snapshot);
        Assert.Contains(("R4", "reported", "stale_snapshot", ""), Reasons(rows));
        Assert.Contains(("R2b", "reported", "stale_snapshot", ""), Reasons(rows));
    }

    // 7 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public void S7FallbackMatchOnly()
    {
        _w.WriteMyList([Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 51)]);
        _w.AddFile(1, 999, 50, "/elsewhere/Show/e1.mkv");
        _w.AddFile(2, 12345, 51, "/elsewhere/Show/e2.mkv");
        _w.AddItem("rk1", ["/media/Show/e1.mkv"], views: 0);
        _w.AddItem("rk2", ["/media/Show/e2.mkv"], views: 1, last: "2026-02-10T20:30:00+00:00");
        _w.AddPlay("rk2", "2026-02-10T20:00:00+00:00");
        var (_, _, rows) = _w.Run(pathMap: []);
        Assert.Empty(_w.Puts);
        Assert.Empty(_w.Scrobbles);
        var fallback = rows.Where(r => r["reason"] == "fallback_match").Select(r => r["rating_key"]).ToHashSet();
        Assert.True(fallback.SetEquals(["rk1", "rk2"]));
    }

    // 8 ---------------------------------------------------------------------------------------------------------
    [Fact]
    public void S8MultiVersion()
    {
        _w.WriteMyList([Ml(111, 50), Ml(222, 50)]);
        _w.AddFile(1, 111, 50, "/shoko/a/e1-v1.mkv");
        _w.AddFile(2, 222, 50, "/shoko/a/e1-v2.mkv");
        _w.AddItem("rk1", ["/plex/a/e1-v1.mkv", "/plex/a/e1-v2.mkv"], views: 1, last: "2026-02-10T20:30:00+00:00");
        _w.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        var (_, _, rows) = _w.Run();
        Assert.Empty(_w.Puts);
        Assert.Equal(["multi_version"], rows.Select(r => r["reason"]).Distinct());
    }

    // 13 --------------------------------------------------------------------------------------------------------
    [Fact]
    public void S13NeverUnwatchRuntime()
    {
        // AniDB unwatched but Plex watched with no date / Shoko watched but Plex unwatched / unwatched everywhere:
        // no write ever clears a watched state, and nothing is scrobbled.
        _w.WriteMyList([Ml(12345, 50), Ml(222, 51, "2024-01-01T00:00:00+00:00"), Ml(333, 52)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 0); // Plex unwatched, AniDB unwatched
        _w.AddFile(2, 222, 51, "/shoko/a/e2.mkv");
        _w.AddItem("rk2", ["/plex/a/e2.mkv"], views: 1, last: "2026-02-01T00:00:00+00:00");
        _w.AddFile(3, 333, 52, "/shoko/a/e3.mkv");
        _w.AddItem("rk3", ["/plex/a/e3.mkv"], views: 0); // unwatched everywhere
        for (var i = 0; i < 2; i++)
            _w.Run(at: Now.AddMinutes(15 * i));
        Assert.Empty(_w.Scrobbles);
        Assert.All(_w.Puts, p => Assert.True(p.LastWatchedAt > DateTimeOffset.UnixEpoch));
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
        Assert.Empty(SourceLines().Where(l => Unwatch.IsMatch(l.Line)).Select(l => l.Where));
        // only writes: Shoko SaveVideoUserData and Plex /:/scrobble (comments and doc comments aside)
        var writes = SourceLines()
            .Where(l => Write.IsMatch(l.Line) && !l.Line.TrimStart().StartsWith("//", StringComparison.Ordinal) && !l.Line.Contains("///"))
            .Select(l => l.Where)
            .ToList();
        // plus the plex.tv PIN creation (an account-link POST, not watch state)
        Assert.All(writes, w => Assert.True(
            w.Contains("SaveVideoUserData") || w.Contains("scrobble") || w.StartsWith("PlexOAuthClient.cs:", StringComparison.Ordinal),
            w));
    }

    // 14/15 -----------------------------------------------------------------------------------------------------
    [Fact]
    public void S14R1MarkedItemNeverDatesAnidbWithTheScrobble()
    {
        // R1 marks the item played; later the old release's watched entry leaves MyList, so the episode reads as
        // unwatched again. Plex's only date is the reconciler's own scrobble (lastViewedAt) and there is no history
        // row: the r1Marked guard reports plex_marked_by_reconciler and nothing reaches AniDB.
        _w.WriteMyList([Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 0);
        _w.Run();
        Assert.Equal(["rk1"], _w.Scrobbles);
        Assert.Equal(Now, _w.Items["rk1"].LastViewedAt);
        Assert.Empty(_w.History);
        _w.WriteMyList([Ml(12345, 50)]); // episode 50 no longer watched in the snapshot
        var (_, _, rows) = _w.Run(at: Now.AddMinutes(15));
        Assert.Empty(_w.Puts);
        Assert.Equal(["rk1"], _w.Scrobbles);
        Assert.Equal([("R4", "reported", "plex_marked_by_reconciler", "")], Reasons(rows));
    }

    [Fact]
    public void S15LedgerLostAndFileReimportedAfterR1Scrobble()
    {
        // R1 marks the item; the ledger is lost; the old release's watched entry leaves MyList; Shoko re-imports the
        // file after the scrobble. With no history row the only date is the scrobble, which predates the file's
        // import: report predates_file, never a SET.
        _w.WriteMyList([Ml(999, 50, "2023-04-01T21:00:00+00:00"), Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 0);
        _w.Run();
        Assert.Equal(["rk1"], _w.Scrobbles);
        File.Delete(_w.LedgerPath);
        _w.WriteMyList([Ml(12345, 50)]);
        _w.Files.Remove(1);
        _w.AddFile(2, 12345, 50, "/shoko/a/e1.mkv", created: IsoTime.Utc(Now.AddMinutes(5)));
        var (_, _, rows) = _w.Run(at: Now.AddMinutes(15));
        Assert.Empty(_w.Puts);
        Assert.Equal(["rk1"], _w.Scrobbles);
        Assert.Equal([("R4", "reported", "predates_file", "")], Reasons(rows));
    }

    [Fact]
    public void ReportsCarrySnapshotColumnsAndRunMeta()
    {
        _w.WriteMyList([Ml(12345, 50)]);
        _w.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        _w.AddItem("rk1", ["/plex/a/e1.mkv"], views: 1, last: "2026-02-10T20:30:00+00:00");
        _w.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
        var (report, _, rows) = _w.Run(apply: false);
        var row = Assert.Single(rows);
        Assert.Equal(("dry_run", "700", "G12345", "HDD", ""), (row["status"], row["aid"], row["release_group"], row["anidb_state"], row["anidb_viewdate"]));
        var meta = ReportWriter.LoadRunMeta(Path.ChangeExtension(report, ".json"));
        Assert.Equal(("plan", true, "ok"), (meta!.Mode, meta.Full, meta.Snapshot));
        Assert.True(File.Exists(Path.ChangeExtension(report, ".html")));
        Assert.Empty(_w.Puts);
    }
}
