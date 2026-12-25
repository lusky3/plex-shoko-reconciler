using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>One run listed by the web UI: its meta file plus what its CSV rows add up to.</summary>
/// <param name="Counts">Rows per status wire value.</param>
/// <param name="Reasons">Reported R3, R4 and R5 rows per (rule, reason).</param>
/// <param name="ReasonUsers">Whose rows each of those counts holds, as <see cref="ReasonCount.Users"/> names them.</param>
public sealed record RunSummary(
    RunMeta Meta,
    int Rows,
    IReadOnlyDictionary<string, int> Counts,
    IReadOnlyDictionary<(string Rule, string Reason), int> Reasons,
    IReadOnlyDictionary<(string Rule, string Reason), IReadOnlyList<string>>? ReasonUsers = null)
{
    public string RunId => Meta.RunId;

    /// <summary>Whether the report lists every Plex item, so its reported rows compare with another run's.</summary>
    public bool ListsEverything => Meta.Full && Meta.Snapshot != SnapshotState.Unavailable.Value();
}

/// <summary>One report row: column name to the cell exactly as stored in the CSV (formula guard included).</summary>
public sealed class ReportRow(IReadOnlyList<string> cells)
{
    public IReadOnlyList<string> Cells { get; } = cells;

    public string this[string column]
    {
        get
        {
            var i = IndexOf(column);
            return i >= 0 && i < Cells.Count ? Cells[i] : "";
        }
    }

    /// <summary>The cell's original value, with the formula-guard apostrophe removed.</summary>
    public string Value(int index) => index < Cells.Count ? ReportWriter.CsvCellValue(Cells[index]) : "";

    public string Value(string column) => IndexOf(column) is var i and >= 0 ? Value(i) : "";

    public static int IndexOf(string column)
    {
        for (var i = 0; i < ReportWriter.Columns.Count; i++)
            if (ReportWriter.Columns[i] == column)
                return i;
        return -1;
    }
}

/// <summary>
/// Read side of the report directory for the web UI: run metas, run summaries and the rows of one run. Only run ids
/// of the exact <see cref="ReconcileRunner"/> format are ever turned into a path.
/// </summary>
public sealed partial class ReportReader(ReportWriter writer, ILogger<ReportReader>? logger = null)
{
    private readonly Dictionary<string, (long Length, DateTime Written, RunSummary Summary)> _cache = [];
    private readonly object _gate = new();
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <summary>Lists the meta files of a report directory (a seam so tests can make the listing fail).</summary>
    internal Func<string, IEnumerable<string>> ListMetaFiles { get; init; } =
        directory => Directory.EnumerateFiles(directory, "*.json");

    /// <summary>How many run summaries are cached.</summary>
    internal int CachedRuns
    {
        get
        {
            lock (_gate)
                return _cache.Count;
        }
    }

