using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Collects what a component logs: level and formatted message.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception)));
}

public sealed class LedgerStoreTests : IDisposable
{
    private static readonly DateTimeOffset T = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static ReconcileAction Act(ActionKind kind, Rule rule, string ratingKey, int? fileId = null, int? fid = null, int[]? eids = null, DateTimeOffset? when = null) =>
        new(kind, rule, ratingKey, fileId, fid, eids ?? [], when, "r");

    private static readonly ReconcileAction R1 = Act(ActionKind.MarkPlexPlayed, Rule.R1, "rk1", eids: [50]);
    private static readonly ReconcileAction Set = Act(ActionKind.SetFileWatched, Rule.R2, "rk2", fileId: 7, fid: 12345, eids: [50], when: T);

    private readonly TempDirectory _tmp = new();
    private readonly List<LedgerStore> _opened = [];

    /// <summary>Open ledgers through this so every connection is closed at teardown.</summary>
    private LedgerStore Open(string path, ILogger<LedgerStore>? logger = null, TimeProvider? time = null)
    {
        var ledger = new LedgerStore(path, logger, time);
        _opened.Add(ledger);
        return ledger;
    }

    public void Dispose()
    {
        foreach (var ledger in _opened)
            ledger.Dispose();
        _tmp.Dispose();
    }

