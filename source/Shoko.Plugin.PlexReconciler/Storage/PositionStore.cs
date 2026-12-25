using System.Globalization;
using Microsoft.Data.Sqlite;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// One row of the <c>positions</c> table: the resume position last seen on each side of a Plex item, and the last
/// copy or conflict.
/// </summary>
/// <param name="Result"><see cref="Applied"/>, <see cref="Failed"/> or <see cref="Conflict"/>; null when there is none.</param>
/// <param name="Direction"><see cref="ToShoko"/> or <see cref="ToPlex"/>; null for a conflict.</param>
/// <param name="FromMs">The position that was replaced; null for a conflict.</param>
/// <param name="ToMs">The position that was copied; null for a conflict.</param>
public sealed record PositionRow(
    string RatingKey,
    int FileId,
    long PlexMs,
    long ShokoMs,
    string? Result,
    string? Direction,
    long? FromMs,
    long? ToMs,
    DateTimeOffset? ResultAt)
{
    public const string Applied = "applied";
    public const string Failed = "failed";
    public const string Conflict = "position_conflict";
    public const string ToShoko = "to_shoko";
    public const string ToPlex = "to_plex";

    /// <summary>What is stored for this item and <paramref name="fileId"/>: null when the row is for another file (W-4).</summary>
    public StoredPosition? StoredFor(int fileId) =>
        fileId == FileId ? new StoredPosition(PlexMs, ShokoMs, Result == Conflict) : null;
}

/// <summary>
/// The <c>positions</c> table in the ledger's file (<c>specs/resume-position.md</c>, W-3 to W-5 and U-3): one row per
/// Plex item, apart from the list of writes, which would grow with every pause.
/// <para>
/// A row belongs to one Plex server and one Shoko file. Every write is one statement, and nothing of a row of another
/// server or file survives it. Every method throws <see cref="LedgerUnavailableException"/> when the ledger does.
/// </para>
/// </summary>
public sealed class PositionStore(LedgerStore ledger, TimeProvider? time = null)
{
    private const string Columns = "rating_key, file_id, plex_ms, shoko_ms, result, direction, from_ms, to_ms, result_at";

    private const string AllQuery = "SELECT " + Columns + " FROM positions WHERE server = $server";

    private const string GetQuery = AllQuery + " AND rating_key = $key";

    // The rating key settles the order of results of the same moment.
    private const string LatestQuery =
        AllQuery + " AND result IS NOT NULL ORDER BY result_at DESC, rating_key LIMIT $count";

    private const string ConflictsQuery = "SELECT COUNT(*) FROM positions WHERE server = $server AND result = $conflict";

    // In the two upserts, a column named without "excluded." holds what the row held before the statement.
    // The last copy stays; a conflict, and anything of another server or file, goes.
    private const string SeenStatement = """
        INSERT INTO positions (rating_key, file_id, server, plex_ms, shoko_ms, seen_at)
        VALUES ($key, $file, $server, $plex, $shoko, $now)
        ON CONFLICT (rating_key) DO UPDATE SET
            file_id = excluded.file_id, server = excluded.server, plex_ms = excluded.plex_ms,
            shoko_ms = excluded.shoko_ms, seen_at = excluded.seen_at,
            result = CASE WHEN file_id = excluded.file_id AND server = excluded.server AND result <> $conflict THEN result END,
            direction = CASE WHEN file_id = excluded.file_id AND server = excluded.server AND result <> $conflict THEN direction END,
            from_ms = CASE WHEN file_id = excluded.file_id AND server = excluded.server AND result <> $conflict THEN from_ms END,
            to_ms = CASE WHEN file_id = excluded.file_id AND server = excluded.server AND result <> $conflict THEN to_ms END,
            result_at = CASE WHEN file_id = excluded.file_id AND server = excluded.server AND result <> $conflict THEN result_at END
        """;

    // The same conflict found again keeps the time it was first found.
    private const string ConflictStatement = """
        INSERT INTO positions (rating_key, file_id, server, plex_ms, shoko_ms, seen_at, result, result_at)
        VALUES ($key, $file, $server, $plex, $shoko, $now, $conflict, $now)
        ON CONFLICT (rating_key) DO UPDATE SET
            file_id = excluded.file_id, server = excluded.server, plex_ms = excluded.plex_ms,
            shoko_ms = excluded.shoko_ms, seen_at = excluded.seen_at, result = excluded.result,
            direction = NULL, from_ms = NULL, to_ms = NULL,
            result_at = CASE WHEN file_id = excluded.file_id AND server = excluded.server AND result = excluded.result
                AND plex_ms = excluded.plex_ms AND shoko_ms = excluded.shoko_ms THEN result_at ELSE excluded.result_at END
        """;

