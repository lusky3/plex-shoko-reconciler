using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// SQLite ledger: audit and idempotency record of writes the reconciler attempted.
/// <para>
/// It stores only <c>applied</c> and <c>failed</c> rows, plus <c>pending</c> R1 rows: an R1 row is written before the
/// Plex scrobble is sent and finished right after, so a crash in between still leaves a record that the reconciler
/// may have marked that item. Planned/skipped/capped/reported actions go to the per-run CSV report alone, so the
/// ledger grows with real writes, not with every poll. A write that fails the same way run after run keeps one row:
/// each repeat raises that row's <c>attempts</c> and sets its <c>last_attempt_at</c>.
/// </para>
/// The schema is the one of the PXAR container's <c>ledger.sqlite</c>, so an existing ledger can be carried over.
/// Columns added since are nullable. A row with a <c>shoko_user_id</c> is a mapped user's file watch and has a
/// <c>kind</c> of its own (<see cref="Wire.UserSetWatched"/>); every other row is the owner's. The <c>positions</c>
/// table in the same file is <see cref="PositionStore"/>'s.
/// <para>
/// Constructing the store touches nothing. The first operation opens and migrates the database; when that fails,
/// it and every later operation throw <see cref="LedgerUnavailableException"/> and the next one tries again. The
/// file is never recreated or replaced.
/// </para>
/// </summary>
public class LedgerStore : IDisposable
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS actions (
            id INTEGER PRIMARY KEY,
            run_id TEXT,
            rule TEXT,
            kind TEXT,
            rating_key TEXT,
            file_id INT,
            fid INT,
            eids TEXT,
            when_ts TEXT,
            status TEXT,
            detail TEXT,
            created_at TEXT,
            before TEXT,
            after TEXT,
            attempts INT,
            last_attempt_at TEXT,
            plex_account_id INT,
            shoko_user_id INT
        );
        CREATE INDEX IF NOT EXISTS ix_actions_kind_status_rk ON actions (kind, status, rating_key);
        CREATE INDEX IF NOT EXISTS ix_actions_kind_status_file ON actions (kind, status, file_id);
        CREATE INDEX IF NOT EXISTS ix_actions_kind_rk_id ON actions (kind, rating_key, id);
        CREATE INDEX IF NOT EXISTS ix_actions_kind_file_id ON actions (kind, file_id, id);
        CREATE TABLE IF NOT EXISTS positions (
            rating_key TEXT PRIMARY KEY,
            file_id INT,
            server TEXT,
            shoko_user_id INT NOT NULL,
            plex_ms INT,
            shoko_ms INT,
            seen_at TEXT,
            result TEXT,
            direction TEXT,
            from_ms INT,
            to_ms INT,
            result_at TEXT
        );
        """;

    // Static statements only (no SQL built from strings).
    private static readonly IReadOnlyDictionary<string, string> AddColumn = new Dictionary<string, string>
    {
        ["before"] = "ALTER TABLE actions ADD COLUMN before TEXT",
        ["after"] = "ALTER TABLE actions ADD COLUMN after TEXT",
        ["attempts"] = "ALTER TABLE actions ADD COLUMN attempts INT",
        ["last_attempt_at"] = "ALTER TABLE actions ADD COLUMN last_attempt_at TEXT",
        ["plex_account_id"] = "ALTER TABLE actions ADD COLUMN plex_account_id INT",
        ["shoko_user_id"] = "ALTER TABLE actions ADD COLUMN shoko_user_id INT",
    };

    // Not part of Schema: on an older ledger the column exists only once AddMissingColumns has run.
    private const string UserIndex =
        "CREATE INDEX IF NOT EXISTS ix_actions_kind_user_file_id ON actions (kind, shoko_user_id, file_id, id)";

    // Static queries only: the key column depends on the action kind.
    private const string SeenRatingKeyQuery =
        "SELECT 1 FROM actions WHERE kind = $kind AND rating_key = $key AND status = $status LIMIT 1";

    private const string SeenFileIdQuery =
        "SELECT 1 FROM actions WHERE kind = $kind AND file_id = $key AND status = $status LIMIT 1";

    internal const string NewestForRatingKeyQuery =
        "SELECT id, status, detail FROM actions WHERE kind = $kind AND rating_key = $key AND id < $before ORDER BY id DESC LIMIT 1";

    internal const string NewestForFileIdQuery =
        "SELECT id, status, detail FROM actions WHERE kind = $kind AND file_id = $key AND id < $before ORDER BY id DESC LIMIT 1";

    // A mapped user's rows: the same Shoko user and the same file are the same write.
    internal const string SeenUserFileIdQuery =
        "SELECT 1 FROM actions WHERE kind = $kind AND shoko_user_id = $user AND file_id = $key AND status = $status LIMIT 1";

    internal const string NewestForUserFileIdQuery =
        "SELECT id, status, detail FROM actions WHERE kind = $kind AND shoko_user_id = $user AND file_id = $key AND id < $before"
        + " ORDER BY id DESC LIMIT 1";

    /// <summary>Final states of a write.</summary>
    public static readonly IReadOnlyList<Status> FinalStatuses = [Status.Applied, Status.Failed];

    private readonly string _path;
    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private SqliteConnection? _db;
    private string? _loggedCause;
    private bool _disposed;

    public LedgerStore(string path, ILogger<LedgerStore>? logger = null, TimeProvider? time = null)
    {
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _path = path;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _db?.Dispose();
            _db = null;
        }
        GC.SuppressFinalize(this);
    }

    // ---- opening ---------------------------------------------------------------------------------------------

    /// <summary>The store's own connection, opened and migrated on first use.</summary>
    private SqliteConnection Db()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _db ??= Open();
        }
    }

    private SqliteConnection Open()
    {
        SqliteConnection? db = null;
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            db = new SqliteConnection(_connectionString);
            db.Open();
            Execute(db, Schema);
            AddMissingColumns(db);
            Execute(db, UserIndex);
            // A ledger carried over from a PXAR container that still stored every planned action holds dry_run,
            // capped, skipped and reported rows. The plugin has never written such rows (see RequireFinal), so this
            // can go once carrying over a PXAR ledger is no longer supported.
            int removed;
            using (var delete = Command(
                db,
                "DELETE FROM actions WHERE status NOT IN ($applied, $failed, $pending)",
                ("$applied", Status.Applied.Value()),
                ("$failed", Status.Failed.Value()),
                ("$pending", Status.Pending.Value())))
            {
                removed = delete.ExecuteNonQuery();
            }
            // Said once: the rows are gone, so the next open finds none.
            if (removed > 0)
                _logger.LogWarning("removed {Count} ledger rows with a status the plugin does not use", removed);
            _loggedCause = null;
            return db;
        }
        catch (Exception ex)
        {
            db?.Dispose();
            if (LedgerUnavailableException.For(ex, opening: true) is not { } unavailable)
                throw;
            // The UI and every poll ask again, so say it once per cause and not once per attempt.
            if (_loggedCause != unavailable.Cause)
            {
                _loggedCause = unavailable.Cause;
                _logger.LogWarning("{Reason}; nothing is written until it can be opened", unavailable.Message);
            }
            throw unavailable;
        }
    }

    /// <summary>
    /// Runs a statement group on the store's connection, one caller at a time: a connection is not thread-safe, and
    /// <see cref="PositionStore"/> is read for a page view while a run writes.
    /// </summary>
    internal T Use<T>(Func<SqliteConnection, T> operation)
    {
        lock (_gate)
        {
            var db = Db();
            return Mapped(() => operation(db));
        }
    }

    private static T Mapped<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (SqliteException ex) when (LedgerUnavailableException.For(ex, opening: false) is { } unavailable)
        {
            throw unavailable;
        }
    }

    /// <summary>
    /// Runs a query on a connection of its own, so a page view never interleaves with the runner's statements on
    /// the shared one. The shared connection is opened first: that is what creates and migrates the schema.
    /// </summary>
    private T Read<T>(Func<SqliteConnection, T> query)
    {
        Db();
        return Mapped(() =>
        {
            using var db = new SqliteConnection(_connectionString);
            db.Open();
            return query(db);
        });
    }

    internal static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal static void Execute(SqliteConnection db, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, sql, parameters);
        command.ExecuteNonQuery();
    }

    // ---- reads -----------------------------------------------------------------------------------------------

    /// <summary>Number of ledger rows.</summary>
    public long Count() =>
        Read(db =>
        {
            using var command = Command(db, "SELECT COUNT(*) FROM actions");
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        });

    /// <summary>One page of ledger rows, newest first, for the web UI.</summary>
    public IReadOnlyList<LedgerRow> Page(int offset, int limit) => Read(db => ReadPage(db, offset, limit));

    private static List<LedgerRow> ReadPage(SqliteConnection db, int offset, int limit)
    {
        using var command = Command(
            db,
            "SELECT id, run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, before, after,"
            + " COALESCE(attempts, 1), COALESCE(last_attempt_at, created_at), plex_account_id, shoko_user_id"
            + " FROM actions ORDER BY id DESC LIMIT $limit OFFSET $offset",
            ("$limit", Math.Max(limit, 0)),
            ("$offset", Math.Max(offset, 0)));
        using var reader = command.ExecuteReader();
        var rows = new List<LedgerRow>();
        while (reader.Read())
            rows.Add(new LedgerRow(
                reader.GetInt64(0),
                Text(reader, 1),
                Text(reader, 2),
                Text(reader, 3),
                Text(reader, 4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6),
                Text(reader, 7),
                Text(reader, 8),
                Text(reader, 9),
                Text(reader, 10),
                Text(reader, 11),
                Text(reader, 12),
                Text(reader, 13),
                TryInt32(reader.GetValue(14), out var attempts) ? attempts : 1,
                Text(reader, 15),
                reader.IsDBNull(16) ? null : reader.GetInt64(16),
                !reader.IsDBNull(17) && TryInt32(reader.GetValue(17), out var shokoUserId) ? shokoUserId : null));
        return rows;
    }

    internal static string Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "";

    /// <summary>
    /// Add the columns a ledger created before they existed lacks: the before/after audit state, the attempt counter
    /// and the mapped user's two ids. Old rows hold NULL in them.
    /// </summary>
    private static void AddMissingColumns(SqliteConnection db)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        using (var command = Command(db, "PRAGMA table_info(actions)"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                present.Add(reader.GetString(1));
        }
        foreach (var (column, statement) in AddColumn)
        {
            if (!present.Contains(column))
                Execute(db, statement);
        }
    }

    /// <summary>
    /// True when this write was already applied: an R1 for its rating key, a SET for its Shoko file id, and for a
    /// mapped user a SET for that Shoko user and file id.
    /// </summary>
    public bool SeenSuccess(ReconcileAction action) => action switch
    {
        { User: { } user, Kind: ActionKind.SetFileWatched, FileId: { } fileId } =>
            Seen(SeenUserFileIdQuery, action.LedgerKind(), fileId, user.ShokoUserId),
        { User: not null } => false,
        { Kind: ActionKind.MarkPlexPlayed, RatingKey: { } ratingKey } => SeenSuccess(action.Kind, ratingKey),
        { Kind: ActionKind.SetFileWatched, FileId: { } fileId } => SeenSuccess(action.Kind, fileId),
        _ => false,
    };

    /// <summary>True when Plex item <paramref name="ratingKey"/> was already marked played. Other kinds have no rating key.</summary>
    public bool SeenSuccess(ActionKind kind, string ratingKey) =>
        kind == ActionKind.MarkPlexPlayed && Seen(SeenRatingKeyQuery, kind.Value(), ratingKey);

    /// <summary>True when Shoko file <paramref name="fileId"/> was already set watched. Other kinds have no file id.</summary>
    public bool SeenSuccess(ActionKind kind, int fileId) =>
        kind == ActionKind.SetFileWatched && Seen(SeenFileIdQuery, kind.Value(), fileId);

    /// <param name="shokoUserId">Only <see cref="SeenUserFileIdQuery"/> names it; the owner's queries ignore it.</param>
    private bool Seen(string query, string kind, object key, int? shokoUserId = null) =>
        Use(db =>
        {
            using var command = Command(db, query, ("$kind", kind), ("$key", key), ("$user", shokoUserId), ("$status", Status.Applied.Value()));
            return command.ExecuteScalar() is not null;
        });

    /// <summary>
    /// Rating keys the reconciler marked played in Plex (R1), or may have: applied, pending and failed rows. A failed
    /// scrobble counts too, because Plex may have applied it before the request timed out. Owner rows only.
    /// </summary>
    public IReadOnlySet<string> R1MarkedKeys() => Use(ReadR1MarkedKeys);

    private static HashSet<string> ReadR1MarkedKeys(SqliteConnection db)
    {
        using var command = Command(
            db,
            "SELECT DISTINCT rating_key FROM actions WHERE kind = $kind AND status IN ($applied, $pending, $failed)"
            + " AND rating_key IS NOT NULL AND shoko_user_id IS NULL",
            ("$kind", ActionKind.MarkPlexPlayed.Value()),
            ("$applied", Status.Applied.Value()),
            ("$pending", Status.Pending.Value()),
            ("$failed", Status.Failed.Value()));
        using var reader = command.ExecuteReader();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            keys.Add(reader.GetString(0));
        return keys;
    }

    /// <summary>The owner's applied file watches, in write order (the snapshot may not show them yet), without the unreadable ones.</summary>
    public IReadOnlyList<PendingWatch> AppliedSets() => AppliedSets(out _);

    /// <summary>
    /// The owner's applied file watches, in write order (the snapshot may not show them yet). A row that cannot be read (a
    /// carried-over or hand-edited ledger) is left out, logged and named in <paramref name="unreadableRowIds"/>:
    /// the list is then incomplete, and the planner would take a later file of that row's episode for a first watch.
    /// </summary>
    public IReadOnlyList<PendingWatch> AppliedSets(out IReadOnlyList<long> unreadableRowIds)
    {
        var (watches, unreadable) = Use(ReadAppliedSets);
        unreadableRowIds = unreadable;
        return watches;
    }

    private (List<PendingWatch> Watches, List<long> Unreadable) ReadAppliedSets(SqliteConnection db)
    {
        using var command = Command(
            db,
            "SELECT id, file_id, fid, eids, when_ts FROM actions WHERE kind = $kind AND status = $status AND shoko_user_id IS NULL"
            + " ORDER BY id",
            ("$kind", ActionKind.SetFileWatched.Value()),
            ("$status", Status.Applied.Value()));
        using var reader = command.ExecuteReader();
        var watches = new List<PendingWatch>();
        var unreadable = new List<long>();
        while (reader.Read())
        {
            if (ReadWatch(reader) is { } watch)
            {
                watches.Add(watch);
                continue;
            }
            unreadable.Add(reader.GetInt64(0));
            _logger.LogWarning(
                "ledger row {RowId} cannot be read: its file id, episode ids or time is missing or malformed, or its AniDB file id is malformed",
                reader.GetInt64(0));
        }
        return (watches, unreadable);
    }

    /// <summary>The applied watch in the current row, or null when a column is missing or malformed.</summary>
    private static PendingWatch? ReadWatch(SqliteDataReader reader) =>
        ParseWatch(Value(reader, 1), Value(reader, 2), Text(reader, 3), reader.IsDBNull(4) ? null : Text(reader, 4));

    internal static object? Value(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetValue(i);

    /// <summary>An applied watch from its raw column values, or null when one is missing or malformed.</summary>
    private static PendingWatch? ParseWatch(object? fileIdValue, object? fidValue, string eidsText, string? whenText)
    {
        if (fileIdValue is null || whenText is null || !TryInt32(fileIdValue, out var fileId))
            return null;
        int? fid = null;
        if (fidValue is not null)
        {
            if (!TryInt32(fidValue, out var value))
                return null;
            fid = value;
        }
        var eids = new List<int>();
        foreach (var part in eidsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var eid))
                return null;
            eids.Add(eid);
        }
        // Same reading as IsoTime.Parse (no offset means UTC), without the exception.
        if (!DateTimeOffset.TryParse(whenText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
            return null;
        return new PendingWatch(fileId, fid, eids.ToArray(), when);
    }

    /// <summary>SQLite hands an integer column back as <see cref="long"/>, and as text when the stored value is not a number.</summary>
    private static bool TryInt32(object value, out int result)
    {
        if (value is long number and >= int.MinValue and <= int.MaxValue)
        {
            result = (int)number;
            return true;
        }
        result = 0;
        return false;
    }

    /// <summary>Store a pending R1 row before its scrobble is sent and return its id for <see cref="Finish"/>.</summary>
    public long Start(string runId, ReconcileAction action)
    {
        if (action.Kind != ActionKind.MarkPlexPlayed || action.User is not null)
            throw new ArgumentException("only the owner's R1 writes get a pending ledger row", nameof(action));
        return Use(db => Insert(db, runId, action, Status.Pending, "", null, null));
    }

    /// <summary>
    /// Turn a pending row into the write's final state (applied or failed). A failure that repeats the item's
    /// previous one is counted on that earlier row, and the pending row goes away in the same transaction.
    /// </summary>
    public void Finish(
        long rowId,
        Status status,
        string detail = "",
        IReadOnlyDictionary<string, object?>? before = null,
        IReadOnlyDictionary<string, object?>? after = null)
    {
        RequireFinal(status);
        Use(db =>
        {
            if (status == Status.Failed && MergeIntoEarlierFailure(db, rowId, detail))
                return true;
            Execute(
                db,
                "UPDATE actions SET status = $status, detail = $detail, before = $before, after = $after"
                + " WHERE id = $id AND status = $pending",
                ("$status", status.Value()),
                ("$detail", detail),
                ("$before", JsonOrNull(before)),
                ("$after", JsonOrNull(after)),
                ("$id", rowId),
                ("$pending", Status.Pending.Value()));
            return true;
        });
    }

    /// <summary>
    /// Store one applied or failed write; before/after (JSON) are the audited state around it. A failure that
    /// repeats the previous one of the same write is counted on that row and adds none.
    /// </summary>
    public void Record(
        string runId,
        ReconcileAction action,
        Status status,
        string detail = "",
        IReadOnlyDictionary<string, object?>? before = null,
        IReadOnlyDictionary<string, object?>? after = null)
    {
        RequireFinal(status);
        Use(db =>
        {
            if (status == Status.Failed && RepeatedFailure(db, action, detail) is { } earlier)
                CountAttempt(db, earlier);
            else
                Insert(db, runId, action, status, detail, before, after);
            return true;
        });
    }

    // ---- repeated failures -----------------------------------------------------------------------------------

    /// <summary>
    /// The row to count another attempt on: the newest row of the same write (older than <paramref name="beforeId"/>)
    /// when it is a failure with the same detail. Null when the write last succeeded, failed differently or has no row.
    /// </summary>
    private static long? RepeatedFailure(SqliteConnection db, ReconcileAction action, string detail, long beforeId = long.MaxValue)
    {
        var (query, key) = action switch
        {
            { User: not null, Kind: ActionKind.SetFileWatched, FileId: { } fileId } => (NewestForUserFileIdQuery, (object)fileId),
            { User: not null } => (null, null),
            { Kind: ActionKind.MarkPlexPlayed, RatingKey: { } ratingKey } => (NewestForRatingKeyQuery, ratingKey),
            { Kind: ActionKind.SetFileWatched, FileId: { } fileId } => (NewestForFileIdQuery, fileId),
            _ => (null, null),
        };
        return query is null
            ? null
            : RepeatedFailure(db, query, action.LedgerKind(), key!, detail, beforeId, action.User?.ShokoUserId);
    }

    private static long? RepeatedFailure(
        SqliteConnection db, string query, string kind, object key, string detail, long beforeId, int? shokoUserId = null)
    {
        using var command = Command(db, query, ("$kind", kind), ("$key", key), ("$before", beforeId), ("$user", shokoUserId));
        using var reader = command.ExecuteReader();
        if (!reader.Read() || Text(reader, 1) != Status.Failed.Value() || Text(reader, 2) != detail)
            return null;
        return reader.GetInt64(0);
    }

    private void CountAttempt(SqliteConnection db, long rowId) =>
        Execute(
            db,
            "UPDATE actions SET attempts = COALESCE(attempts, 1) + 1, last_attempt_at = $now WHERE id = $id",
            ("$now", IsoTime.Utc(_time.GetUtcNow())),
            ("$id", rowId));

    /// <summary>
    /// An R1 that failed the way its previous attempt did: count it on the earlier row and drop the pending one.
    /// Both happen in one transaction, so the rating key has a row at every moment and stays marked.
    /// </summary>
    private bool MergeIntoEarlierFailure(SqliteConnection db, long pendingId, string detail)
    {
        string ratingKey;
        using (var command = Command(
            db,
            "SELECT rating_key FROM actions WHERE id = $id AND kind = $kind AND status = $pending AND rating_key IS NOT NULL",
            ("$id", pendingId),
            ("$kind", ActionKind.MarkPlexPlayed.Value()),
            ("$pending", Status.Pending.Value())))
        {
            if (command.ExecuteScalar() is not string found)
                return false;
            ratingKey = found;
        }
        if (RepeatedFailure(db, NewestForRatingKeyQuery, ActionKind.MarkPlexPlayed.Value(), ratingKey, detail, pendingId) is not { } earlier)
            return false;
        using var transaction = db.BeginTransaction();
        CountAttempt(db, earlier);
        Execute(db, "DELETE FROM actions WHERE id = $id", ("$id", pendingId));
        transaction.Commit();
        return true;
    }

    private static void RequireFinal(Status status)
    {
        if (!FinalStatuses.Contains(status))
            throw new ArgumentException($"the ledger records only applied or failed writes, not {status}", nameof(status));
    }

    private static string? JsonOrNull(IReadOnlyDictionary<string, object?>? value) =>
        value is null ? null : PythonJson.Dumps(value);

    private long Insert(
        SqliteConnection db,
        string runId,
        ReconcileAction action,
        Status status,
        string detail,
        IReadOnlyDictionary<string, object?>? before,
        IReadOnlyDictionary<string, object?>? after)
    {
        var when = IsoTime.Utc(action.When);
        using var command = Command(
            db,
            "INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail,"
            + " created_at, before, after, attempts, plex_account_id, shoko_user_id) VALUES ($run_id, $rule, $kind, $rating_key,"
            + " $file_id, $fid, $eids, $when_ts, $status, $detail, $created_at, $before, $after, 1, $account, $user) RETURNING id",
            ("$run_id", runId),
            ("$rule", action.Rule.Value()),
            ("$kind", action.LedgerKind()),
            ("$rating_key", action.RatingKey),
            ("$file_id", action.FileId),
            ("$fid", action.Fid),
            ("$eids", string.Join(',', action.Eids)),
            ("$when_ts", when == "" ? null : when),
            ("$status", status.Value()),
            ("$detail", detail),
            ("$created_at", IsoTime.Utc(_time.GetUtcNow())),
            ("$before", JsonOrNull(before)),
            ("$after", JsonOrNull(after)),
            ("$account", action.User?.PlexAccountId),
            ("$user", action.User?.ShokoUserId));
        var id = ExecuteInsert(command);
        return id is null or DBNull
            ? throw new InvalidOperationException("ledger insert returned no row id")
            : Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    /// <summary>Runs an INSERT ... RETURNING id and returns the new row id (a seam for tests).</summary>
    protected internal virtual object? ExecuteInsert(SqliteCommand command) => command.ExecuteScalar();

    // ---- carrying over the PXAR container's ledger -----------------------------------------------------------

    /// <summary>Put in front of the run id of every imported row, so the Ledger page shows where it came from.</summary>
    public const string PxarRunIdPrefix = "pxar:";

    /// <summary>
    /// Copies the writes recorded in a PXAR container's <c>ledger.sqlite</c> into this ledger, so the planner treats
    /// them as its own: Plex items PXAR marked played (R1, applied, pending or failed, since such a scrobble may still have
    /// landed) and file watches it applied (R2 and R3). Everything else is left out and counted as skipped:
    /// failed, planned or unknown rows, and rows the planner could not read, because an unreadable applied watch
    /// holds back every Shoko write. Imported rows keep PXAR's columns and get <see cref="PxarRunIdPrefix"/> in
    /// front of their run id; a row imported before is not added again. The source file is opened read-only.
    /// </summary>
    /// <exception cref="InvalidDataException">The file has no PXAR <c>actions</c> table.</exception>
    public PxarImportResult ImportPxar(string sourcePath) =>
        new PxarLedgerImporter(Use, ParseWatch).Import(sourcePath);
}

/// <summary>One ledger row as the web UI shows it; absent text columns are empty strings.</summary>
/// <param name="Attempts">How often the write was tried with this result: above 1 only for a failure that repeated.</param>
/// <param name="LastAttemptAt">When it was last tried; the same as <paramref name="CreatedAt"/> for a single attempt.</param>
/// <param name="PlexAccountId">The mapped user's Plex account; <c>null</c> on an owner row.</param>
/// <param name="ShokoUserId">The mapped user's Shoko user; <c>null</c> on an owner row.</param>
public sealed record LedgerRow(
    long Id,
    string RunId,
    string Rule,
    string Kind,
    string RatingKey,
    long? FileId,
    long? Fid,
    string Eids,
    string When,
    string Status,
    string Detail,
    string CreatedAt,
    string Before,
    string After,
    int Attempts = 1,
    string LastAttemptAt = "",
    long? PlexAccountId = null,
    int? ShokoUserId = null);
