using Microsoft.Data.Sqlite;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// SQLite ledger: audit and idempotency record of writes the reconciler attempted.
/// <para>
/// It stores only <c>applied</c> and <c>failed</c> rows, plus <c>pending</c> R1 rows: an R1 row is written before the
/// Plex scrobble is sent and finished right after, so a crash in between still leaves a record that the reconciler
/// may have marked that item. Planned/skipped/capped/reported actions go to the per-run CSV report alone, so the
/// ledger grows with real writes, not with every poll.
/// </para>
/// The schema is the one of the PXAR container's <c>ledger.sqlite</c>, so an existing ledger can be carried over.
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
            after TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_actions_kind_status_rk ON actions (kind, status, rating_key);
        CREATE INDEX IF NOT EXISTS ix_actions_kind_status_file ON actions (kind, status, file_id);
        """;

    // Static statements only (no SQL built from strings).
    private static readonly IReadOnlyDictionary<string, string> AddColumn = new Dictionary<string, string>
    {
        ["before"] = "ALTER TABLE actions ADD COLUMN before TEXT",
        ["after"] = "ALTER TABLE actions ADD COLUMN after TEXT",
    };

    // Static queries only: the key column depends on the action kind.
    private static readonly IReadOnlyDictionary<ActionKind, string> SeenSuccessQuery = new Dictionary<ActionKind, string>
    {
        [ActionKind.MarkPlexPlayed] = "SELECT 1 FROM actions WHERE kind = $kind AND rating_key = $key AND status = $status LIMIT 1",
        [ActionKind.SetFileWatched] = "SELECT 1 FROM actions WHERE kind = $kind AND file_id = $key AND status = $status LIMIT 1",
    };

    /// <summary>Final states of a write.</summary>
    public static readonly IReadOnlyList<Status> FinalStatuses = [Status.Applied, Status.Failed];

    private readonly SqliteConnection _db;

    public LedgerStore(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        _db = new SqliteConnection(connectionString);
        _db.Open();
        Execute(Schema);
        AddMissingColumns();
        // rows from versions that also stored planned/skipped actions: the ledger only audits writes
        Execute(
            "DELETE FROM actions WHERE status NOT IN ($applied, $failed, $pending)",
            ("$applied", Status.Applied.Value()),
            ("$failed", Status.Failed.Value()),
            ("$pending", Status.Pending.Value()));
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        command.ExecuteNonQuery();
    }

    /// <summary>Add the before/after audit columns to a ledger created before they existed (old rows: NULL).</summary>
    private void AddMissingColumns()
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        using (var command = Command("PRAGMA table_info(actions)"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                present.Add(reader.GetString(1));
        }
        foreach (var (column, statement) in AddColumn)
        {
            if (!present.Contains(column))
                Execute(statement);
        }
    }

    /// <summary>
    /// True when an action of this kind was already applied for the key (rating key for MarkPlexPlayed, Shoko file
    /// id for SetFileWatched).
    /// </summary>
    public bool SeenSuccess(ActionKind kind, object? key)
    {
        if (!SeenSuccessQuery.TryGetValue(kind, out var query))
            return false;
        using var command = Command(query, ("$kind", kind.Value()), ("$key", key), ("$status", Status.Applied.Value()));
        return command.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Rating keys the reconciler marked played in Plex (R1), or may have: applied, pending and failed rows. A failed
    /// scrobble counts too, because Plex may have applied it before the request timed out.
    /// </summary>
    public IReadOnlySet<string> R1MarkedKeys()
    {
        using var command = Command(
            "SELECT DISTINCT rating_key FROM actions WHERE kind = $kind AND status IN ($applied, $pending, $failed)"
            + " AND rating_key IS NOT NULL",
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

    /// <summary>Applied file watches, in write order (the snapshot may not show them yet).</summary>
    public IReadOnlyList<PendingWatch> AppliedSets()
    {
        using var command = Command(
            "SELECT file_id, fid, eids, when_ts FROM actions WHERE kind = $kind AND status = $status"
            + " AND file_id IS NOT NULL AND when_ts IS NOT NULL ORDER BY id",
            ("$kind", ActionKind.SetFileWatched.Value()),
            ("$status", Status.Applied.Value()));
        using var reader = command.ExecuteReader();
        var watches = new List<PendingWatch>();
        while (reader.Read())
        {
            var eids = reader.IsDBNull(2) ? "" : reader.GetString(2);
            watches.Add(new PendingWatch(
                reader.GetInt32(0),
                reader.IsDBNull(1) ? null : reader.GetInt32(1),
                eids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray(),
                IsoTime.Parse(reader.GetString(3))));
        }
        return watches;
    }

    /// <summary>Store a pending R1 row before its scrobble is sent and return its id for <see cref="Finish"/>.</summary>
    public long Start(string runId, ReconcileAction action)
    {
        if (action.Kind != ActionKind.MarkPlexPlayed)
            throw new ArgumentException("only R1 writes get a pending ledger row", nameof(action));
        return Insert(runId, action, Status.Pending, "", null, null);
    }

    /// <summary>Turn a pending row into the write's final state (applied or failed).</summary>
    public void Finish(
        long rowId,
        Status status,
        string detail = "",
        IReadOnlyDictionary<string, object?>? before = null,
        IReadOnlyDictionary<string, object?>? after = null)
    {
        RequireFinal(status);
        Execute(
            "UPDATE actions SET status = $status, detail = $detail, before = $before, after = $after"
            + " WHERE id = $id AND status = $pending",
            ("$status", status.Value()),
            ("$detail", detail),
            ("$before", JsonOrNull(before)),
            ("$after", JsonOrNull(after)),
            ("$id", rowId),
            ("$pending", Status.Pending.Value()));
    }

    /// <summary>Store one applied or failed write; before/after (JSON) are the audited state around it.</summary>
    public void Record(
        string runId,
        ReconcileAction action,
        Status status,
        string detail = "",
        IReadOnlyDictionary<string, object?>? before = null,
        IReadOnlyDictionary<string, object?>? after = null)
    {
        RequireFinal(status);
        Insert(runId, action, status, detail, before, after);
    }

    private static void RequireFinal(Status status)
    {
        if (!FinalStatuses.Contains(status))
            throw new ArgumentException($"unknown ledger status: {status}", nameof(status));
    }

    private static string? JsonOrNull(IReadOnlyDictionary<string, object?>? value) =>
        value is null ? null : PythonJson.Dumps(value.ToDictionary(kv => kv.Key, kv => kv.Value));

    private long Insert(
        string runId,
        ReconcileAction action,
        Status status,
        string detail,
        IReadOnlyDictionary<string, object?>? before,
        IReadOnlyDictionary<string, object?>? after)
    {
        var when = IsoTime.Utc(action.When);
        using var command = Command(
            "INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail,"
            + " created_at, before, after) VALUES ($run_id, $rule, $kind, $rating_key, $file_id, $fid, $eids, $when_ts,"
            + " $status, $detail, $created_at, $before, $after) RETURNING id",
            ("$run_id", runId),
            ("$rule", action.Rule.Value()),
            ("$kind", action.Kind.Value()),
            ("$rating_key", action.RatingKey),
            ("$file_id", action.FileId),
            ("$fid", action.Fid),
            ("$eids", string.Join(',', action.Eids)),
            ("$when_ts", when == "" ? null : when),
            ("$status", status.Value()),
            ("$detail", detail),
            ("$created_at", IsoTime.Utc(DateTimeOffset.UtcNow)),
            ("$before", JsonOrNull(before)),
            ("$after", JsonOrNull(after)));
        var id = ExecuteInsert(command);
        return id is null or DBNull
            ? throw new InvalidOperationException("ledger insert returned no row id")
            : Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Runs an INSERT ... RETURNING id and returns the new row id (a seam for tests).</summary>
    protected internal virtual object? ExecuteInsert(SqliteCommand command) => command.ExecuteScalar();
}