    private const string CopiedStatement = """
        INSERT OR REPLACE INTO positions
            (rating_key, file_id, server, plex_ms, shoko_ms, seen_at, result, direction, from_ms, to_ms, result_at)
        VALUES ($key, $file, $server, $plex, $shoko, $now, $result, $direction, $from, $to, $now)
        """;

    private const string CloseStatement =
        "UPDATE positions SET result = NULL, result_at = NULL WHERE server = $server AND rating_key = $key AND result = $conflict";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Every row of one Plex server, by rating key.</summary>
    public IReadOnlyDictionary<string, PositionRow> All(string server) =>
        Rows(AllQuery, ("$server", server)).ToDictionary(row => row.RatingKey, StringComparer.Ordinal);

    public PositionRow? Get(string ratingKey, string server) =>
        Rows(GetQuery, ("$server", server), ("$key", ratingKey)).SingleOrDefault();

    /// <summary>The newest copies and conflicts of one server, at most <paramref name="count"/>.</summary>
    public IReadOnlyList<PositionRow> Latest(string server, int count) =>
        Rows(LatestQuery, ("$server", server), ("$count", Math.Max(count, 0)));

    /// <summary>The number of open conflicts of one server.</summary>
    public int Conflicts(string server) =>
        ledger.Use(db =>
        {
            using var command = LedgerStore.Command(db, ConflictsQuery, ("$server", server), ("$conflict", PositionRow.Conflict));
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        });

    /// <summary>Stores what both sides hold. An open conflict ends; the result of the last copy stays.</summary>
    public void Seen(string ratingKey, int fileId, string server, long plexMs, long shokoMs) =>
        Write(SeenStatement, ratingKey, fileId, server, plexMs, shokoMs, ("$conflict", PositionRow.Conflict));

    /// <summary>Stores both positions with the mark of a conflict.</summary>
    public void Conflict(string ratingKey, int fileId, string server, long plexMs, long shokoMs) =>
        Write(ConflictStatement, ratingKey, fileId, server, plexMs, shokoMs, ("$conflict", PositionRow.Conflict));

    /// <summary>Ends an open conflict and leaves both positions as they are stored.</summary>
    public void CloseConflict(string ratingKey, string server) =>
        ledger.Use(db =>
        {
            LedgerStore.Execute(db, CloseStatement, [("$server", server), ("$key", ratingKey), ("$conflict", PositionRow.Conflict)]);
            return true;
        });

    /// <summary>Stores what both sides hold and the copy that was made or failed.</summary>
    public void Copied(
        string ratingKey,
        int fileId,
        string server,
        long plexMs,
        long shokoMs,
        string direction,
        long fromMs,
        long toMs,
        bool applied) =>
        Write(
            CopiedStatement,
            ratingKey,
            fileId,
            server,
            plexMs,
            shokoMs,
            ("$result", applied ? PositionRow.Applied : PositionRow.Failed),
            ("$direction", direction),
            ("$from", fromMs),
            ("$to", toMs));

    private void Write(
        string statement,
        string ratingKey,
        int fileId,
        string server,
        long plexMs,
        long shokoMs,
        params (string Name, object? Value)[] result) =>
        ledger.Use(db =>
        {
            LedgerStore.Execute(
                db,
                statement,
                [
                    ("$key", ratingKey),
                    ("$file", fileId),
                    ("$server", server),
                    ("$plex", plexMs),
                    ("$shoko", shokoMs),
                    ("$now", IsoTime.Utc(_time.GetUtcNow())),
                    .. result,
                ]);
            return true;
        });

    private List<PositionRow> Rows(string query, params (string Name, object? Value)[] parameters) =>
        ledger.Use(db =>
        {
            using var command = LedgerStore.Command(db, query, parameters);
            using var reader = command.ExecuteReader();
            var rows = new List<PositionRow>();
            while (reader.Read())
                rows.Add(new PositionRow(
                    reader.GetString(0),
                    reader.GetInt32(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetInt64(6),
                    reader.IsDBNull(7) ? null : reader.GetInt64(7),
                    reader.IsDBNull(8) ? null : IsoTime.Parse(reader.GetString(8))));
            return rows;
        });
}
