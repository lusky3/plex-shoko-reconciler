using System.Globalization;
using System.Net;
using System.Text;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>What the Status page shows; plain data so the renderer does no I/O.</summary>
public sealed record StatusView(
    bool PlexLinked,
    string PlexUrl,
    IReadOnlyList<int> PlexSections,
    bool WebhookTokenSet,
    DateTimeOffset? SnapshotFetchedAt,
    bool? SnapshotFresh,
    string? SnapshotError,
    bool LoopRunning,
    DateTimeOffset? RunStartedAt,
    DateTimeOffset? NextPollAt,
    DateTimeOffset? LastRunAt,
    string? LastStatus,
    string? LastRunId,
    IReadOnlyDictionary<string, int>? LastRunCounts,
    int PollMinutes);

/// <summary>The query filters of a run detail page (empty string: not filtered).</summary>
public sealed record RunFilters(string Rule, string Status, string Reason, string Q)
{
    public bool Matches(ReportRow row) =>
        (Rule.Length == 0 || row.Value("rule") == Rule)
        && (Status.Length == 0 || row.Value("status") == Status)
        && (Reason.Length == 0 || row.Value("reason") == Reason)
        && (Q.Length == 0 || Enumerable.Range(0, ReportWriter.Columns.Count)
            .Any(i => row.Value(i).Contains(Q, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// Pure HTML for the <c>/pxar</c> pages: full documents, inline <c>&lt;style&gt;</c> only and no script (the CSP is
/// <c>default-src 'none'; style-src 'unsafe-inline'</c>). Every value that is not a literal here goes through
/// <see cref="E"/>; report cells are shown without the CSV formula guard, still escaped.
/// </summary>
public static class PxarHtmlRenderer
{
    private const string Style =
        "body{font-family:system-ui,sans-serif;margin:1rem;color:#1a1a1a;background:#fff}"
        + "nav a{margin-right:1rem}table{border-collapse:collapse;font-size:.85rem}"
        + "th,td{border:1px solid #ccc;padding:.2rem .4rem;text-align:left;vertical-align:top}"
        + "th{background:#f0f0f0}pre{margin:0;white-space:pre-wrap;max-width:28rem}"
        + "form{display:inline-block;margin:.25rem .5rem .25rem 0}label{margin-right:.5rem}"
        + ".note{color:#555}.bad{color:#b00020}.ok{color:#1b7a2b}"
        + "@media (prefers-color-scheme:dark){body{color:#e6e6e6;background:#161616}th{background:#2a2a2a}"
        + "th,td{border-color:#444}.note{color:#aaa}a{color:#8ab4ff}}";

    private static readonly (string Path, string Label)[] Nav =
        [("/pxar", "Status"), ("/pxar/runs", "Runs"), ("/pxar/reported", "Reported"), ("/pxar/ledger", "Ledger")];

    private static readonly string[] Rules = ["R1", "R2", "R2b", "R4"];

    private static readonly string[] Statuses =
    [
        Domain.Status.Applied.Value(),
        Domain.Status.Failed.Value(),
        Domain.Status.DryRun.Value(),
        Domain.Status.Reported.Value(),
        Domain.Status.Capped.Value(),
        Domain.Status.Skipped.Value(),
        Domain.Status.SkippedLedger.Value(),
    ];

    public static string E(object? value) =>
        WebUtility.HtmlEncode(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");

    private static string Url(string path, params (string Key, string Value)[] query)
    {
        var parts = query.Where(q => q.Value.Length > 0).Select(q => Uri.EscapeDataString(q.Key) + "=" + Uri.EscapeDataString(q.Value));
        var qs = string.Join('&', parts);
        return qs.Length == 0 ? path : path + "?" + qs;
    }

    public static string Time(DateTimeOffset? value) => value is { } v ? IsoTime.Utc(v) : "never";

    public static string Layout(string title, string body, string current = "")
    {
        var nav = string.Concat(Nav.Select(n =>
            $"<a href=\"{E(n.Path)}\"{(n.Path == current ? " aria-current=\"page\"" : "")}>{E(n.Label)}</a>"));
        return "<!doctype html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + $"<title>{E(title)} - Plex Reconciler</title><style>{Style}</style></head><body>"
            + $"<nav>{nav}</nav>{body}</body></html>\n";
    }

    private static string Table(IEnumerable<string> headers, IEnumerable<IEnumerable<string>> rows, string empty = "Nothing to show.")
    {
        var list = rows.ToList();
        if (list.Count == 0)
            return $"<p class=\"note\">{E(empty)}</p>";
        return "<table><thead><tr>" + string.Concat(headers.Select(h => $"<th>{E(h)}</th>")) + "</tr></thead><tbody>"
            + string.Concat(list.Select(r => "<tr>" + string.Concat(r.Select(c => $"<td>{c}</td>")) + "</tr>"))
            + "</tbody></table>";
    }

    private static string PostButton(string action, string label, string hidden = "") =>
        $"<form method=\"post\" action=\"{E(action)}\">{hidden}<button type=\"submit\">{E(label)}</button></form>";

    private static string Counts(IReadOnlyDictionary<string, int>? counts) =>
        counts is null || counts.Count == 0
            ? "no actions"
            : string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{E(c.Key)}: {E(c.Value)}"));

    // ---- status and the Plex link flow -------------------------------------------------------------------------

    public static string Status(StatusView v, string? notice = null)
    {
        var sb = new StringBuilder("<h1>Plex Reconciler</h1>");
        if (!string.IsNullOrEmpty(notice))
            sb.Append($"<p class=\"note\">{E(notice)}</p>");

        sb.Append("<h2>Plex</h2>");
        sb.Append(Table(["Setting", "Value"],
        [
            ["Link", v.PlexLinked ? "<span class=\"ok\">linked</span>" : "<span class=\"bad\">not linked</span>"],
            ["Plex token", v.PlexLinked ? "set" : "not set"],
            ["Server URL", v.PlexUrl.Length == 0 ? "not set" : E(v.PlexUrl)],
            ["Library sections", v.PlexSections.Count == 0 ? "none (all)" : E(string.Join(", ", v.PlexSections))],
            ["Webhook token", v.WebhookTokenSet ? "set" : "not set"],
        ]));
        sb.Append(v.PlexLinked
            ? PostButton("/pxar/link/unlink", "Unlink Plex")
              + "<a href=\"/pxar/link/servers\">Choose server and libraries</a>"
            : PostButton("/pxar/link/start", "Link with Plex"));

        sb.Append("<h2>Shoko MyList</h2>");
        sb.Append(v.SnapshotError is { } error
            ? $"<p class=\"bad\">MyList unavailable: {E(error)}</p>"
            : "<p>Last fetched: " + E(Time(v.SnapshotFetchedAt)) + (v.SnapshotFresh is { } fresh ? (fresh ? " (fresh)" : " (stale)") : "") + "</p>");

        sb.Append("<h2>Worker</h2>");
        sb.Append(Table(["Item", "Value"],
        [
            ["Loop", v.LoopRunning ? "running" : "stopped"],
            ["Run in progress since", v.RunStartedAt is null ? "idle" : E(Time(v.RunStartedAt))],
            ["Next scheduled run", v.PollMinutes <= 0 ? "polling off" : E(Time(v.NextPollAt))],
            ["Last run", E(Time(v.LastRunAt))],
            ["Last status", E(v.LastStatus ?? "none yet")],
            ["Last run counts", v.LastRunId is null ? "none yet" : $"<a href=\"{E(Url("/pxar/runs/" + v.LastRunId))}\">{E(v.LastRunId)}</a>: {Counts(v.LastRunCounts)}"],
        ]));
        sb.Append(PostButton("/pxar/run?apply=false", "Run Plan"));
        sb.Append(PostButton("/pxar/run?apply=true", "Run Apply"));
        return Layout("Status", sb.ToString(), "/pxar");
    }

    public static string LinkPending(PlexPin pin, string? notice = null)
    {
        var body = "<h1>Link with Plex</h1>"
            + (string.IsNullOrEmpty(notice) ? "" : $"<p class=\"note\">{E(notice)}</p>")
            + $"<p>1. <a href=\"{E(pin.AuthUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">Open plex.tv and approve the link</a> (code {E(pin.Code)}).</p>"
            + "<p>2. Then check the link status:</p>"
            + "<form method=\"get\" action=\"/pxar/link/check\">"
            + $"<input type=\"hidden\" name=\"pinId\" value=\"{E(pin.PinId)}\">"
            + $"<input type=\"hidden\" name=\"code\" value=\"{E(pin.Code)}\">"
            + "<button type=\"submit\">Check link status</button></form>";
        return Layout("Link with Plex", body, "/pxar");
    }

    public static string Servers(IReadOnlyList<PlexServer> servers)
    {
        var rows = servers.SelectMany(s => s.Connections.Select(c => new[]
        {
            E(s.Name),
            E(c.Uri),
            c.Local ? "local" : "remote",
            PostButton("/pxar/link/server", "Use this server", $"<input type=\"hidden\" name=\"uri\" value=\"{E(c.Uri)}\">"),
        }));
        var body = "<h1>Choose a Plex server</h1>" + Table(["Server", "Address", "Network", ""], rows, "No Plex servers found for this account.");
        return Layout("Plex server", body, "/pxar");
    }

    public static string Sections(IReadOnlyList<PlexSection> sections, IReadOnlyCollection<int> selected)
    {
        var boxes = string.Concat(sections.Select(s =>
            $"<div><label><input type=\"checkbox\" name=\"section\" value=\"{E(s.Key)}\"{(selected.Contains(s.Key) ? " checked" : "")}> "
            + $"{E(s.Title)} <span class=\"note\">({E(s.Type)}, id {E(s.Key)})</span></label></div>"));
        var body = "<h1>Choose anime libraries</h1>"
            + (sections.Count == 0
                ? "<p class=\"note\">No library sections found on this server.</p>"
                : $"<form method=\"post\" action=\"/pxar/link/sections\">{boxes}<button type=\"submit\">Save sections</button></form>");
        return Layout("Plex sections", body, "/pxar");
    }

    public static string Message(string title, string message) =>
        Layout(title, $"<h1>{E(title)}</h1><p>{E(message)}</p><p><a href=\"/pxar\">Back to status</a></p>");

    // ---- runs ----------------------------------------------------------------------------------------------

    public static string Runs(IReadOnlyList<RunSummary> runs)
    {
        var rows = runs.Select(r => new[]
        {
            $"<a href=\"{E(Url("/pxar/runs/" + r.RunId))}\">{E(r.RunId)}</a>",
            E(r.Meta.Mode),
            E(ScopeLabel(r)),
            E(r.Meta.Snapshot),
            E(r.Rows),
            Counts(r.Counts),
        });
        return Layout("Runs", "<h1>Runs</h1>" + Table(["Run", "Mode", "Scope", "Snapshot", "Rows", "Counts"], rows, "No runs yet."), "/pxar/runs");
    }

    private static string ScopeLabel(RunSummary r)
    {
        var parts = new List<string> { r.Meta.Full ? "full" : "scoped" };
        if (r.Meta.Rules is { } rules)
            parts.Add("rules " + string.Join('+', rules));
        if (r.Meta.FileId is { } file)
            parts.Add("file " + file.ToString(CultureInfo.InvariantCulture));
        return string.Join(", ", parts);
    }

    public static string RunDetail(RunSummary run, IReadOnlyList<ReportRow> rows, int total, RunFilters f)
    {
        var path = "/pxar/runs/" + run.RunId;
        var form = $"<form method=\"get\" action=\"{E(path)}\">"
            + Select("rule", "Rule", Rules, f.Rule) + Select("status", "Status", Statuses, f.Status)
            + $"<label>Reason <input name=\"reason\" value=\"{E(f.Reason)}\"></label>"
            + $"<label>Search <input name=\"q\" value=\"{E(f.Q)}\"></label>"
            + "<button type=\"submit\">Filter</button></form>";
        var csv = Url(path + "/csv", ("rule", f.Rule), ("status", f.Status), ("reason", f.Reason), ("q", f.Q));
        var body = $"<h1>Run {E(run.RunId)}</h1>"
            + $"<p>{E(run.Meta.Mode)}, {E(ScopeLabel(run))}, snapshot {E(run.Meta.Snapshot)}. {Counts(run.Counts)}</p>"
            + form
            + $"<p class=\"note\">{E(rows.Count)} of {E(total)} rows. <a href=\"{E(csv)}\">Download CSV</a></p>"
            + Table(ReportWriter.Columns, rows.Select(r => ReportWriter.Columns.Select((_, i) => E(r.Value(i)))), "No rows match.");
        return Layout("Run " + run.RunId, body, "/pxar/runs");
    }

    private static string Select(string name, string label, IEnumerable<string> options, string current)
    {
        var all = options.Contains(current) || current.Length == 0 ? options : options.Append(current);
        return $"<label>{E(label)} <select name=\"{E(name)}\"><option value=\"\">any</option>"
            + string.Concat(all.Select(o => $"<option value=\"{E(o)}\"{(o == current ? " selected" : "")}>{E(o)}</option>"))
            + "</select></label>";
    }

    // ---- reported ------------------------------------------------------------------------------------------

    public static string Reported(RunSummary? latest, RunSummary? previous, IReadOnlyList<ReasonCount> counts)
    {
        if (latest is null)
            return Layout("Reported", "<h1>Reported items</h1><p class=\"note\">No complete run report yet.</p>", "/pxar/reported");
        var intro = $"<p class=\"note\">From the latest full run, <a href=\"{E("/pxar/runs/" + latest.RunId)}\">{E(latest.RunId)}</a>. "
            + (previous is null
                ? "There is no previous full run to compare with."
                : $"Change is against the previous full run, <a href=\"{E("/pxar/runs/" + previous.RunId)}\">{E(previous.RunId)}</a>.")
            + "</p>";
        var rows = counts.Select(c => new[]
        {
            E(c.Rule),
            $"<a href=\"{E(Url("/pxar/runs/" + latest.RunId, ("status", "reported"), ("rule", c.Rule), ("reason", c.Reason)))}\">{E(c.Reason)}</a>",
            E(c.Count),
            c.Change is { } d ? E(d > 0 ? "+" + d.ToString(CultureInfo.InvariantCulture) : d.ToString(CultureInfo.InvariantCulture)) : "n/a",
        });
        return Layout("Reported", "<h1>Reported items</h1>" + intro + Table(["Rule", "Reason", "Items", "Change"], rows, "Nothing reported."), "/pxar/reported");
    }

    // ---- ledger --------------------------------------------------------------------------------------------

    public static string Ledger(IReadOnlyList<LedgerRow> rows, long total, int page, int pageSize)
    {
        var table = Table(
            ["id", "rule", "status", "rating_key", "file_id", "fid", "when", "before", "after"],
            rows.Select(r => new[]
            {
                E(r.Id), E(r.Rule), E(r.Status), E(r.RatingKey), E(r.FileId), E(r.Fid), E(r.When),
                $"<pre>{E(r.Before)}</pre>", $"<pre>{E(r.After)}</pre>",
            }),
            "The ledger is empty.");
        var last = (int)Math.Max(1, (total + pageSize - 1) / pageSize);
        var pager = "<p>"
            + (page > 1 ? $"<a href=\"{E(Url("/pxar/ledger", ("page", (page - 1).ToString(CultureInfo.InvariantCulture)), ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture))))}\">Newer</a> " : "")
            + $"Page {E(page)} of {E(last)} ({E(total)} rows)"
            + (page < last ? $" <a href=\"{E(Url("/pxar/ledger", ("page", (page + 1).ToString(CultureInfo.InvariantCulture)), ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture))))}\">Older</a>" : "")
            + "</p>";
        return Layout("Ledger", "<h1>Ledger</h1>" + pager + table, "/pxar/ledger");
    }
}
