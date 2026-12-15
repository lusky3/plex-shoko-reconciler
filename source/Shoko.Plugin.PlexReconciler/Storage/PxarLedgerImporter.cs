using System.Globalization;
using Microsoft.Data.Sqlite;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// Reads an applied watch from its raw column values, or gives null when one is missing or malformed. The store's
/// own reader of applied watches is passed in, so a row is importable only when the planner can read it.
/// </summary>
internal delegate PendingWatch? WatchParser(object? fileIdValue, object? fidValue, string eidsText, string? whenText);

/// <summary>
/// Runs a statement group on the ledger's open connection and maps its SQLite errors to
/// <see cref="LedgerUnavailableException"/>, as every other operation of the store does.
/// </summary>
internal delegate PxarImportResult LedgerOperation(Func<SqliteConnection, PxarImportResult> operation);

/// <summary>
/// Carries over the PXAR container's ledger: reads the source file read-only, picks the rows the import takes and
/// adds the ones not imported before to the plugin's ledger, in one transaction. The ledger's connection and the
/// watch reader belong to <see cref="LedgerStore"/>, which hands them in; see <see cref="LedgerStore.ImportPxar"/>.
/// </summary>
internal sealed class PxarLedgerImporter
{
    private static readonly string[] PxarRequiredColumns =
        ["run_id", "rule", "kind", "rating_key", "file_id", "fid", "eids", "when_ts", "status", "detail", "created_at"];

    private const string AlreadyImportedQuery =
        "SELECT 1 FROM actions WHERE run_id = $run_id AND kind = $kind AND status = $status"
        + " AND rating_key IS $rating_key AND file_id IS $file_id AND created_at IS $created_at LIMIT 1";

    private readonly LedgerOperation _useLedger;
    private readonly WatchParser _parseWatch;

    /// <param name="useLedger">Runs the import's statements on the store's connection.</param>
    /// <param name="parseWatch">The reader the runner uses for applied watches.</param>
    public PxarLedgerImporter(LedgerOperation useLedger, WatchParser parseWatch)
    {
        _useLedger = useLedger;
        _parseWatch = parseWatch;
    }

    /// <summary>Copies the importable rows of the PXAR ledger at <paramref name="sourcePath"/> into the ledger.</summary>
    /// <exception cref="InvalidDataException">The file has no PXAR <c>actions</c> table.</exception>
    public PxarImportResult Import(string sourcePath)
    {
        // Read the source first and on a connection of its own: its errors are about that file, not this ledger.
        var source = ReadPxarRows(sourcePath);
        return _useLedger(db =>
        {
            int marks = 0, watches = 0, skipped = source.Others, already = 0;
            using var transaction = db.BeginTransaction();
            foreach (var row in source.Rows)
            {
                if (!Importable(row))
                    skipped++;
                else if (WasImported(db, row))
                    already++;
                else
                {
                    InsertImported(db, row);
                    if (row.Kind == ActionKind.MarkPlexPlayed.Value())
                        marks++;
                    else
                        watches++;
                }
            }
            transaction.Commit();
            return new PxarImportResult(marks, watches, skipped, already);
        });
    }

    private sealed record PxarRow(
        string? RunId,
        string? Rule,
        string? Kind,
        string? RatingKey,
        object? FileId,
        object? Fid,
        string Eids,
        string? When,
        string? Status,
        string Detail,
        string? CreatedAt,
        string? Before,
        string? After);

    /// <summary>
    /// What was read from a PXAR ledger: the rows of a kind and status the import takes, in id order, and the number
    /// of all other rows, which are skipped without being read.
    /// </summary>
    private sealed record PxarSource(List<PxarRow> Rows, int Others);

    // Marks that were applied, are pending or failed, and watches that were applied. Importable() checks the rest.
    private const string PxarImportableKindAndStatus =
        "((kind = $mark AND status IN ($applied, $pending, $failed)) OR (kind = $watch AND status = $applied))";

    private static SqliteCommand PxarCommand(SqliteConnection db, string sql) =>
        LedgerStore.Command(
            db,
            sql,
            ("$mark", ActionKind.MarkPlexPlayed.Value()),
            ("$watch", ActionKind.SetFileWatched.Value()),
            ("$applied", Status.Applied.Value()),
            ("$pending", Status.Pending.Value()),
            ("$failed", Status.Failed.Value()));

