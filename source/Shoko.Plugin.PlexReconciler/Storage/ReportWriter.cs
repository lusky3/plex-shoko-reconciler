using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>What the MyList snapshot says about an AniDB file id, for the report columns (null: nothing).</summary>
public delegate MyListFileState? FileStateLookup(int? fid);

/// <summary>
/// Per-run reports in one directory: <c>&lt;run_id&gt;.csv</c>, its <c>.json</c> run meta and its <c>.html</c> twin,
/// published atomically and pruned to the newest runs.
/// </summary>
public class ReportWriter
{
    /// <summary>Report columns. New columns are appended so existing CSV consumers keep working.</summary>
    public static readonly IReadOnlyList<string> Columns =
    [
        "rule",
        "kind",
        "status",
        "rating_key",
        "file_id",
        "fid",
        "eids",
        "when",
        "reason",
        "detail",
        "aid",
        "release_group",
        "anidb_state",
        "anidb_viewdate",
        "title",
        "path",
        "user",
    ];

    /// <summary>A CSV being written; renamed to <c>&lt;run_id&gt;.csv</c> once the run's other files exist.</summary>
    public const string PartialSuffix = ".partial";

    public const int DefaultKeep = 200;

    private const string FormulaPrefixes = "=+-@\t\r";

    /// <summary>Columns that hold integers: numbers, never formulas, so the formula guard skips them.</summary>
    private static readonly string[] IntegerColumns = ["file_id", "fid", "aid"];

    private static readonly HashSet<int> IntegerColumnIndexes =
        Columns.Index().Where(c => IntegerColumns.Contains(c.Item)).Select(c => c.Index).ToHashSet();

    private const string HtmlStyle =
        "body{font-family:system-ui,sans-serif;margin:1rem;color:#1a1a1a;background:#fff}"
        + "table{border-collapse:collapse;font-size:.85rem}"
        + "th,td{border:1px solid #ccc;padding:.2rem .4rem;text-align:left;white-space:nowrap}"
        + "th{background:#f0f0f0;position:sticky;top:0}"
        + "@media (prefers-color-scheme:dark){body{color:#e6e6e6;background:#161616}"
        + "th{background:#2a2a2a}th,td{border-color:#444}}";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ILogger _logger;