    /// <summary>Raw rows straight from the SQLite file (the Python tests read <c>led._db</c>).</summary>
    private static List<object?[]> Query(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private static void Exec(string path, string sql) => Query(path, sql);

    private static Dictionary<string, object?> D(params (string Key, object? Value)[] items) => items.ToDictionary(i => i.Key, i => i.Value);

    [Fact]
    public void OnlyAppliedCountsAsSeen()
    {
        var led = Open(_tmp.File("l.sqlite"));
        led.Record("run", R1, Status.Failed);
        Assert.False(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"));
        led.Record("run", R1, Status.Applied);
        led.Record("run", Set, Status.Applied);
        Assert.True(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"));
        Assert.True(led.SeenSuccess(ActionKind.SetFileWatched, 7));
        Assert.False(led.SeenSuccess(ActionKind.SetFileWatched, 8));
        Assert.False(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk2"));
        Assert.False(led.SeenSuccess(ActionKind.Report, "rk1"));
    }

    [Fact]
    public void PersistsAcrossInstancesAndRejectsBadStatus()
    {
        var p = _tmp.File("sub", "l.sqlite");
        Open(p).Record("run", Set, Status.Applied);
        var led = Open(p);
        Assert.True(led.SeenSuccess(ActionKind.SetFileWatched, 7));
        Assert.Throws<ArgumentException>(() => led.Record("run", Set, (Status)999));
    }

    [Fact]
    public void LedgerStoresOnlyAppliedAndFailed()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        foreach (var status in new[] { Status.DryRun, Status.Capped, Status.SkippedLedger, Status.Reported })
            Assert.Throws<ArgumentException>(() => led.Record("run", R1, status));
        led.Record("run", R1, Status.Failed, "x");
        led.Record("run", Set, Status.Applied);
        Assert.Equal(["failed", "applied"], Query(p, "SELECT status FROM actions ORDER BY id").Select(r => (string)r[0]!));
        var indexes = Query(p, "SELECT name FROM sqlite_master WHERE type = 'index'").Select(r => (string)r[0]!).ToHashSet();
        Assert.Equal(
            new HashSet<string> { "ix_actions_kind_status_rk", "ix_actions_kind_status_file", "ix_actions_kind_rk_id", "ix_actions_kind_file_id", "ix_actions_kind_user_file_id", "sqlite_autoindex_positions_1" },
            indexes);
    }

    [Fact]
    public void OldNonAuditRowsAreDroppedOnOpen()
    {
        var p = _tmp.File("l.sqlite");
        using (var first = Open(p))
            Assert.Equal(0, first.Count()); // the first use creates the schema
        Exec(p, "INSERT INTO actions (status, kind) VALUES ('reported', 'report'), ('dry_run', 'report')");
        Assert.Equal(0, Open(p).Count());
        Assert.Equal(0L, Query(p, "SELECT COUNT(*) FROM actions")[0][0]);
    }

    private static string QueryPlan(string path, string query, object key)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + query;
        command.Parameters.AddWithValue("$kind", ActionKind.SetFileWatched.Value());
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$before", long.MaxValue);
        command.Parameters.AddWithValue("$user", 2);
        command.Parameters.AddWithValue("$status", Status.Applied.Value());
        using var reader = command.ExecuteReader();
        var steps = new List<string>();
        while (reader.Read())
            steps.Add(reader.GetString(3));
        return string.Join('\n', steps);
    }

    [Fact]
    public void TheNewestRowOfAWriteIsFoundThroughAnIndexOnItsKeyAndId()
    {
        var p = _tmp.File("l.sqlite");
        Open(p).Record("run", Set, Status.Applied);

        var byRatingKey = QueryPlan(p, LedgerStore.NewestForRatingKeyQuery, "rk1");
        var byFileId = QueryPlan(p, LedgerStore.NewestForFileIdQuery, 7);

        Assert.Contains("USING INDEX ix_actions_kind_rk_id (kind=? AND rating_key=? AND ", byRatingKey);
        Assert.Contains("USING INDEX ix_actions_kind_file_id (kind=? AND file_id=? AND ", byFileId);
        // the index gives the rows in id order, so nothing is sorted
        Assert.DoesNotContain("TEMP B-TREE", byRatingKey + byFileId);

        var seenForUser = QueryPlan(p, LedgerStore.SeenUserFileIdQuery, 7);
        var newestForUser = QueryPlan(p, LedgerStore.NewestForUserFileIdQuery, 7);

        Assert.Contains("INDEX ix_actions_kind_", seenForUser);
        Assert.Contains("USING INDEX ix_actions_kind_user_file_id (kind=? AND shoko_user_id=? AND file_id=? AND ", newestForUser);
        Assert.DoesNotContain("TEMP B-TREE", seenForUser + newestForUser);
    }

    [Fact]
    public void AnExistingLedgerGetsTheKeyAndIdIndexesWhenItIsOpened()
    {
        var p = _tmp.File("l.sqlite");
        using (var first = Open(p))
            first.Record("run", Set, Status.Applied);
        Exec(p, "DROP INDEX ix_actions_kind_rk_id");
        Exec(p, "DROP INDEX ix_actions_kind_file_id");

        Assert.Equal(1, Open(p).Count());

        var indexes = Query(p, "SELECT name, sql FROM sqlite_master WHERE type = 'index'").ToDictionary(r => (string)r[0]!, r => (string)r[1]!);
        Assert.EndsWith("ON actions (kind, rating_key, id)", indexes["ix_actions_kind_rk_id"]);
        Assert.EndsWith("ON actions (kind, file_id, id)", indexes["ix_actions_kind_file_id"]);
        Assert.Equal(1L, Query(p, "SELECT COUNT(*) FROM actions")[0][0]); // the rows are kept
    }

    [Fact]
    public void DroppingOldNonAuditRowsIsLoggedOnceWithTheirNumber()
    {
        var p = _tmp.File("l.sqlite");
        var log = new CapturingLogger<LedgerStore>();
        using (var first = Open(p, log))
            first.Record("run", Set, Status.Applied);
        Assert.Empty(log.Entries); // nothing to remove: nothing is logged
        Exec(p, "INSERT INTO actions (status, kind) VALUES ('reported', 'report'), ('dry_run', 'report'), ('capped', 'report')");

        using (var second = Open(p, log))
            Assert.Equal(1, second.Count());

        var (level, message) = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal("removed 3 ledger rows with a status the plugin does not use", message);

        Assert.Equal(1, Open(p, log).Count()); // the rows are gone, so the next open says nothing
        Assert.Single(log.Entries);
    }

    [Fact]
    public void AppliedR1KeysAndPendingSets()
    {
        var led = Open(_tmp.File("l.sqlite"));
        led.Record("run", R1, Status.Applied);
        led.Record("run", Act(ActionKind.MarkPlexPlayed, Rule.R1, "rk9"), Status.Failed);
        led.Record("run", Set, Status.Applied);
        led.Record("run", Act(ActionKind.SetFileWatched, Rule.R2, "rk3", fileId: 8, fid: 99, eids: [60, 61], when: Set.When), Status.Failed);
        Assert.True(led.R1MarkedKeys().SetEquals(["rk1", "rk9"])); // a failed scrobble may still have landed in Plex
        Assert.Equal([new PendingWatch(7, 12345, new[] { 50 }, T)], led.AppliedSets());
    }

    [Fact]
    public void AnAppliedR2bRowWrittenBeforeTheRenameStillCounts()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run", Act(ActionKind.SetFileWatched, Rule.R3, "rk3", fileId: 8, fid: 99, eids: [60], when: T), Status.Applied);
        Exec(p, "UPDATE actions SET rule = 'R2b'");

        Assert.Equal([new PendingWatch(8, 99, new[] { 60 }, T)], led.AppliedSets(out var unreadable));
        Assert.Empty(unreadable);
        Assert.True(led.SeenSuccess(ActionKind.SetFileWatched, 8));
        Assert.True(led.SeenSuccess(Act(ActionKind.SetFileWatched, Rule.R3, "rk3", fileId: 8, fid: 99, eids: [60], when: T)));
    }

    [Theory]
    [InlineData("eids = '50,x'")]
    [InlineData("eids = '50,-1'")]
    [InlineData("eids = '99999999999'")]
    [InlineData("when_ts = 'yesterday'")]
    [InlineData("when_ts = ''")]
    [InlineData("when_ts = NULL")]
    [InlineData("file_id = 'seven'")]
    [InlineData("file_id = 99999999999")]
    [InlineData("file_id = NULL")]
    [InlineData("fid = 'abc'")]
    public void AppliedSetsNameAMalformedRowByItsIdAndWarn(string damage)
    {
        // The row is left out of the list and named, so the caller can hold back what depends on a complete list.
        var p = _tmp.File("l.sqlite");
        var log = new CapturingLogger<LedgerStore>();
        var led = Open(p, log);
        led.Record("run", Set, Status.Applied);
        led.Record("run", Act(ActionKind.SetFileWatched, Rule.R2, "rk3", fileId: 8, fid: null, eids: [60, 61], when: T), Status.Applied);
        Exec(p, $"UPDATE actions SET {damage} WHERE id = 1");

        Assert.Equal([new PendingWatch(8, null, new[] { 60, 61 }, T)], led.AppliedSets(out var unreadable));
        Assert.Equal([1L], unreadable);

        var (level, message) = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("row 1 ", message);
    }

    [Fact]
    public void OnlyAppliedSetRowsCanBeUnreadable()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run", R1, Status.Applied);
        led.Record("run", Set, Status.Failed);
        Exec(p, "UPDATE actions SET eids = 'x', when_ts = NULL");

        Assert.Empty(led.AppliedSets(out var unreadable));
        Assert.Empty(unreadable);
    }