    [GeneratedRegex(@"\A[0-9]{8}T[0-9]{6}Z-[0-9a-f]{6}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RunIdPattern();

    public static bool IsValidRunId(string? runId) => runId is not null && RunIdPattern().IsMatch(runId);

    private string CsvPath(string runId) => Path.Combine(writer.ReportsDirectory, runId + ".csv");

    /// <summary>Runs that have a meta file and a published CSV, newest first.</summary>
    public IReadOnlyList<RunSummary> Runs()
    {
        if (!Directory.Exists(writer.ReportsDirectory))
            return [];
        string[] ids;
        try
        {
            ids = ListMetaFiles(writer.ReportsDirectory)
                .Select(p => Path.GetFileNameWithoutExtension(p))
                .Where(IsValidRunId)
                .OrderDescending(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without this the UI shows "No runs yet." for a directory it cannot read.
            _logger.LogWarning("run reports not listed: cannot read the report directory ({Error})", ex.GetType().Name);
            return [];
        }
        Forget(ids);
        return ids.Select(Summary).OfType<RunSummary>().ToList();
    }

    /// <summary>Drops the cached summaries of runs that are no longer listed (pruned or removed by hand).</summary>
    private void Forget(string[] listed)
    {
        var keep = listed.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var gone in _cache.Keys.Where(id => !keep.Contains(id)).ToList())
                _cache.Remove(gone);
        }
    }

    /// <summary>The summary of one run, or <c>null</c> for an invalid id or a run without a readable meta and CSV.</summary>
    public RunSummary? Summary(string runId)
    {
        if (!IsValidRunId(runId))
            return null;
        var csv = CsvPath(runId);
        var metaPath = Path.ChangeExtension(csv, ".json");
        FileInfo info;
        try
        {
            info = new FileInfo(csv);
            if (!info.Exists)
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        lock (_gate)
        {
            if (_cache.TryGetValue(runId, out var hit) && hit.Length == info.Length && hit.Written == info.LastWriteTimeUtc)
                return hit.Summary;
        }
        var summary = Build(runId, metaPath);
        // A failed read is not cached: the cache key is the CSV's size and write time, which a meta file that
        // becomes readable later (or a read error that passes) does not change.
        if (summary is null)
            return null;
        lock (_gate)
            _cache[runId] = (info.Length, info.LastWriteTimeUtc, summary);
        return summary;
    }

    private RunSummary? Build(string runId, string metaPath)
    {
        var meta = ReportWriter.LoadRunMeta(metaPath);
        var rows = Rows(runId);
        if (meta is null || meta.RunId != runId || rows is null)
            return null;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var reasons = new Dictionary<(string, string), int>();
        var users = new Dictionary<(string, string), SortedSet<string>>();
        foreach (var row in rows)
        {
            var status = row.Value("status");
            counts[status] = counts.GetValueOrDefault(status) + 1;
            var rule = Wire.CurrentRuleName(row.Value("rule"));
            if (status == Status.Reported.Value() && rule is "R3" or "R4" or "R5")
            {
                var key = (rule, row.Value("reason"));
                reasons[key] = reasons.GetValueOrDefault(key) + 1;
                if (!users.TryGetValue(key, out var names))
                    users[key] = names = new SortedSet<string>(StringComparer.Ordinal);
                names.Add(row.Value("user"));
            }
        }
        return new RunSummary(
            meta, rows.Count, counts, reasons, users.ToDictionary(u => u.Key, u => (IReadOnlyList<string>)[.. u.Value]));
    }

    /// <summary>The rows of a run's CSV, or <c>null</c> for an invalid id or a missing or unreadable file.</summary>
    public IReadOnlyList<ReportRow>? Rows(string runId)
    {
        if (!IsValidRunId(runId))
            return null;
        try
        {
            var text = File.ReadAllText(CsvPath(runId), Encoding.UTF8);
            return ParseCsv(text).Skip(1).Select(cells => new ReportRow(cells)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Minimal RFC 4180 reader for what <see cref="ReportWriter.WriteCsv"/> writes.</summary>
    internal static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var pending = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (c == '"')
                    quoted = false;
                else
                    cell.Append(c);
                continue;
            }
            switch (c)
            {
                case '"':
                    quoted = true;
                    pending = true;
                    break;
                case ',':
                    row.Add(cell.ToString());
                    cell.Clear();
                    pending = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    row.Add(cell.ToString());
                    cell.Clear();
                    rows.Add(row);
                    row = [];
                    pending = false;
                    break;
                default:
                    cell.Append(c);
                    pending = true;
                    break;
            }
        }
        if (pending || cell.Length > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>The CSV text for <paramref name="rows"/>: header plus the rows, guarded exactly as the stored report is.</summary>
    public static string ToCsv(IEnumerable<ReportRow> rows)
    {
        var sb = new StringBuilder();
        ReportWriter.AppendCsvRow(sb, ReportWriter.Columns);
        foreach (var row in rows)
            ReportWriter.AppendGuardedCsvRow(sb, ReportWriter.Columns.Select((_, column) => row.Value(column)));
        return sb.ToString();
    }

    /// <summary>
    /// Reported-item counts of the latest full run against the previous one (reasons that dropped to 0 stay), highest
    /// first. Films Shoko does not know come last whatever their count: a library that also holds other films can have
    /// hundreds, and they need no attention.
    /// </summary>
    public static IReadOnlyList<ReasonCount> ReasonChanges(RunSummary latest, RunSummary? previous)
    {
        var before = previous?.Reasons ?? new Dictionary<(string, string), int>();
        return latest.Reasons.Keys.Union(before.Keys)
            .Select(k => new ReasonCount(
                k.Rule,
                k.Reason,
                latest.Reasons.GetValueOrDefault(k),
                previous is null ? null : latest.Reasons.GetValueOrDefault(k) - before.GetValueOrDefault(k),
                latest.ReasonUsers?.GetValueOrDefault(k)))
            .OrderBy(r => r.Reason == Reasons.FilmNotInShoko)
            .ThenByDescending(r => r.Count)
            .ThenBy(r => r.Rule, StringComparer.Ordinal)
            .ThenBy(r => r.Reason, StringComparer.Ordinal)
            .ToList();
    }
}

/// <param name="Change">Against the previous full run; <c>null</c> without one.</param>
/// <param name="Users">
/// Whose rows <paramref name="Count"/> holds: distinct names in ordinal order, <c>""</c> for the owner. <c>null</c>
/// when the latest run has no such row.
/// </param>
public sealed record ReasonCount(string Rule, string Reason, int Count, int? Change, IReadOnlyList<string>? Users = null);