    public ReportWriter(string directory, int keep = DefaultKeep, ILogger<ReportWriter>? logger = null)
    {
        ReportsDirectory = directory;
        Keep = keep;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <summary>The directory that holds every run's CSV, meta and HTML file.</summary>
    public string ReportsDirectory { get; }

    /// <summary>How many runs <see cref="Prune()"/> keeps.</summary>
    public int Keep { get; }

    /// <summary>FileStateLookup for when there is no snapshot: every snapshot column stays empty.</summary>
    public static MyListFileState? NoFileState(int? fid) => null;

    /// <summary>
    /// Write the CSV, the run meta and the HTML twin of a run, then keep only the newest <see cref="Keep"/> runs.
    /// The CSV goes to a temporary name and is renamed into place after the meta file exists, so a reader that lists
    /// <c>*.csv</c> (the web UI) never sees a half-written report or one without its meta. The HTML comes last and
    /// is optional: by then the run's writes are ledgered and its CSV is published, so a failure to write it is
    /// logged and the publish still succeeds.
    /// </summary>
    /// <returns>The path of the published CSV.</returns>
    public string Publish(RunMeta meta, IReadOnlyList<Outcome> outcomes, FileStateLookup? fileState = null)
    {
        fileState ??= NoFileState;
        var reportPath = Path.Combine(ReportsDirectory, meta.RunId + ".csv");
        var partial = reportPath + PartialSuffix;
        try
        {
            WriteCsv(outcomes, partial, fileState);
            WriteMeta(meta, Path.ChangeExtension(reportPath, ".json"));
            File.Move(partial, reportPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(partial))
                RemoveFile(partial);
        }
        try
        {
            WriteHtml(outcomes, Path.ChangeExtension(reportPath, ".html"), fileState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("HTML report of run {RunId} not written ({Error})", meta.RunId, ex.GetType().Name);
        }
        finally
        {
            Prune(meta.RunId);
        }
        return reportPath;
    }

    /// <summary>Writes the run meta file (overridable so tests can observe the publish order).</summary>
    protected virtual void WriteMeta(RunMeta meta, string path) => WriteRunMeta(meta, path);

    /// <summary>Writes the HTML twin of the CSV (overridable so tests can make it fail).</summary>
    protected virtual void WriteHtml(IReadOnlyList<Outcome> outcomes, string path, FileStateLookup fileState) =>
        WriteHtmlReport(outcomes, path, fileState);

    /// <summary>Removes one file (overridable so tests can make it fail).</summary>
    protected virtual void RemoveFile(string path) => File.Delete(path);

    // ---- rows ------------------------------------------------------------------------------------------------

    private static string Blank(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    /// <summary>
    /// One report row in <see cref="Columns"/> order. State and view date come from the MyList snapshot for the
    /// action's fid and are empty on a mapped user's row, as the MyList is the owner's; aid comes from Shoko, else from
    /// the snapshot. Title and path say which episode and file the row is about, and user whose it is (empty for the
    /// owner); a report written before these existed has shorter rows.
    /// </summary>
    public static IReadOnlyList<string> ReportRow(Outcome outcome, FileStateLookup fileState)
    {
        var action = outcome.Action;
        var anidb = fileState(action.Fid);
        var aid = action.AnimeId ?? anidb?.AnimeId;
        var owners = action.User is null ? anidb : null;
        return
        [
            action.Rule.Value(),
            action.Kind.Value(),
            outcome.Status.Value(),
            action.RatingKey ?? "",
            Blank(action.FileId),
            Blank(action.Fid),
            string.Join(';', action.Eids),
            IsoTime.Utc(action.When),
            action.Reason,
            outcome.Detail,
            Blank(aid),
            action.ReleaseGroup ?? "",
            owners?.State ?? "",
            IsoTime.Utc(owners?.ViewedAt),
            action.Title ?? "",
            action.Path ?? "",
            action.User is { } user ? SyncUser.Label(user.PlexAccountId, user.Name) : "",
        ];
    }

    /// <summary>
    /// Spreadsheet apps run cells starting with = + - @ (or tab/CR) as formulas: prefix them with '. A value that
    /// already starts with ' before such a character gets one more, so <see cref="CsvCellValue"/> can tell a guard
    /// from an apostrophe that belongs to the value.
    /// </summary>
    public static string CsvSafe(string value) => NeedsFormulaGuard(value) ? "'" + value : value;

    /// <summary>The original value of a report cell: undoes the ' that <see cref="CsvSafe"/> put in front of formula-like text.</summary>
    public static string CsvCellValue(string cell) =>
        cell.StartsWith('\'') && NeedsFormulaGuard(cell.AsSpan(1)) ? cell[1..] : cell;

    /// <summary>Whether the text, after any leading apostrophes, starts with a formula character.</summary>
    private static bool NeedsFormulaGuard(ReadOnlySpan<char> value)
    {
        var rest = value.TrimStart('\'');
        return rest.Length > 0 && FormulaPrefixes.Contains(rest[0]);
    }

    // ---- CSV -------------------------------------------------------------------------------------------------

    /// <summary>A field as Python's <c>csv.writer</c> writes it (QUOTE_MINIMAL).</summary>
    internal static string CsvField(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    internal static void AppendCsvRow(StringBuilder sb, IEnumerable<string> cells)
    {
        sb.AppendJoin(',', cells.Select(CsvField));
        sb.Append("\r\n");
    }

    /// <summary>
    /// Appends one data row: <paramref name="values"/> are the original values in <see cref="Columns"/> order, and
    /// every column but the integer ones gets the formula guard.
    /// </summary>
    internal static void AppendGuardedCsvRow(StringBuilder sb, IEnumerable<string> values) =>
        AppendCsvRow(sb, values.Select((value, column) => IntegerColumnIndexes.Contains(column) ? value : CsvSafe(value)));

    public static void WriteCsv(IReadOnlyList<Outcome> outcomes, string path, FileStateLookup? fileState = null)
    {
        fileState ??= NoFileState;
        var sb = new StringBuilder();
        AppendCsvRow(sb, Columns);
        foreach (var outcome in outcomes)
            AppendGuardedCsvRow(sb, ReportRow(outcome, fileState));
        CreateParent(path);
        File.WriteAllText(path, sb.ToString(), Utf8);
    }

    // ---- HTML ------------------------------------------------------------------------------------------------

    /// <summary>HTML escaping like Python's <c>html.escape(value, quote=True)</c>.</summary>
    private static string Escape(string value) =>
        value.Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&#x27;");

    private static string Cell(string value, string tag = "td") => $"<{tag}>{Escape(value)}</{tag}>";

    /// <summary>
    /// Self-contained HTML version of the CSV (no scripts, no external resources): summary counts, then one table
    /// row per action. Every cell, including the summary, is HTML-escaped.
    /// </summary>
    public static void WriteHtmlReport(IReadOnlyList<Outcome> outcomes, string path, FileStateLookup? fileState = null)
    {
        fileState ??= NoFileState;
        var title = Escape(Path.GetFileNameWithoutExtension(path));
        var summary = string.Concat(Summarize(outcomes).Split('\n').Select(line => $"<li>{Escape(line)}</li>"));
        var header = string.Concat(Columns.Select(column => Cell(column, "th")));
        var rows = string.Concat(
            outcomes.Select(o => "<tr>" + string.Concat(ReportRow(o, fileState).Select(v => Cell(v))) + "</tr>"));
        var page =
            "<!doctype html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + $"<title>pxar run {title}</title><style>{HtmlStyle}</style></head><body>"
            + $"<h1>pxar run {title}</h1><ul>{summary}</ul>"
            + $"<table><thead><tr>{header}</tr></thead><tbody>{rows}</tbody></table></body></html>\n";
        CreateParent(path);
        File.WriteAllText(path, page, Utf8);
    }

    // ---- summary ---------------------------------------------------------------------------------------------

    /// <summary>Writes group by rule + status; reports also by reason (e.g. <c>R4 reported no_shoko_match</c>).</summary>
    private static string SummaryKey(Outcome outcome)
    {
        var action = outcome.Action;
        var key = $"{action.Rule.Value()} {outcome.Status.Value()}";
        return action.Kind == ActionKind.Report ? $"{key} {action.Reason}" : key;
    }

    public static string Summarize(IReadOnlyList<Outcome> outcomes)
    {
        if (outcomes.Count == 0)
            return "no actions";
        return string.Join(
            '\n',
            outcomes
                .GroupBy(SummaryKey)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Key}: {g.Count()}"));
    }

    // ---- run meta --------------------------------------------------------------------------------------------

    public static void WriteRunMeta(RunMeta meta, string path)
    {
        var data = new Dictionary<string, object?>
        {
            ["run_id"] = meta.RunId,
            ["mode"] = meta.Mode,
            ["full"] = meta.Full,
            ["snapshot"] = meta.Snapshot,
            ["rules"] = meta.Rules is { } rules ? rules.ToList() : null,
            ["file_id"] = meta.FileId,
        };
        if (meta.Source is not null)
            data["source"] = meta.Source;
        if (meta.MylistRows is { } rows)
            data["mylist_rows"] = rows;
        if (meta.MylistIds is { } ids)
            data["mylist_ids"] = ids;
        if (meta.NoLibraryRead)
            data["no_library_read"] = true;
        CreateParent(path);
        File.WriteAllText(path, PythonJson.Dumps(data) + "\n", Utf8);
    }

    /// <summary>The meta file at <paramref name="path"/>, or null if it is missing, unreadable or not a meta file.</summary>
    public static RunMeta? LoadRunMeta(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Utf8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var runId = root.TryGetProperty("run_id", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var mode = root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            bool? full = root.TryGetProperty("full", out var f) && f.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? f.GetBoolean()
                : null;
            if (runId is null || mode is not ("apply" or "plan") || full is null)
                return null;
            if (!root.TryGetProperty("snapshot", out var s) || s.ValueKind != JsonValueKind.String)
                return null;
            EquatableArray<string>? rules = null;
            if (root.TryGetProperty("rules", out var rs) && rs.ValueKind != JsonValueKind.Null)
            {
                if (rs.ValueKind != JsonValueKind.Array || rs.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                    return null;
                rules = rs.EnumerateArray().Select(e => e.GetString()!).ToArray();
            }
            int? fileId = null;
            if (root.TryGetProperty("file_id", out var fi) && fi.ValueKind != JsonValueKind.Null)
            {
                if (fi.ValueKind != JsonValueKind.Number || !fi.TryGetInt32(out var id))
                    return null;
                fileId = id;
            }
            // Added later and informational: a file without a usable source is still a meta file.
            var source = root.TryGetProperty("source", out var so) && so.ValueKind == JsonValueKind.String ? so.GetString() : null;
            var noLibraryRead = root.TryGetProperty("no_library_read", out var nl) && nl.ValueKind == JsonValueKind.True;
            return new RunMeta(
                runId, mode, full.Value, s.GetString()!, rules, fileId, source,
                OptionalCount(root, "mylist_rows"), OptionalCount(root, "mylist_ids"), noLibraryRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A non-negative whole number property, or null when it is absent or not one (added later, informational).</summary>
    private static int? OptionalCount(JsonElement root, string name) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) && n >= 0 ? n : null;

    // ---- pruning ---------------------------------------------------------------------------------------------

    /// <summary>The extensions of the files a run publishes.</summary>
    private static readonly string[] ReportExtensions = [".csv", ".json", ".html"];

    /// <summary>
    /// Keep the files of the newest <see cref="Keep"/> runs and remove the files of older runs, a run at a time. Run
    /// ids start with a UTC timestamp, so they sort by age. Only a file named <c>&lt;run_id&gt;.csv</c>,
    /// <c>.json</c> or <c>.html</c> is a report: any other file in the folder is left alone and does not count. A
    /// CSV left half-written by a crash (<c>&lt;run_id&gt;.csv.partial</c>) is removed too, unless it is the newest
    /// one, which may still be in progress.
    /// </summary>
    public void Prune() => Prune(null);

    /// <summary>
    /// Prunes, but never removes the files of <paramref name="published"/>: when the host clock is behind the stored
    /// run ids, the run that was just published sorts as the oldest.
    /// </summary>
    private void Prune(string? published)
    {
        List<string> names;
        try
        {
            if (!Directory.Exists(ReportsDirectory))
                return;
            names = Directory.EnumerateFiles(ReportsDirectory).Select(p => Path.GetFileName(p)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("reports not pruned: cannot list them ({Error})", ex.GetType().Name);
            return;
        }

        var partials = names
            .Where(n => n.EndsWith(".csv" + PartialSuffix, StringComparison.Ordinal)
                && ReportReader.IsValidRunId(n[..^(".csv" + PartialSuffix).Length]))
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var partial in partials.SkipLast(1))
            Remove(partial);

        var runs = names
            .Where(n => ReportExtensions.Contains(Path.GetExtension(n), StringComparer.Ordinal))
            .GroupBy(n => Path.GetFileNameWithoutExtension(n), StringComparer.Ordinal)
            .Where(run => ReportReader.IsValidRunId(run.Key))
            .OrderBy(run => run.Key, StringComparer.Ordinal)
            .ToList();
        var excess = Math.Max(runs.Count - Keep, 0);
        foreach (var run in runs.Where(run => run.Key != published).Take(excess))
        {
            foreach (var name in run)
                Remove(name);
        }
    }

    private void Remove(string name)
    {
        try
        {
            RemoveFile(Path.Combine(ReportsDirectory, name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("old report not removed ({Error})", ex.GetType().Name);
        }
    }

    private static void CreateParent(string path)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
    }
}