    private static PxarSource ReadPxarRows(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("the PXAR ledger file does not exist", sourcePath);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();
        using var db = new SqliteConnection(connectionString);
        db.Open();
        var present = new HashSet<string>(StringComparer.Ordinal);
        using (var command = LedgerStore.Command(db, "PRAGMA table_info(actions)"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                present.Add(reader.GetString(1));
        }
        if (PxarRequiredColumns.FirstOrDefault(column => !present.Contains(column)) is { } missing)
        {
            throw new InvalidDataException(present.Count == 0
                ? "the file has no PXAR actions table"
                : $"the PXAR actions table has no {missing} column");
        }
        // Column names come from the fixed list above, never from the file.
        var sql = "SELECT run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail, created_at, "
            + (present.Contains("before") ? "before" : "NULL") + ", "
            + (present.Contains("after") ? "after" : "NULL")
            + " FROM actions WHERE " + PxarImportableKindAndStatus + " ORDER BY id";
        // One transaction, so the rows and the count are of the same state of the file.
        using var transaction = db.BeginTransaction();
        int others;
        // IS NOT TRUE and not NOT: a row without a kind or a status compares as unknown and must be counted too.
        using (var count = PxarCommand(db, "SELECT COUNT(*) FROM actions WHERE " + PxarImportableKindAndStatus + " IS NOT TRUE"))
        {
            count.Transaction = transaction;
            others = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        using var select = PxarCommand(db, sql);
        select.Transaction = transaction;
        using var rows = select.ExecuteReader();
        var result = new List<PxarRow>();
        while (rows.Read())
        {
            result.Add(new PxarRow(
                Nullable(rows, 0),
                Nullable(rows, 1),
                Nullable(rows, 2),
                Nullable(rows, 3),
                LedgerStore.Value(rows, 4),
                LedgerStore.Value(rows, 5),
                LedgerStore.Text(rows, 6),
                Nullable(rows, 7),
                Nullable(rows, 8),
                LedgerStore.Text(rows, 9),
                Nullable(rows, 10),
                Nullable(rows, 11),
                Nullable(rows, 12)));
        }
        return new PxarSource(result, others);
    }

    private static string? Nullable(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : LedgerStore.Text(reader, i);

    private bool Importable(PxarRow row)
    {
        if (row.Kind == ActionKind.MarkPlexPlayed.Value())
        {
            return row.Rule == Rule.R1.Value()
                && (row.Status == Status.Applied.Value() || row.Status == Status.Pending.Value() || row.Status == Status.Failed.Value())
                && !string.IsNullOrEmpty(row.RatingKey);
        }
        if (row.Kind == ActionKind.SetFileWatched.Value())
        {
            return (row.Rule == Rule.R2.Value() || Wire.CurrentRuleName(row.Rule ?? "") == Rule.R3.Value())
                && row.Status == Status.Applied.Value()
                && _parseWatch(row.FileId, row.Fid, row.Eids, row.When) is not null;
        }
        return false;
    }

    private static bool WasImported(SqliteConnection db, PxarRow row)
    {
        using var command = LedgerStore.Command(
            db,
            AlreadyImportedQuery,
            ("$run_id", LedgerStore.PxarRunIdPrefix + (row.RunId ?? "")),
            ("$kind", row.Kind),
            ("$status", row.Status),
            ("$rating_key", row.RatingKey),
            ("$file_id", row.FileId),
            ("$created_at", row.CreatedAt));
        return command.ExecuteScalar() is not null;
    }

    private static void InsertImported(SqliteConnection db, PxarRow row) =>
        LedgerStore.Execute(
            db,
            "INSERT INTO actions (run_id, rule, kind, rating_key, file_id, fid, eids, when_ts, status, detail,"
            + " created_at, before, after, attempts) VALUES ($run_id, $rule, $kind, $rating_key, $file_id, $fid,"
            + " $eids, $when_ts, $status, $detail, $created_at, $before, $after, 1)",
            ("$run_id", LedgerStore.PxarRunIdPrefix + (row.RunId ?? "")),
            ("$rule", row.Rule),
            ("$kind", row.Kind),
            ("$rating_key", row.RatingKey),
            ("$file_id", row.FileId),
            ("$fid", row.Fid),
            ("$eids", row.Eids),
            ("$when_ts", row.When),
            ("$status", row.Status),
            ("$detail", row.Detail),
            ("$created_at", row.CreatedAt),
            ("$before", row.Before),
            ("$after", row.After));
}

/// <summary>What <see cref="LedgerStore.ImportPxar"/> did with the rows of a PXAR ledger.</summary>
/// <param name="Marks">Plex items PXAR marked played (R1) that were added.</param>
/// <param name="Watches">File watches PXAR applied (R2, R3) that were added.</param>
/// <param name="Skipped">Rows left out: failed or unfinished writes, unknown kinds and rows that cannot be read.</param>
/// <param name="AlreadyImported">Rows an earlier import already added.</param>
public sealed record PxarImportResult(int Marks, int Watches, int Skipped, int AlreadyImported);
