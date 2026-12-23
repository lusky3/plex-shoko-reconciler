using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Carrying the ledger of the PXAR container (the standalone tool this plugin replaces) over into the plugin's own,
/// so that items PXAR marked played (R1) and watches it already applied (R2/R3) count as the plugin's own.
/// </summary>
public sealed class PxarLedgerImportTests : IDisposable
{
    private static readonly DateTimeOffset T = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>PXAR's schema as it is on disk: the plugin's without the attempts columns.</summary>
    private const string PxarSchema = """
        CREATE TABLE actions (
            id INTEGER PRIMARY KEY, run_id TEXT, rule TEXT, kind TEXT, rating_key TEXT,
            file_id INT, fid INT, eids TEXT, when_ts TEXT, status TEXT, detail TEXT,
            created_at TEXT, before TEXT, after TEXT
        );
        CREATE INDEX ix_actions_kind_status_rk ON actions (kind, status, rating_key);
        CREATE INDEX ix_actions_kind_status_file ON actions (kind, status, file_id);
        """;

    /// <summary>An R1 row as PXAR wrote it during its 2026-11-16 backfill.</summary>
    private const string R1Row = """
        INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, before, after)
        VALUES ('20261116T072121Z-0abf1c', 'R1', 'mark_plex_played', '22620', NULL, NULL, '11189', NULL, 'applied', '',
            '2026-11-16T07:21:26.074634+00:00',
            '{"anidb_state": null, "anidb_viewdate": null, "plex_view_count": 0, "shoko_last_watched_at": null, "shoko_watched_count": null}',
            '{"plex_played": true}');
        """;

    private const string SetRows = """
        INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, before, after)
        VALUES ('20261110T100000Z-aaaaaa', 'R2', 'set_file_watched', 'rk2', 7, 12345, '50', '2026-01-01T00:00:00+00:00',
            'applied', '', '2026-11-10T10:00:01+00:00', NULL, NULL);
        INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, before, after)
        VALUES ('20261110T100000Z-aaaaaa', 'R2b', 'set_file_watched', 'rk3', 8, NULL, '60,61', '2026-01-01T00:00:00+00:00',
            'applied', '', '2026-11-10T10:00:02+00:00', NULL, NULL);
        INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, before, after)
        VALUES ('20261110T100000Z-aaaaaa', 'R2', 'set_file_watched', 'rk4', 9, 99, '70', '2026-01-01T00:00:00+00:00',
            'failed', 'Shoko said no', '2026-11-10T10:00:03+00:00', NULL, NULL);
        """;

    private readonly TempDirectory _tmp = new();
    private readonly List<LedgerStore> _opened = [];

    public void Dispose()
    {
        foreach (var ledger in _opened)
            ledger.Dispose();
        _tmp.Dispose();
    }

    private LedgerStore Open(string path)
    {
        var ledger = new LedgerStore(path);
        _opened.Add(ledger);
        return ledger;
    }