    [Fact]
    public void AppliedSetsReadWellFormedRowsWithoutWarnings()
    {
        var p = _tmp.File("l.sqlite");
        var log = new CapturingLogger<LedgerStore>();
        var led = Open(p, log);
        led.Record("run", Set, Status.Applied);
        led.Record("run", Act(ActionKind.SetFileWatched, Rule.R2, "rk3", fileId: 8, when: T), Status.Applied);
        led.Record("run", Act(ActionKind.SetFileWatched, Rule.R2, "rk4", fileId: 9, eids: [60, 61], when: T), Status.Applied);
        Exec(p, "UPDATE actions SET eids = '60, 61' WHERE id = 3"); // a hand-edited list with a space still reads

        Assert.Equal(
            [
                new PendingWatch(7, 12345, new[] { 50 }, T),
                new PendingWatch(8, null, Array.Empty<int>(), T),
                new PendingWatch(9, null, new[] { 60, 61 }, T),
            ],
            led.AppliedSets(out var unreadable));
        Assert.Empty(unreadable);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void CreatedAtComesFromTheTimeProvider()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p, time: new FixedTime(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero)));
        led.Record("run", Set, Status.Applied);
        led.Start("run", R1);
        Assert.Equal(
            ["2026-03-04T05:06:07+00:00", "2026-03-04T05:06:07+00:00"],
            Query(p, "SELECT created_at FROM actions ORDER BY id").Select(r => (string)r[0]!));
    }

    [Fact]
    public void ANonFinalStatusIsRejectedWithWhatTheLedgerRecords()
    {
        var led = Open(_tmp.File("l.sqlite"));
        var ex = Assert.Throws<ArgumentException>(() => led.Record("run", R1, Status.DryRun));
        Assert.Contains("only applied or failed writes", ex.Message);
        Assert.Contains("DryRun", ex.Message);
        Assert.DoesNotContain("unknown", ex.Message);
    }

    [Fact]
    public void RecordStoresBeforeAndAfterAsJson()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run", Set, Status.Applied, before: D(("b", 1), ("when", null)), after: D(("a", "x")));
        led.Record("run", R1, Status.Failed, "boom");
        var rows = Query(p, "SELECT before, after FROM actions ORDER BY id");
        Assert.Equal(["{\"b\": 1, \"when\": null}", "{\"a\": \"x\"}"], rows[0].Cast<string>());
        Assert.Equal([null, null], rows[1]);
        using var before = JsonDocument.Parse((string)rows[0][0]!);
        Assert.Equal(1, before.RootElement.GetProperty("b").GetInt32());
    }

    private const string OldSchema = """
        CREATE TABLE actions (
            id INTEGER PRIMARY KEY, run_id TEXT, rule TEXT, kind TEXT, rating_key TEXT, file_id INT, fid INT,
            eids TEXT, when_ts TEXT, status TEXT, detail TEXT, created_at TEXT
        );
        INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at)
        VALUES ('old', 'R2', 'set_file_watched', 'rk2', 7, 12345, '50', '2026-01-01T00:00:00+00:00', 'applied', '', 'x');
        """;

    [Fact]
    public void ExistingLedgerWithoutBeforeAfterIsMigrated()
    {
        var p = _tmp.File("l.sqlite");
        Exec(p, OldSchema);
        var led = Open(p);
        Assert.Equal([new PendingWatch(7, 12345, new[] { 50 }, T)], led.AppliedSets()); // the first use migrates
        var columns = Query(p, "PRAGMA table_info(actions)").Select(r => (string)r[1]!).ToList();
        Assert.Equal(["before", "after"], columns[12..14]);
        Assert.True(led.SeenSuccess(ActionKind.SetFileWatched, 7));
        led.Record("run", R1, Status.Applied, before: D(("plex_view_count", 0)), after: D(("plex_played", true)));
        led.Dispose();
        Assert.Equal(2, Open(p).Count()); // opening a migrated ledger again is a no-op
        Assert.Equal([2L, 1L], Query(p, "SELECT COUNT(*), COUNT(before) FROM actions")[0]);
    }

    // --- pending R1 rows: written before the scrobble, finished after it ---

    [Fact]
    public void PendingR1CountsAsMarkedButNotAsSeen()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        var row = led.Start("run", R1);
        Assert.True(led.R1MarkedKeys().SetEquals(["rk1"]));
        Assert.False(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1")); // a crash before the scrobble: R1 may run again
        led.Finish(row, Status.Applied, before: D(("plex_view_count", 0)), after: D(("plex_played", true)));
        Assert.True(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"));
        Assert.Equal(["applied", "{\"plex_view_count\": 0}", "{\"plex_played\": true}"], Query(p, "SELECT status, before, after FROM actions").Single());
    }

    [Fact]
    public void FailedR1StillCountsAsMarked()
    {
        // A scrobble can time out after Plex applied it: its lastViewedAt must never become an AniDB date.
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Finish(led.Start("run", R1), Status.Failed, "Plex GET /:/scrobble returned HTTP 401");
        Assert.True(led.R1MarkedKeys().SetEquals(["rk1"]));
        Assert.False(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1")); // a really failed scrobble may be retried
        Assert.Equal(["failed", "Plex GET /:/scrobble returned HTTP 401"], Query(p, "SELECT status, detail FROM actions").Single());
    }

    [Fact]
    public void PendingRowsSurviveReopen()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Start("run", R1);
        led.Dispose();
        var again = Open(p);
        Assert.True(again.R1MarkedKeys().SetEquals(["rk1"]));
        Assert.Equal(["pending"], Query(p, "SELECT status FROM actions").Select(r => (string)r[0]!));
    }

    [Fact]
    public void PendingIsOnlyForR1AndFinishRejectsNonFinalStatus()
    {
        var led = Open(_tmp.File("l.sqlite"));
        Assert.Throws<ArgumentException>(() => led.Start("run", Set));
        Assert.Throws<ArgumentException>(() => led.Record("run", R1, Status.Pending));
        var row = led.Start("run", R1);
        Assert.Throws<ArgumentException>(() => led.Finish(row, Status.Pending));
    }

    [Fact]
    public void OldLedgerGetsPendingSupportWithoutLosingRows()
    {
        var p = _tmp.File("l.sqlite");
        Exec(p, OldSchema);
        var led = Open(p);
        led.Start("run", R1);
        Assert.Equal([new PendingWatch(7, 12345, new[] { 50 }, T)], led.AppliedSets());
        Assert.True(led.R1MarkedKeys().SetEquals(["rk1"]));
    }

    [Fact]
    public void RowsMatchThePxarColumnFormats()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run-1", Act(ActionKind.SetFileWatched, Rule.R3, "rk", fileId: 3, fid: 33, eids: [5, 6], when: new DateTimeOffset(2026, 2, 1, 21, 0, 0, TimeSpan.FromHours(1))), Status.Applied);
        var row = Query(p, "SELECT run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail FROM actions").Single();
        Assert.Equal(["run-1", "R3", "set_file_watched", "rk", 3L, 33L, "5,6", "2026-02-01T20:00:00+00:00", "applied", ""], row);
    }

    // --- a write that keeps failing keeps one row ---

    private static readonly DateTimeOffset Noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static List<object?[]> Attempts(string path) =>
        Query(path, "SELECT status, detail, attempts, last_attempt_at, created_at FROM actions ORDER BY id");

    [Fact]
    public void ARepeatedFailureOfTheSameWriteRaisesTheAttemptsOfItsRow()
    {
        var p = _tmp.File("l.sqlite");
        var clock = new ManualTime(Noon);
        var led = Open(p, time: clock);

        led.Record("run-1", Set, Status.Failed, "save failed");
        Assert.Equal(["failed", "save failed", 1L, null, "2026-03-01T12:00:00+00:00"], Attempts(p).Single());
        clock.Now = Noon.AddHours(1);
        led.Record("run-2", Set, Status.Failed, "save failed");
        clock.Now = Noon.AddHours(2);
        led.Record("run-3", Set, Status.Failed, "save failed");

        Assert.Equal(["failed", "save failed", 3L, "2026-03-01T14:00:00+00:00", "2026-03-01T12:00:00+00:00"], Attempts(p).Single());
        var row = Assert.Single(led.Page(0, 10));
        Assert.Equal((3, "2026-03-01T14:00:00+00:00", "run-1"), (row.Attempts, row.LastAttemptAt, row.RunId));
        Assert.False(led.SeenSuccess(ActionKind.SetFileWatched, 7));
    }

    [Fact]
    public void AFirstAttemptCountsOnceAndItsLastAttemptIsWhenItWasRecorded()
    {
        var led = Open(_tmp.File("l.sqlite"), time: new ManualTime(Noon));
        led.Record("run", Set, Status.Applied);

        var row = Assert.Single(led.Page(0, 10));

        Assert.Equal((1, "2026-03-01T12:00:00+00:00"), (row.Attempts, row.LastAttemptAt));
    }

    [Fact]
    public void AFailureWithAnotherDetailOrForAnotherKeyGetsItsOwnRow()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        var otherFile = Act(ActionKind.SetFileWatched, Rule.R2, "rk2", fileId: 8, fid: 99, eids: [60], when: T);

        led.Record("run", Set, Status.Failed, "a");
        led.Record("run", Set, Status.Failed, "b");
        led.Record("run", Set, Status.Failed, "a"); // the newest row for the file says b
        led.Record("run", otherFile, Status.Failed, "a");
        led.Record("run", R1, Status.Failed, "a");

        Assert.Equal(["a", "b", "a", "a", "a"], Attempts(p).Select(r => (string)r[1]!));
        Assert.All(Attempts(p), r => Assert.Equal(1L, r[2]));
    }

    [Fact]
    public void AnAppliedWriteAfterFailuresIsRecordedAndALaterFailureStartsANewRow()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run", Set, Status.Failed, "save failed");
        led.Record("run", Set, Status.Failed, "save failed");

        led.Record("run", Set, Status.Applied);

        Assert.True(led.SeenSuccess(ActionKind.SetFileWatched, 7));
        Assert.Equal([new PendingWatch(7, 12345, new[] { 50 }, T)], led.AppliedSets());
        led.Record("run", Set, Status.Failed, "save failed");
        Assert.Equal(
            [("failed", 2L), ("applied", 1L), ("failed", 1L)],
            Attempts(p).Select(r => ((string)r[0]!, (long)r[2]!)));
    }

    [Fact]
    public void ARepeatedR1FailureKeepsOneRowAndThePendingRowStillComesFirst()
    {
        var p = _tmp.File("l.sqlite");
        var clock = new ManualTime(Noon);
        var led = Open(p, time: clock);
        led.Finish(led.Start("run-1", R1), Status.Failed, "scrobble failed");
        clock.Now = Noon.AddHours(1);

        var pending = led.Start("run-2", R1);
        Assert.Equal(["failed", "pending"], Attempts(p).Select(r => (string)r[0]!)); // written before the scrobble
        led.Finish(pending, Status.Failed, "scrobble failed");
        led.Finish(led.Start("run-3", R1), Status.Failed, "scrobble failed");

        Assert.Equal(["failed", "scrobble failed", 3L, "2026-03-01T13:00:00+00:00", "2026-03-01T12:00:00+00:00"], Attempts(p).Single());
        Assert.True(led.R1MarkedKeys().SetEquals(["rk1"]));
        Assert.False(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"));
    }

    [Fact]
    public void AnR1ThatFailsDifferentlyOrThenSucceedsKeepsItsOwnRow()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Finish(led.Start("run", R1), Status.Failed, "HTTP 500");
        led.Finish(led.Start("run", R1), Status.Failed, "HTTP 401");
        led.Finish(led.Start("run", R1), Status.Applied);

        Assert.Equal(["failed", "failed", "applied"], Attempts(p).Select(r => (string)r[0]!));
        Assert.True(led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"));
    }

    [Fact]
    public void AnOldLedgerGetsTheAttemptColumnsAndItsFailedRowsCountAsOneAttempt()
    {
        var p = _tmp.File("l.sqlite");
        Exec(p, OldSchema);
        Exec(p, "INSERT INTO actions (run_id, rule, kind, rating_key, file_id, eids, status, detail, created_at)"
            + " VALUES ('old', 'R2', 'set_file_watched', 'rk9', 9, '60', 'failed', 'save failed', '2026-01-01T00:00:00+00:00')");
        var led = Open(p, time: new ManualTime(Noon));

        var old = led.Page(0, 10).Single(r => r.FileId == 9);
        Assert.Equal((1, "2026-01-01T00:00:00+00:00"), (old.Attempts, old.LastAttemptAt));
        led.Record("run", Act(ActionKind.SetFileWatched, Rule.R2, "rk9", fileId: 9, eids: [60], when: T), Status.Failed, "save failed");

        var columns = Query(p, "PRAGMA table_info(actions)").Select(r => (string)r[1]!).ToList();
        Assert.Equal(["before", "after", "attempts", "last_attempt_at", "plex_account_id", "shoko_user_id"], columns[^6..]);
        var row = led.Page(0, 10).Single(r => r.FileId == 9);
        Assert.Equal((2, "2026-03-01T12:00:00+00:00"), (row.Attempts, row.LastAttemptAt));
        Assert.Equal(2, led.Count());
    }

    [Fact]
    public void SeenSuccessTakesTheKeyTypeOfTheKind()
    {
        var led = Open(_tmp.File("l.sqlite"));
        led.Record("run", Act(ActionKind.MarkPlexPlayed, Rule.R1, "7", eids: [50]), Status.Applied);
        led.Record("run", Set, Status.Applied);

        Assert.True(led.SeenSuccess(ActionKind.MarkPlexPlayed, "7"));
        Assert.True(led.SeenSuccess(ActionKind.SetFileWatched, 7));
        Assert.False(led.SeenSuccess(ActionKind.SetFileWatched, "7")); // a rating key is not a file id
        Assert.False(led.SeenSuccess(ActionKind.MarkPlexPlayed, 7));
        Assert.True(led.SeenSuccess(Set));
        Assert.False(led.SeenSuccess(R1));
        Assert.False(led.SeenSuccess(Act(ActionKind.Report, Rule.R4, "7")));
    }

    // --- rows of mapped users ---

    private static readonly SyncUser Partner = new(20, "partner", 2);

    private static ReconcileAction For(SyncUser user, ReconcileAction action) => action with { User = user };

    [Fact]
    public void AMappedUsersRowStoresBothIdsAndItsOwnKind()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run", For(Partner, Set), Status.Applied);
        led.Record("run", Set, Status.Applied);

        var rows = Query(p, "SELECT kind, plex_account_id, shoko_user_id FROM actions ORDER BY id");

        Assert.Equal(["set_user_file_watched", 20L, 2L], rows[0]);
        Assert.Equal(["set_file_watched", null, null], rows[1]);
        Assert.Equal(
            [(null, null), (20L, 2)],
            led.Page(0, 10).Select(r => (r.PlexAccountId, r.ShokoUserId)));
    }

    [Fact]
    public void OnlyAFileWatchCanBeAMappedUsersLedgerRow()
    {
        var led = Open(_tmp.File("l.sqlite"));

        Assert.Equal("set_user_file_watched", For(Partner, Set).LedgerKind());
        Assert.Equal("set_file_watched", Set.LedgerKind());
        Assert.Equal("mark_plex_played", R1.LedgerKind());
        Assert.Throws<ArgumentException>(() => For(Partner, R1).LedgerKind());
        Assert.Throws<ArgumentException>(() => led.Record("run", For(Partner, R1), Status.Applied));
        Assert.Throws<ArgumentException>(() => led.Record("run", For(Partner, R1), Status.Failed));
        Assert.Throws<ArgumentException>(() => led.Start("run", For(Partner, R1)));
        Assert.Equal(0, led.Count());
    }

    [Fact]
    public void AMappedUsersRowIsNotAnOwnerWatch()
    {
        var p = _tmp.File("l.sqlite");
        var log = new CapturingLogger<LedgerStore>();
        var led = Open(p, log);
        led.Record("run", For(Partner, Set), Status.Applied);

        Assert.Empty(led.AppliedSets(out var bad));
        Assert.Empty(bad);
        Assert.Empty(led.R1MarkedKeys());

        Exec(p, "UPDATE actions SET eids = 'x'"); // damaged by hand: it must not hold back the owner's writes
        Assert.Empty(led.AppliedSets(out bad));
        Assert.Empty(bad);
        Assert.Empty(log.Entries);

        // A row naming a Shoko user is never the owner's, whatever its kind says.
        Exec(p, "UPDATE actions SET eids = '50', kind = 'set_file_watched'");
        Assert.Empty(led.AppliedSets(out bad));
        Assert.Empty(bad);
        Exec(p, "UPDATE actions SET kind = 'mark_plex_played'");
        Assert.Empty(led.R1MarkedKeys());
    }

    [Fact]
    public void AlreadyWrittenIsPerShokoUserAndFile()
    {
        var led = Open(_tmp.File("l.sqlite"));
        led.Record("run", For(Partner, Set), Status.Applied);

        Assert.True(led.SeenSuccess(For(Partner, Set)));
        Assert.False(led.SeenSuccess(Set));
        Assert.False(led.SeenSuccess(ActionKind.SetFileWatched, 7));
        Assert.False(led.SeenSuccess(For(new SyncUser(20, "partner", 3), Set)));
        Assert.False(led.SeenSuccess(For(Partner, Set) with { FileId = 8 }));
        Assert.True(led.SeenSuccess(For(new SyncUser(30, "kid", 2), Set)));

        // An owner's write is not a mapped user's, and a mapped user has no R1.
        led.Record("run", R1, Status.Applied);
        led.Record("run", Set with { FileId = 9 }, Status.Applied);
        Assert.False(led.SeenSuccess(For(Partner, Set) with { FileId = 9 }));
        Assert.False(led.SeenSuccess(For(Partner, R1)));
    }

    [Fact]
    public void RepeatedFailuresAreCountedPerUser()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);

        led.Record("run", Set, Status.Failed, "save failed");
        led.Record("run", For(Partner, Set), Status.Failed, "save failed");
        led.Record("run", For(Partner, Set), Status.Failed, "save failed");

        Assert.Equal(
            [("set_file_watched", 1L), ("set_user_file_watched", 2L)],
            Query(p, "SELECT kind, attempts FROM actions ORDER BY id").Select(r => ((string)r[0]!, (long)r[1]!)));

        led.Record("run", For(new SyncUser(30, "kid", 3), Set), Status.Failed, "save failed");
        Assert.Equal(3, led.Count());
    }

    /// <summary>The actions table as rc.7 created it, with one applied owner watch.</summary>
    private const string Rc7Schema = """
        CREATE TABLE actions (
            id INTEGER PRIMARY KEY, run_id TEXT, rule TEXT, kind TEXT, rating_key TEXT, file_id INT, fid INT, eids TEXT,
            when_ts TEXT, status TEXT, detail TEXT, created_at TEXT, before TEXT, after TEXT, attempts INT,
            last_attempt_at TEXT
        );
        INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, attempts)
        VALUES ('old', 'R2', 'set_file_watched', 'rk2', 7, 12345, '50', '2026-01-01T00:00:00+00:00', 'applied', '', 'x', 1);
        """;

    [Fact]
    public void AnRc7LedgerGainsTheUserColumns()
    {
        var p = _tmp.File("l.sqlite");
        Exec(p, Rc7Schema);
        var led = Open(p);

        Assert.Equal([new PendingWatch(7, 12345, new[] { 50 }, T)], led.AppliedSets());

        var columns = Query(p, "PRAGMA table_info(actions)").Select(r => (string)r[1]!).ToList();
        Assert.Equal(["plex_account_id", "shoko_user_id"], columns[^2..]);
        var index = Query(p, "SELECT sql FROM sqlite_master WHERE name = 'ix_actions_kind_user_file_id'").Single();
        Assert.EndsWith("ON actions (kind, shoko_user_id, file_id, id)", (string)index[0]!);
        var row = Assert.Single(led.Page(0, 10));
        Assert.Equal((null, null), (row.PlexAccountId, row.ShokoUserId));
    }

    [Fact]
    public void Rc7sQueriesDoNotSeeAMappedUsersRow()
    {
        // The SQL texts below are rc.7's own (tag v0.1.0-rc.7, Storage/LedgerStore.cs), with rc.7's kinds.
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run", For(Partner, Set), Status.Applied);
        led.Record("run", For(Partner, Set), Status.Failed, "save failed");

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = p, Pooling = false }.ToString());
        db.Open();
        int Rows(string sql, params (string Name, object Value)[] parameters)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);
            using var reader = command.ExecuteReader();
            var count = 0;
            while (reader.Read())
                count++;
            return count;
        }

        Assert.Equal(0, Rows(
            "SELECT 1 FROM actions WHERE kind = $kind AND file_id = $key AND status = $status LIMIT 1",
            ("$kind", "set_file_watched"), ("$key", 7), ("$status", "applied")));
        Assert.Equal(0, Rows(
            "SELECT id, status, detail FROM actions WHERE kind = $kind AND file_id = $key AND id < $before ORDER BY id DESC LIMIT 1",
            ("$kind", "set_file_watched"), ("$key", 7), ("$before", long.MaxValue)));
        Assert.Equal(0, Rows(
            "SELECT DISTINCT rating_key FROM actions WHERE kind = $kind AND status IN ($applied, $pending, $failed)"
            + " AND rating_key IS NOT NULL",
            ("$kind", "mark_plex_played"), ("$applied", "applied"), ("$pending", "pending"), ("$failed", "failed")));
        Assert.Equal(0, Rows(
            "SELECT id, file_id, fid, eids, when_ts FROM actions WHERE kind = $kind AND status = $status ORDER BY id",
            ("$kind", "set_file_watched"), ("$status", "applied")));

        using (var delete = db.CreateCommand())
        {
            delete.CommandText = "DELETE FROM actions WHERE status NOT IN ($applied, $failed, $pending)";
            delete.Parameters.AddWithValue("$applied", "applied");
            delete.Parameters.AddWithValue("$failed", "failed");
            delete.Parameters.AddWithValue("$pending", "pending");
            Assert.Equal(0, delete.ExecuteNonQuery());
        }

        Assert.Equal(2, Rows(
            "SELECT id, run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, before, after,"
            + " COALESCE(attempts, 1), COALESCE(last_attempt_at, created_at)"
            + " FROM actions ORDER BY id DESC LIMIT $limit OFFSET $offset",
            ("$limit", 10), ("$offset", 0)));
    }

    /// <summary>The ledger as rc.9 created it, with one applied owner watch.</summary>
    private const string Rc9Schema = """
        CREATE TABLE actions (
            id INTEGER PRIMARY KEY, run_id TEXT, rule TEXT, kind TEXT, rating_key TEXT, file_id INT, fid INT, eids TEXT,
            when_ts TEXT, status TEXT, detail TEXT, created_at TEXT, before TEXT, after TEXT, attempts INT,
            last_attempt_at TEXT, plex_account_id INT, shoko_user_id INT
        );
        CREATE INDEX ix_actions_kind_status_rk ON actions (kind, status, rating_key);
        CREATE INDEX ix_actions_kind_status_file ON actions (kind, status, file_id);
        CREATE INDEX ix_actions_kind_rk_id ON actions (kind, rating_key, id);
        CREATE INDEX ix_actions_kind_file_id ON actions (kind, file_id, id);
        CREATE INDEX ix_actions_kind_user_file_id ON actions (kind, shoko_user_id, file_id, id);
        INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, attempts)
        VALUES ('old', 'R2', 'set_file_watched', 'rk2', 7, 12345, '50', '2026-01-01T00:00:00+00:00', 'applied', '', 'x', 1);
        """;

    [Fact]
    public void ALedgerFromRc9GetsThePositionsTable()
    {
        var p = _tmp.File("l.sqlite");
        using (var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = p, Pooling = false }.ToString()))
        {
            old.Open();
            LedgerStore.Execute(old, Rc9Schema);
        }
        const string Objects = "SELECT type, name, sql FROM sqlite_master WHERE tbl_name = 'actions' ORDER BY name";
        const string Rows = "SELECT * FROM actions";
        var (objects, rows) = (Query(p, Objects), Query(p, Rows));

        Assert.Equal(1, Open(p).Count());

        Assert.Equal(
            ["rating_key", "file_id", "server", "shoko_user_id", "plex_ms", "shoko_ms", "seen_at", "result", "direction", "from_ms", "to_ms", "result_at"],
            Query(p, "PRAGMA table_info(positions)").Select(r => (string)r[1]!));
        Assert.Equal(objects, Query(p, Objects));
        Assert.Equal(rows, Query(p, Rows));
    }

    [Fact]
    public void PositionsAreNotLedgerRows()
    {
        var led = Open(_tmp.File("l.sqlite"));
        led.Record("run", Set, Status.Applied);
        var positions = new PositionStore(led);

        positions.Seen("rk1", 7, new PositionScope("server", 1), 100_000, 90_000);
        positions.Copied("rk2", 8, new PositionScope("server", 1), 100_000, 100_000, PositionRow.ToPlex, 0, 100_000, applied: true);

        Assert.Equal(1, led.Count());
        Assert.Equal("rk2", Assert.Single(led.Page(0, 10)).RatingKey);
    }

    [Fact]
    public void Rc9WorksWithALedgerThatHoldsPositions()
    {
        // The SQL texts below are rc.9's own (tag v0.1.0-rc.9, Storage/LedgerStore.cs).
        var p = _tmp.File("l.sqlite");
        using (var led = Open(p))
        {
            led.Record("run", Set, Status.Applied);
            new PositionStore(led).Conflict("rk9", 9, new PositionScope("server", 1), 100_000, 90_000);
        }
        var positions = Query(p, "SELECT * FROM positions");

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = p, Pooling = false }.ToString()))
        {
            db.Open();
            // Opening: the schema without the positions table, the columns it looks for and its clean-up.
            LedgerStore.Execute(db, """
                CREATE TABLE IF NOT EXISTS actions (id INTEGER PRIMARY KEY);
                CREATE INDEX IF NOT EXISTS ix_actions_kind_status_rk ON actions (kind, status, rating_key);
                CREATE INDEX IF NOT EXISTS ix_actions_kind_status_file ON actions (kind, status, file_id);
                CREATE INDEX IF NOT EXISTS ix_actions_kind_rk_id ON actions (kind, rating_key, id);
                CREATE INDEX IF NOT EXISTS ix_actions_kind_file_id ON actions (kind, file_id, id);
                CREATE INDEX IF NOT EXISTS ix_actions_kind_user_file_id ON actions (kind, shoko_user_id, file_id, id);
                """);
            LedgerStore.Execute(
                db,
                "DELETE FROM actions WHERE status NOT IN ($applied, $failed, $pending)",
                ("$applied", "applied"), ("$failed", "failed"), ("$pending", "pending"));
            using var insert = LedgerStore.Command(
                db,
                "INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail,"
                + " created_at, before, after, attempts, plex_account_id, shoko_user_id) VALUES ($run_id, $rule, $kind, $rating_key,"
                + " $file_id, $fid, $eids, $when_ts, $status, $detail, $created_at, $before, $after, 1, $account, $user) RETURNING id",
                ("$run_id", "rc9"), ("$rule", "R1"), ("$kind", "mark_plex_played"), ("$rating_key", "rk9"), ("$file_id", null),
                ("$fid", null), ("$eids", "50"), ("$when_ts", null), ("$status", "pending"), ("$detail", ""), ("$created_at", "x"),
                ("$before", null), ("$after", null), ("$account", null), ("$user", null));
            Assert.Equal(2L, insert.ExecuteScalar());
            LedgerStore.Execute(
                db,
                "UPDATE actions SET status = $status, detail = $detail, before = $before, after = $after"
                + " WHERE id = $id AND status = $pending",
                ("$status", "applied"), ("$detail", ""), ("$before", null), ("$after", null), ("$id", 2), ("$pending", "pending"));
        }

        Assert.Equal([[2L, "rk9"], [1L, "rk2"]], Query(
            p,
            "SELECT id, rating_key, run_id, rule, kind, file_id, fid, eids, when_ts, status, detail, created_at, before, after,"
            + " COALESCE(attempts, 1), COALESCE(last_attempt_at, created_at), plex_account_id, shoko_user_id"
            + " FROM actions ORDER BY id DESC").Select(row => row[..2]));
        Assert.Equal(["rk9"], Query(
            p,
            "SELECT DISTINCT rating_key FROM actions WHERE kind = 'mark_plex_played' AND status IN ('applied', 'pending', 'failed')"
            + " AND rating_key IS NOT NULL AND shoko_user_id IS NULL").Select(row => row[0]));
        Assert.Equal([1L], Query(
            p,
            "SELECT id, file_id, fid, eids, when_ts FROM actions WHERE kind = 'set_file_watched' AND status = 'applied'"
            + " AND shoko_user_id IS NULL ORDER BY id").Select(row => row[0]));
        Assert.Equal(positions, Query(p, "SELECT * FROM positions"));
    }

    // --- a ledger that cannot be opened ---

    [Fact]
    public void ConstructingAStoreTouchesNeitherTheFileNorItsDirectory()
    {
        var directory = _tmp.File("not-yet");

        Open(Path.Combine(directory, "l.sqlite"));

        Assert.False(Directory.Exists(directory));
    }

    private static byte[] Garbage()
    {
        var bytes = new byte[8192];
        new Random(7).NextBytes(bytes);
        return bytes;
    }

    private static IEnumerable<Action<LedgerStore>> EveryOperation() =>
    [
        led => led.Count(),
        led => led.Page(0, 10),
        led => led.SeenSuccess(ActionKind.MarkPlexPlayed, "rk1"),
        led => led.R1MarkedKeys(),
        led => led.AppliedSets(),
        led => led.Start("run", R1),
        led => led.Finish(1, Status.Applied),
        led => led.Record("run", Set, Status.Applied),
    ];

    [Fact]
    public void AFileOfGarbageMakesEveryOperationThrowLedgerUnavailableAndIsLeftAlone()
    {
        var p = _tmp.File("l.sqlite");
        File.WriteAllBytes(p, Garbage());
        var log = new CapturingLogger<LedgerStore>();
        var led = Open(p, log);

        foreach (var operation in EveryOperation())
        {
            var ex = Assert.Throws<LedgerUnavailableException>(() => operation(led));
            Assert.Equal(LedgerUnavailableException.Corrupt, ex.Cause);
            Assert.Contains("corrupt", ex.Message);
            Assert.DoesNotContain(_tmp.Path, ex.ToString());
        }

        Assert.Equal(Garbage(), File.ReadAllBytes(p));
        var (level, message) = Assert.Single(log.Entries); // one warning, not one per attempt
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("corrupt", message);
        Assert.DoesNotContain(_tmp.Path, message);
    }

    [Fact]
    public void TheSameStoreWorksOnceTheFileIsReplacedWithAValidLedger()
    {
        var p = _tmp.File("l.sqlite");
        var good = _tmp.File("good.sqlite");
        using (var other = new LedgerStore(good))
            other.Record("run", Set, Status.Applied);
        File.WriteAllBytes(p, Garbage());
        var led = Open(p);
        Assert.Throws<LedgerUnavailableException>(() => led.Count());

        File.Copy(good, p, overwrite: true);

        Assert.Equal(1, led.Count());
        Assert.True(led.SeenSuccess(ActionKind.SetFileWatched, 7));
        led.Record("run", R1, Status.Applied);
        Assert.Equal(2, led.Count());
    }

    [Fact]
    public void APathThatCannotBeOpenedIsReportedAsInaccessible()
    {
        var p = _tmp.File("l.sqlite");
        Directory.CreateDirectory(p); // a directory where the file should be

        var ex = Assert.Throws<LedgerUnavailableException>(() => Open(p).Count());

        Assert.Equal(LedgerUnavailableException.Inaccessible, ex.Cause);
        Assert.DoesNotContain(_tmp.Path, ex.ToString());
    }

    [Theory]
    [InlineData(26, "corrupt")]
    [InlineData(11, "corrupt")]
    [InlineData(5, "locked")]
    [InlineData(6, "locked")]
    [InlineData(8, "read-only")]
    [InlineData(14, "inaccessible")]
    [InlineData(10, "inaccessible")]
    public void SqliteErrorsAboutTheFileMapToACause(int code, string cause)
    {
        var failure = new SqliteException("unable to use /secret/path/ledger.sqlite", code);

        var opening = LedgerUnavailableException.For(failure, opening: true);
        var later = LedgerUnavailableException.For(failure, opening: false);

        Assert.Equal((cause, cause), (opening?.Cause, later?.Cause));
        Assert.DoesNotContain("secret", opening!.ToString());
    }

    [Fact]
    public void OtherErrorsAreUnavailableOnlyWhileOpening()
    {
        var sqlError = new SqliteException("near x: syntax error", 1);

        Assert.Equal(LedgerUnavailableException.Unknown, LedgerUnavailableException.For(sqlError, opening: true)?.Cause);
        Assert.Null(LedgerUnavailableException.For(sqlError, opening: false));
        Assert.Null(LedgerUnavailableException.For(new InvalidOperationException("bug"), opening: true));
        Assert.Equal(LedgerUnavailableException.Inaccessible, LedgerUnavailableException.For(new IOException("/secret"), opening: true)?.Cause);
    }

    [Fact]
    public void ADisposedStoreDoesNotReopen()
    {
        var p = _tmp.File("l.sqlite");
        var led = Open(p);
        led.Record("run", Set, Status.Applied);
        led.Dispose();

        Assert.Throws<ObjectDisposedException>(() => led.Count());
        Assert.Throws<ObjectDisposedException>(() => led.Record("run", R1, Status.Applied));
    }

    private sealed class NoRowIdLedger(string path) : LedgerStore(path)
    {
        protected internal override object? ExecuteInsert(SqliteCommand command) => null;
    }

    [Fact]
    public void InsertWithoutRowIdRaises()
    {
        using var led = new NoRowIdLedger(_tmp.File("l.sqlite"));
        var ex = Assert.Throws<InvalidOperationException>(() => led.Start("run", R1));
        Assert.Contains("no row id", ex.Message);
    }
}