    private static void Exec(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private string PxarFile(string sql, string name = "pxar.sqlite")
    {
        var path = _tmp.File(name);
        Exec(path, PxarSchema + sql);
        return path;
    }

    [Fact]
    public void ImportCopiesPxarsMarksAndAppliedWatches()
    {
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var result = ledger.ImportPxar(PxarFile(R1Row + SetRows));

        Assert.Equal(new PxarImportResult(Marks: 1, Watches: 2, Skipped: 1, AlreadyImported: 0), result);
        Assert.True(ledger.R1MarkedKeys().SetEquals(["22620"]));
        Assert.True(ledger.SeenSuccess(ActionKind.MarkPlexPlayed, "22620"));
        Assert.Equal(
            [new PendingWatch(7, 12345, new[] { 50 }, T), new PendingWatch(8, null, new[] { 60, 61 }, T)],
            ledger.AppliedSets(out var unreadable));
        Assert.Empty(unreadable);
        Assert.False(ledger.SeenSuccess(ActionKind.SetFileWatched, 9)); // PXAR's failed write is left out
    }

    [Theory]
    [InlineData("R2b")]
    [InlineData("R3")]
    public void AnAppliedRewatchRowImportsUnderEitherRuleNameAndKeepsTheSourceText(string rule)
    {
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var result = ledger.ImportPxar(PxarFile($"""
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', '{rule}', 'set_file_watched', 'rk3', 8, NULL, '60', '2026-01-01T00:00:00+00:00', 'applied', '', 'x');
            """));

        Assert.Equal(new PxarImportResult(Marks: 0, Watches: 1, Skipped: 0, AlreadyImported: 0), result);
        Assert.Equal(rule, Assert.Single(ledger.Page(0, 10)).Rule);
        Assert.True(ledger.SeenSuccess(ActionKind.SetFileWatched, 8));
    }

    [Fact]
    public void ImportedRowsKeepPxarsColumnsAndNameTheirSource()
    {
        var ledger = Open(_tmp.File("ledger.sqlite"));
        ledger.ImportPxar(PxarFile(R1Row));

        var row = Assert.Single(ledger.Page(0, 10));
        Assert.Equal("pxar:20261116T072121Z-0abf1c", row.RunId);
        Assert.Equal(("R1", "mark_plex_played", "22620", "11189", "", "applied"), (row.Rule, row.Kind, row.RatingKey, row.Eids, row.When, row.Status));
        Assert.Equal("2026-11-16T07:21:26.074634+00:00", row.CreatedAt);
        Assert.Contains("\"plex_view_count\": 0", row.Before);
        Assert.Equal("{\"plex_played\": true}", row.After);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public void ASecondImportOfTheSameFileAddsNothing()
    {
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var pxar = PxarFile(R1Row + SetRows);
        ledger.ImportPxar(pxar);

        var again = ledger.ImportPxar(pxar);

        Assert.Equal(new PxarImportResult(Marks: 0, Watches: 0, Skipped: 1, AlreadyImported: 3), again);
        Assert.Equal(3, ledger.Count());
    }

    [Fact]
    public void RowsThePlannerCouldNotReadAreLeftOutSoTheyCannotBlockWrites()
    {
        // An unreadable applied watch in the ledger holds back every Shoko write, so the import never brings one in.
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var pxar = PxarFile("""
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'set_file_watched', 'rk', 7, 1, '50', NULL, 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'set_file_watched', 'rk', NULL, 1, '50', '2026-01-01T00:00:00+00:00', 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'set_file_watched', 'rk', 7, 1, 'fifty', '2026-01-01T00:00:00+00:00', 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R1', 'mark_plex_played', NULL, NULL, NULL, '50', NULL, 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'set_file_watched', 'rk', 7, 1, '50', '2026-01-01T00:00:00+00:00', 'dry_run', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R9', 'something_else', 'rk', 7, 1, '50', '2026-01-01T00:00:00+00:00', 'applied', '', 'x');
            """);

        var result = ledger.ImportPxar(pxar);

        Assert.Equal(new PxarImportResult(Marks: 0, Watches: 0, Skipped: 6, AlreadyImported: 0), result);
        Assert.Equal(0, ledger.Count());
        Assert.Empty(ledger.AppliedSets(out var unreadable));
        Assert.Empty(unreadable);
    }

    [Fact]
    public void RowsOfAnotherKindOrStatusAreCountedAsSkippedEvenWhenTheKindOrStatusIsMissing()
    {
        // The import selects rows by kind and status in SQL and counts the others with a second query. A NULL kind
        // or status compares as unknown in SQL, so such rows are the ones a count could lose.
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var pxar = PxarFile(R1Row + """
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'set_file_watched', 'rk2', 7, 12345, '50', '2026-01-01T00:00:00+00:00', 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R1', NULL, 'a', NULL, NULL, '50', NULL, 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R1', 'mark_plex_played', 'b', NULL, NULL, '50', NULL, NULL, '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R1', 'mark_plex_played', 'c', NULL, NULL, '50', NULL, 'dry_run', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R1', 'Mark_Plex_Played', 'd', NULL, NULL, '50', NULL, 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'set_file_watched', 'e', 8, 1, '50', '2026-01-01T00:00:00+00:00', 'pending', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'set_file_watched', 'f', 9, 1, '50', '2026-01-01T00:00:00+00:00', 'failed', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R4', 'report', 'g', NULL, NULL, '50', NULL, 'reported', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R2', 'mark_plex_played', 'h', NULL, NULL, '50', NULL, 'applied', '', 'x');
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('r', 'R1', 'mark_plex_played', '', NULL, NULL, '50', NULL, 'applied', '', 'x');
            """);

        var result = ledger.ImportPxar(pxar);

        Assert.Equal(new PxarImportResult(Marks: 1, Watches: 1, Skipped: 10, AlreadyImported: 0), result);
        Assert.Equal(["22620", "rk2"], ledger.Page(0, 10).Select(row => row.RatingKey).Order(StringComparer.Ordinal));
        Assert.Equal(new PxarImportResult(Marks: 0, Watches: 0, Skipped: 10, AlreadyImported: 2), ledger.ImportPxar(pxar));
    }

    [Fact]
    public void AFailedPxarScrobbleStillCountsAsMarked()
    {
        // The plugin treats its own failed R1 the same way: Plex may have applied it before the request failed.
        var ledger = Open(_tmp.File("ledger.sqlite"));
        ledger.ImportPxar(PxarFile(R1Row.Replace("'applied'", "'failed'", StringComparison.Ordinal)));

        Assert.True(ledger.R1MarkedKeys().SetEquals(["22620"]));
        Assert.False(ledger.SeenSuccess(ActionKind.MarkPlexPlayed, "22620"));
    }

    [Fact]
    public void APendingPxarScrobbleCountsAsMarked()
    {
        // PXAR writes a pending R1 row before each scrobble; a crash after it leaves a scrobble Plex may have applied.
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var result = ledger.ImportPxar(PxarFile(R1Row.Replace("'applied'", "'pending'", StringComparison.Ordinal)));

        Assert.Equal(new PxarImportResult(Marks: 1, Watches: 0, Skipped: 0, AlreadyImported: 0), result);
        Assert.True(ledger.R1MarkedKeys().SetEquals(["22620"]));
        Assert.False(ledger.SeenSuccess(ActionKind.MarkPlexPlayed, "22620"));
    }

    [Fact]
    public void ARowWhoseStatusChangedSinceAnEarlierImportIsAddedAgain()
    {
        // A later copy of PXAR's ledger where a pending R1 has since been applied: the applied row counts.
        var ledger = Open(_tmp.File("ledger.sqlite"));
        ledger.ImportPxar(PxarFile(R1Row.Replace("'applied'", "'pending'", StringComparison.Ordinal), "first.sqlite"));

        var again = ledger.ImportPxar(PxarFile(R1Row, "second.sqlite"));

        Assert.Equal(new PxarImportResult(Marks: 1, Watches: 0, Skipped: 0, AlreadyImported: 0), again);
        Assert.True(ledger.SeenSuccess(ActionKind.MarkPlexPlayed, "22620"));
    }

    [Fact]
    public void ImportedWatchesAreNamedInTheLogWithHowToRemoveThem()
    {
        // Shoko file ids are only right when Shoko kept its database; the log says so whenever watches came across.
        PxarFile(R1Row + SetRows, PxarLedgerDropIn.FileName);
        var logger = new CapturingLogger<PxarLedgerDropIn>();

        new PxarLedgerDropIn(_tmp.Path, Open(_tmp.File("ledger.sqlite")), logger).Run();

        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("Shoko file ids", warning.Message, StringComparison.Ordinal);
        Assert.Contains("run_id LIKE 'pxar:%' AND kind = 'set_file_watched'", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyMarksImportedLogsNoFileIdWarning()
    {
        PxarFile(R1Row, PxarLedgerDropIn.FileName);
        var logger = new CapturingLogger<PxarLedgerDropIn>();

        new PxarLedgerDropIn(_tmp.Path, Open(_tmp.File("ledger.sqlite")), logger).Run();

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public void AnOlderPxarLedgerWithoutBeforeAndAfterImports()
    {
        var path = _tmp.File("old.sqlite");
        Exec(path, """
            CREATE TABLE actions (
                id INTEGER PRIMARY KEY, run_id TEXT, rule TEXT, kind TEXT, rating_key TEXT, file_id INT, fid INT,
                eids TEXT, when_ts TEXT, status TEXT, detail TEXT, created_at TEXT
            );
            INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
            VALUES ('old', 'R1', 'mark_plex_played', 'rk1', NULL, NULL, '50', NULL, 'applied', '', 'x');
            """);
        var ledger = Open(_tmp.File("ledger.sqlite"));

        Assert.Equal(new PxarImportResult(1, 0, 0, 0), ledger.ImportPxar(path));
        Assert.Equal("", Assert.Single(ledger.Page(0, 1)).Before);
    }

    [Fact]
    public void AFileWithoutPxarsTableIsRefusedAndChangesNothing()
    {
        var path = _tmp.File("other.sqlite");
        Exec(path, "CREATE TABLE something (id INTEGER)");
        var ledger = Open(_tmp.File("ledger.sqlite"));

        var error = Assert.Throws<InvalidDataException>(() => ledger.ImportPxar(path));

        Assert.Contains("actions", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, ledger.Count());
    }

    [Fact]
    public void ImportDoesNotChangeThePxarFile()
    {
        var pxar = PxarFile(R1Row);
        var before = File.ReadAllBytes(pxar);

        Open(_tmp.File("ledger.sqlite")).ImportPxar(pxar);

        Assert.Equal(before, File.ReadAllBytes(pxar));
    }

    // ---- the drop-in file read at start -----------------------------------------------------------------------

    [Fact]
    public void ADroppedInPxarLedgerIsImportedOnceAndRenamed()
    {
        var directory = _tmp.Path;
        var dropped = PxarFile(R1Row + SetRows, PxarLedgerDropIn.FileName);
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var logger = new CapturingLogger<PxarLedgerDropIn>();

        new PxarLedgerDropIn(directory, ledger, logger).Run();

        Assert.False(File.Exists(dropped));
        Assert.True(File.Exists(dropped + ".imported"));
        Assert.Equal(3, ledger.Count());
        var info = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains("1 Plex item(s) PXAR marked played", info.Message, StringComparison.Ordinal);
        Assert.Contains("2 watch(es) it applied", info.Message, StringComparison.Ordinal);

        new PxarLedgerDropIn(directory, ledger, logger).Run(); // nothing left to import
        Assert.Equal(3, ledger.Count());
    }

    [Fact]
    public void AnEarlierImportedFileIsKeptWhenAnotherIsDroppedIn()
    {
        var directory = _tmp.Path;
        File.WriteAllText(_tmp.File(PxarLedgerDropIn.FileName + ".imported"), "earlier");
        PxarFile(R1Row, PxarLedgerDropIn.FileName);
        var ledger = Open(_tmp.File("ledger.sqlite"));

        new PxarLedgerDropIn(directory, ledger, null).Run();

        Assert.Equal("earlier", File.ReadAllText(_tmp.File(PxarLedgerDropIn.FileName + ".imported")));
        Assert.Single(Directory.GetFiles(directory), f => Path.GetFileName(f).StartsWith(PxarLedgerDropIn.FileName + ".imported.", StringComparison.Ordinal));
        Assert.False(File.Exists(_tmp.File(PxarLedgerDropIn.FileName)));
        Assert.Equal(1, ledger.Count());
    }

    [Fact]
    public void ABadDropInIsLoggedAndLeftInPlaceWithoutThrowing()
    {
        // Setup must never throw: a plugin that throws there stops Shoko from starting.
        var directory = _tmp.Path;
        var dropped = _tmp.File(PxarLedgerDropIn.FileName);
        File.WriteAllText(dropped, "not a database");
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var logger = new CapturingLogger<PxarLedgerDropIn>();

        new PxarLedgerDropIn(directory, ledger, logger).Run();

        Assert.True(File.Exists(dropped));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(PxarLedgerDropIn.FileName, StringComparison.Ordinal));
        Assert.Equal(0, ledger.Count());
    }

    [Fact]
    public void NoDropInDoesNothing()
    {
        var ledger = Open(_tmp.File("ledger.sqlite"));
        var logger = new CapturingLogger<PxarLedgerDropIn>();

        new PxarLedgerDropIn(_tmp.Path, ledger, logger).Run();

        Assert.Empty(logger.Entries);
        Assert.False(File.Exists(_tmp.File("ledger.sqlite"))); // the ledger is not even opened
    }

    [Fact]
    public void ADropInWaitsUntilItIsImported()
    {
        var dropped = _tmp.File(PxarLedgerDropIn.FileName);
        var dropIn = new PxarLedgerDropIn(_tmp.Path, Open(_tmp.File("ledger.sqlite")), null);
        Assert.False(dropIn.Waiting); // nothing dropped in

        File.WriteAllText(dropped, "not a database");
        Assert.True(dropIn.Waiting); // dropped in after the start
        dropIn.Run();
        Assert.True(dropIn.Waiting); // the import failed

        File.Delete(dropped);
        Assert.False(dropIn.Waiting); // removing the file gives the import up

        PxarFile(R1Row, PxarLedgerDropIn.FileName);
        dropIn.Run();
        Assert.False(dropIn.Waiting);
    }

    [Fact]
    public void AnImportedFileThatCouldNotBeRenamedDoesNotWait()
    {
        // A directory already holding both target names would not stop the rename; a read-only directory would,
        // but tests may run as root. Simulate it: after a good import the file is put back under its old name.
        var dropped = PxarFile(R1Row, PxarLedgerDropIn.FileName);
        var dropIn = new PxarLedgerDropIn(_tmp.Path, Open(_tmp.File("ledger.sqlite")), null);
        dropIn.Run();
        File.Move(dropped + ".imported", dropped);

        Assert.False(dropIn.Waiting);
    }

    [Fact]
    public async Task WhileAPxarLedgerWaitsNoWatchDateIsWrittenButR1Goes()
    {
        using var h = new RunnerHarness();
        h.NewWatch(); // an R2 for Shoko file 1
        h.Shoko.MyList.Add(Ml(222, 60, "2025-05-01T21:00:00+00:00")); // an R1 for rk9
        h.AddFile(2, 222, 60, "/shoko/a/e2.mkv");
        h.AddItem("rk9", "/plex/a/e2.mkv", views: 0);
        File.WriteAllText(_tmp.File(PxarLedgerDropIn.FileName), "not a database");
        var dropIn = new PxarLedgerDropIn(_tmp.Path, h.Ledger, null);
        dropIn.Run();
        var runner = new ReconcileRunner(
            h.Plex, h.Shoko, h.Shoko, h.Shoko, h.Shoko, h.Ledger, new ReportWriter(h.ReportsPath), new FakeSettings(h.Config, h.Rules),
            h.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReconcileRunner>.Instance, dropIn);

        var rows = Rows(await runner.RunAsync(apply: true, ct: TestContext.Current.CancellationToken));

        Assert.Empty(h.Shoko.Writes);
        Assert.Contains(rows, r => r["rule"] == "R2" && r["status"] == "skipped" && r["reason"] == Reasons.NewWatch && r["detail"] == Reasons.PxarLedgerNotImported);
        Assert.Equal(["rk9"], h.Plex.Scrobbles);

        File.Delete(_tmp.File(PxarLedgerDropIn.FileName)); // the operator gives the import up
        await runner.RunAsync(apply: true, ct: TestContext.Current.CancellationToken);
        Assert.Single(h.Shoko.Writes);
    }

    // ---- end to end -------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnItemPxarMarkedPlayedNeverBecomesAnR2WithItsScrobbleTime()
    {
        // The saltbox dry run of rc.4: Plex shows the item watched with lastViewedAt = PXAR's backfill scrobble and
        // no history row. Without PXAR's R1 row that date became an R2; with it the item is PXAR's own mark.
        using var h = new RunnerHarness();
        h.Shoko.MyList = [Ml(12345, 50)];
        h.AddFile(1, 12345, 50, "/shoko/a/e1.mkv");
        h.AddItem("22620", "/plex/a/e1.mkv", views: 1, last: "2026-11-16T07:30:10+00:00");
        h.Ledger.ImportPxar(PxarFile(R1Row));

        var rows = Rows(await h.Run(apply: false));

        Assert.Empty(h.Shoko.Writes);
        Assert.DoesNotContain(rows, r => r["rule"] == "R2");
        Assert.Contains(rows, r => r["rule"] == "R4" && r["reason"] == Reasons.PlexMarkedByReconciler && r["rating_key"] == "22620");
    }
}
