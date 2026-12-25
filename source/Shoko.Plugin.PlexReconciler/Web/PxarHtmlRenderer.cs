using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// Pure HTML for the <c>/pxar</c> pages: full documents, inline <c>&lt;style&gt;</c> only and no script. Every value
/// that is not a literal here goes through <see cref="E"/> or is passed as text to a helper that encodes it
/// (<see cref="Markup"/>); report cells are shown without the CSV formula guard, still escaped.
/// </summary>
public static class PxarHtmlRenderer
{
    public const string ProductName = "Plex AniDB Reconciler";

    /// <summary>Stands in for the webhook token in the addresses the status page shows; the token itself is never printed.</summary>
    public const string TokenPlaceholder = "YOUR_WEBHOOK_TOKEN";

    /// <summary>How often the status page reloads while a run is active or waiting.</summary>
    public const int RefreshSeconds = 10;

    internal static readonly Markup BackToStatus = Raw("<a href=\"/pxar\">Back to status</a>");
    internal static readonly Markup Cancel = Raw("<a href=\"/pxar\">Cancel</a>");

    public static string E(object? value) => Markup.Encode(value);

    private static Markup Raw(string html) => Markup.Trusted(html);

    private static string Url(string path, params (string Key, string Value)[] query)
    {
        var parts = query.Where(q => q.Value.Length > 0).Select(q => Uri.EscapeDataString(q.Key) + "=" + Uri.EscapeDataString(q.Value));
        var qs = string.Join('&', parts);
        return qs.Length == 0 ? path : path + "?" + qs;
    }

    internal static Markup Link(string href, string text) => Raw($"<a href=\"{E(href)}\">{E(text)}</a>");

    private static Markup RunLink(string runId) => Link("/pxar/runs/" + runId, runId);

    internal static Markup Span(string cssClass, string text) => Raw($"<span class=\"{E(cssClass)}\">{E(text)}</span>");

    internal static string Plural(long count, string one, string many) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + (count == 1 ? one : many);

    // ---- time ----------------------------------------------------------------------------------------------------

    /// <summary><c>2026-12-07 18:04 UTC</c> inside a <c>&lt;time&gt;</c> element that carries the exact instant.</summary>
    public static Markup Time(DateTimeOffset value) => Raw(
        $"<time datetime=\"{E(IsoTime.Utc(value))}\">{E(value.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))} UTC</time>");

    /// <summary>A stored ISO timestamp as <see cref="Time(DateTimeOffset)"/>; text that is not a timestamp is shown as it is.</summary>
    private static Markup Time(string stored) =>
        DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? Time(value)
            : Markup.Text(stored);

    /// <summary>When a run started, read from its id (<c>20261207T180411Z-ab12cd</c>).</summary>
    public static DateTimeOffset? RunStarted(string runId) =>
        ReportReader.IsValidRunId(runId)
        && DateTimeOffset.TryParseExact(
            runId[..16], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var started)
            ? started
            : null;

    // ---- page parts ----------------------------------------------------------------------------------------------

    /// <remarks>
    /// No top navigation: Shoko's sidebar has one entry per page (<see cref="Plugin.GetPages"/>). <paramref name="section"/>
    /// and <paramref name="isSectionPage"/> only say which of those entries the page belongs to.
    /// </remarks>
    /// <param name="refresh">Reload the status page every <see cref="RefreshSeconds"/> seconds.</param>
    public static string Layout(string title, string body, NavPage section, bool isSectionPage = false, bool refresh = false)
    {
        // The target drops the query, so a "queued" notice is not repeated on every reload.
        var meta = refresh
            ? $"<meta http-equiv=\"refresh\" content=\"{RefreshSeconds.ToString(CultureInfo.InvariantCulture)};url=/pxar\">"
            : "";
        return "<!doctype html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + $"<meta name=\"color-scheme\" content=\"dark\"><meta name=\"theme-color\" content=\"{PxarStyle.PageColor}\">" + meta
            + $"<title>{E(title)} - {ProductName}</title><style>{PxarStyle.Css}</style></head><body>"
            + "<a class=\"skip\" href=\"#main\">Skip to content</a>"
            + $"<main id=\"main\">{body}</main></body></html>\n";
    }

    /// <summary>A card for a page that asks one thing: a confirmation, a message, a short form.</summary>
    private static string Card(string content) => $"<div class=\"card\">{content}</div>";

    /// <summary>A titled card; the heading names the region for screen readers.</summary>
    private static string Panel(string title, string content)
    {
        var id = "panel-" + string.Concat(title.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-'));
        return $"<section class=\"panel\" aria-labelledby=\"{E(id)}\"><h2 id=\"{E(id)}\">{E(title)}</h2><div class=\"panel-body\">{content}</div></section>";
    }

    /// <summary>One figure of the summary row at the top of the status page.</summary>
    private static string Stat(string label, Markup value, Markup? note = null) =>
        $"<div class=\"stat\"><p class=\"stat-label\">{E(label)}</p><p class=\"stat-value\">{value.Html}</p>"
        + (note is { } detail ? $"<p class=\"stat-note\">{detail.Html}</p>" : "") + "</div>";

    /// <summary>A data table. Cells are encoded unless they are <see cref="Markup"/> the caller built.</summary>
    /// <param name="scrollLabel">Set for a wide table: it then scrolls sideways inside a region of this name.</param>
    internal static string Table(
        IEnumerable<string> headers, IEnumerable<IEnumerable<Markup>> rows, string empty, string? scrollLabel = null)
    {
        var list = rows.ToList();
        if (list.Count == 0)
            return $"<p class=\"note\">{E(empty)}</p>";
        var table = "<table><thead><tr>" + string.Concat(headers.Select(h => $"<th scope=\"col\">{E(h)}</th>")) + "</tr></thead><tbody>"
            + string.Concat(list.Select(r => "<tr>" + string.Concat(r.Select(c => $"<td>{c.Html}</td>")) + "</tr>"))
            + "</tbody></table>";
        return scrollLabel is null
            ? table
            : $"<div class=\"scroll\" role=\"region\" aria-label=\"{E(scrollLabel)}\" tabindex=\"0\">{table}</div>";
    }

    /// <summary>A two-column table whose first column is the row header.</summary>
    private static string KeyValues(params (string Label, Markup Value)[] rows) =>
        "<table class=\"kv\"><tbody>"
        + string.Concat(rows.Select(r => $"<tr><th scope=\"row\">{E(r.Label)}</th><td>{r.Value.Html}</td></tr>"))
        + "</tbody></table>";

    private enum ButtonKind
    {
        Default,
        Primary,
        Danger,
    }

    /// <summary>A form of one button. <paramref name="hidden"/> fields are sent with it.</summary>
    public static Markup PostButton(string action, string label, params (string Name, object Value)[] hidden) =>
        PostButton(ButtonKind.Default, action, label, hidden);

    private static Markup PostButton(ButtonKind kind, string action, string label, params (string Name, object Value)[] hidden) =>
        Raw($"<form method=\"post\" action=\"{E(action)}\">"
            + string.Concat(hidden.Select(h => $"<input type=\"hidden\" name=\"{E(h.Name)}\" value=\"{E(h.Value)}\">"))
            + $"<button type=\"submit\"{ClassOf(kind)}>{E(label)}</button></form>");

    private static string ClassOf(ButtonKind kind) => kind switch
    {
        ButtonKind.Primary => " class=\"primary\"",
        ButtonKind.Danger => " class=\"danger\"",
        _ => "",
    };

    internal static string Actions(params Markup[] actions) =>
        actions.Length == 0 ? "" : "<div class=\"actions\">" + string.Concat(actions.Select(a => a.Html + " ")) + "</div>";

    /// <summary>What a run with no rows means: a clean library is not the same as a run that could not compare.</summary>
    private static string NothingToShow(string? snapshot, bool full) =>
        snapshot == SnapshotState.Unavailable.Value() ? "Nothing was compared: Shoko could not load the AniDB MyList."
        : snapshot == SnapshotState.Stale.Value() ? "Nothing to change. The MyList was stale or empty, so the Plex owner's watch dates were not written to Shoko."
        : full ? "Nothing to change."
        : "Nothing to change for the items this run covered.";

    private static int CountOrder(string key)
    {
        for (var i = 0; i < PxarLabels.Statuses.Count; i++)
            if (PxarLabels.Statuses[i].Wire == key)
                return i;
        return PxarLabels.Statuses.Count;
    }

    private static Markup Counts(IReadOnlyDictionary<string, int>? counts, string? snapshot, bool full = true)
    {
        // The snapshot state has its own place on every page that shows counts.
        var shown = (counts ?? new Dictionary<string, int>())
            .Where(c => c.Key != Reasons.SnapshotUnavailable)
            .OrderBy(c => CountOrder(c.Key))
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
        return shown.Count == 0
            ? Markup.Text(NothingToShow(snapshot, full))
            : Raw(string.Join(", ", shown.Select(c => $"<span title=\"{E(c.Key)}\">{E(PxarLabels.ForCount(c.Key))}: {E(c.Value)}</span>")));
    }

    /// <summary>A label with its wire value in small text; a value without a label is shown as it is.</summary>
    internal static Markup Labelled(Label? label, string wire) =>
        label is null ? Markup.Text(wire) : Raw($"{E(label.Name)} <small>{E(wire)}</small>");

    private static string Legend(IEnumerable<string> reasons)
    {
        var sb = new StringBuilder("<details><summary>What the rules, results and reasons mean</summary><dl>");
        foreach (var (rule, description) in PxarLabels.Rules)
            sb.Append($"<dt>{E(rule)}</dt><dd>{E(description)}</dd>");
        foreach (var (wire, label) in PxarLabels.Statuses)
            sb.Append($"<dt>{Labelled(label, wire).Html}</dt><dd>{E(label.Description)}</dd>");
        foreach (var reason in reasons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            if (PxarLabels.ForReason(reason) is { } label)
                sb.Append($"<dt>{Labelled(label, reason).Html}</dt><dd>{E(label.Description)}</dd>");
        return sb.Append("</dl></details>").ToString();
    }

    // ---- messages ------------------------------------------------------------------------------------------------

    /// <summary>A page with one message and the next steps it offers; without any, a link back to the status page.</summary>
    public static string Message(string title, Markup message, NavPage section, params Markup[] actions) =>
        Layout(title, Card($"<h1>{E(title)}</h1><p>{message.Html}</p>" + Actions(actions.Length == 0 ? [BackToStatus] : actions)), section);

    /// <summary>
    /// The answer to a form a browser sent without a valid sign-in. Every such caller gets the same page, so it does
    /// not tell whether there ever was a session.
    /// </summary>
    public static string SessionExpired() => Message(
        "Session expired",
        "Your session has expired, so nothing was saved. Sign in again, then repeat the change.",
        NavPage.Status,
        Link(PxarSessionEndpoints.PagePath, "Sign in again"));

    public static string PlexTvUnavailable(Markup retry) => Message(
        "plex.tv did not respond",
        "plex.tv did not respond. Check that the Shoko server has internet access, then try again.",
        NavPage.Status,
        retry, BackToStatus);

    public static string LinkExpired() => Message(
        "Link with Plex",
        "The sign-in request expired or was rejected. Start again.",
        NavPage.Status,
        PostButton(ButtonKind.Primary, "/pxar/link/start", "Link with Plex"), BackToStatus);

    public static string LinkReplaced() => Message(
        "Link with Plex",
        "This sign-in request was replaced by a newer one. Use the newest tab or start again.",
        NavPage.Status,
        Link("/pxar/link/pending", "Open the newest request"), PostButton("/pxar/link/start", "Start over"), BackToStatus);

    /// <param name="back">Links to put before the one to Status, for a page the admin came from.</param>
    public static string PlexTokenRejected(params Markup[] back) => Message(
        "Plex rejected the token",
        "Plex rejected the stored token. Unlink and link with Plex again.",
        NavPage.Status,
        [Link("/pxar/link/unlink", "Unlink Plex…"), .. back, BackToStatus]);

    /// <inheritdoc cref="PlexTokenRejected"/>
    public static string PlexServerUnreachable(string plexUrl, params Markup[] back) => Message(
        "Plex server not reachable",
        $"Shoko could not reach your Plex server at {plexUrl}. Pick a different address.",
        NavPage.Status,
        [Link("/pxar/link/servers", "Choose a server"), .. back, BackToStatus]);

    public static string AddressNotReachable(string uri) => Message(
        "Plex server not reachable",
        $"Shoko could not reach {uri}. The address was not saved.",
        NavPage.Status,
        Link("/pxar/link/servers", "Pick a different address"), BackToStatus);

    /// <summary>Why a redirect is a dead end, in the words every page about it uses.</summary>
    private const string RedirectNotFollowed = "The Plex token is not sent along a redirect.";

    /// <inheritdoc cref="PlexTokenRejected"/>
    public static string PlexServerRedirects(string plexUrl, params Markup[] back) => Message(
        "Plex URL redirects",
        $"The Plex URL {plexUrl} redirects to another address. {RedirectNotFollowed} Choose the address the server answers on itself.",
        NavPage.Status,
        [Link("/pxar/link/servers", "Choose a server"), .. back, BackToStatus]);

    public static string AddressRedirects(string uri) => Message(
        "Plex URL redirects",
        $"{uri} redirects to another address. {RedirectNotFollowed} The address was not saved.",
        NavPage.Status,
        Link("/pxar/link/servers", "Pick a different address"), BackToStatus);

    public static string LedgerUnavailable(string cause) => Message(
        "Ledger unavailable",
        $"The ledger file could not be opened ({cause}). No run will write until it can. Shoko's log has the details.",
        NavPage.Ledger);

    // ---- status --------------------------------------------------------------------------------------------------

    /// <summary>
    /// The Status page notice for webhooks that named items Plex had no play for. Only counts are shown. It does not
    /// suggest adding a trigger: one that fires for unwatched items (Playback Stop) is itself counted here.
    /// </summary>
    public static string PlayTimingNotice(PlayTimingCounts t) =>
        $"Webhooks named {Plural(t.Deferred, "item", "items")} that Plex had no play for yet "
        + $"({Plural(t.Applied, "re-check run", "re-check runs")} wrote changes, "
        + $"{t.GaveUp.ToString(CultureInfo.InvariantCulture)} gave up). "
        + "If these were watched episodes, the webhook reached the plugin before Plex recorded the play: "
        + "in Tautulli, raise Watched Percent for TV Episodes to 90 or higher. "
        + "A trigger that fires for an unwatched item, such as Playback Stop, is counted here too.";

    public static string Status(StatusView v)
    {
        var sb = new StringBuilder($"<h1>{ProductName}</h1>");
        if (!string.IsNullOrEmpty(v.Notice))
            sb.Append($"<p class=\"notice\" role=\"status\">{E(v.Notice)}</p>");

        if (v.PlayTiming.Deferred > 0)
            sb.Append($"<p class=\"notice\" role=\"status\">{PlayTimingNotice(v.PlayTiming)}</p>");

        sb.Append(Summary(v));
        var plex = new StringBuilder();
        var canPickLibraries = CanPickLibraries(v);
        if (v.Problem.IsPlex)
            plex.Append(Problem(v));
        var rows = new List<(string Label, Markup Value)>
        {
            ("Plex account", PlexAccount(v)),
            ("Server", v.PlexUrl.Length > 0 ? v.PlexUrl
                : v.PlexTokenStored ? Raw("not chosen. ") + Link("/pxar/link/servers", "Next step: choose a server")
                : "not chosen"),
            ("Libraries", v.PlexLibraries.Count > 0 ? string.Join(", ", v.PlexLibraries)
                : Span("warn", "none selected: runs will scan nothing")
                  + (canPickLibraries ? Raw(" ") + Link("/pxar/link/sections", "Choose libraries") : Raw(""))),
            ("Path map", Plural(v.PathMapEntries, "entry", "entries")),
            ("Shoko user", v.ShokoUserId is { } user ? "id " + user.ToString(CultureInfo.InvariantCulture) : "the first admin user"),
            ("Synced users", SyncedUsers(v.MappedUsers)),
        };
        if (v.LibraryNotes.Count > 0)
            rows.Add(("Library notes from the last run", LibraryNotes(v.LibraryNotes, canPickLibraries)));
        if (v.LeftOutUsers.Count > 0)
            rows.Add(("Left out of the last run", LeftOutUsers(v.LeftOutUsers)));
        plex.Append(KeyValues([.. rows]));
        plex.Append(v.PlexTokenStored
            ? Actions(
                Link("/pxar/link/servers", "Choose server"),
                canPickLibraries ? Link("/pxar/link/sections", "Choose libraries") : Raw(""),
                canPickLibraries ? Link(UsersPage.PagePath, "Pair users") : Raw(""),
                Link("/pxar/link/unlink", "Unlink Plex…"))
            : Actions(PostButton(ButtonKind.Primary, "/pxar/link/start", "Link with Plex")));

        sb.Append(Panel("Plex", plex.ToString()));
        sb.Append(Panel("Webhook token", WebhookPanel(v)));
        sb.Append(Panel("Rules", RulesForm(v.Rules)));
        sb.Append(Panel("Resume positions", PositionsPanel.Html(v.Positions)));
        sb.Append(Panel("AniDB MyList", MyList(v)));

        var runs = new StringBuilder();
        if (!v.LoopRunning)
            runs.Append(WorkerStopped(v));
        if (v.Problem.Kind != ProblemKind.None && !v.Problem.IsPlex && v.Problem.Kind != ProblemKind.SnapshotUnavailable)
            runs.Append(Problem(v));
        runs.Append(KeyValues(
            ("Now", Now(v)),
            ("Waiting", Plural(v.QueuedRequests, "request", "requests")),
            ("Background loop", v.LoopRunning ? "running" : Span("bad", "stopped")),
            ("Poll interval", PollInterval(v)),
            ("Next automatic apply run", NextPoll(v)),
            ("Last run", LastRunTime(v.Last)),
            ("Last result", LastResult(v.Last.Status)),
            ("Last run counts", LastCounts(v.Last))));
        // Without the loop nothing drains the queue: a reload would never show a change, and a new request would only wait.
        // A refused Rules form is not reloaded either: that would throw away what was typed and the reason.
        // The answer that shows a new webhook token is not reloaded either: the token is shown once and a reload would lose it.
        var refresh = v.Busy && v.LoopRunning && v.Rules.Error is null && v.NewWebhookToken is null;
        if (v.LoopRunning)
        {
            runs.Append(!v.Busy
                ? Actions(PostButton(ButtonKind.Primary, "/pxar/run?apply=false", "Dry run (changes nothing)"), Link("/pxar/run/apply", "Apply changes…"))
                : refresh
                    ? $"<p class=\"note\">A run is active or waiting. This page reloads every {RefreshSeconds.ToString(CultureInfo.InvariantCulture)} seconds; the run controls return when the queue is empty.</p>"
                    : "<p class=\"note\">A run is active or waiting. The run controls return when the queue is empty.</p>");
        }

        sb.Append(Panel("Runs", runs.ToString()));

        sb.Append($"<footer><p class=\"note\">PXAR in these addresses is the short name of {ProductName}.</p></footer>");
        return Layout("Status", sb.ToString(), NavPage.Status, isSectionPage: true, refresh: refresh);
    }

    /// <summary>
    /// Whether a webhook token is set, the one just generated (only in the answer to generating it), and the settings
    /// to paste into Tautulli and Plex. The stored token is never shown: the examples carry the new token when there
    /// is one and <see cref="TokenPlaceholder"/> otherwise.
    /// </summary>
    private static string WebhookPanel(StatusView v)
    {
        var sb = new StringBuilder();
        if (v.WebhookTokenSet)
            sb.Append(KeyValues(("Webhook token", "set")));
        else
            sb.Append("<p class=\"warn\">Webhook disabled. <code>/pxar/trigger</code> accepts only a Shoko admin API key.</p>");
        if (!string.IsNullOrEmpty(v.NewWebhookToken))
        {
            sb.Append($"<p>New token: <code id=\"new-token\" class=\"token\">{E(v.NewWebhookToken)}</code> "
                + "<button type=\"button\" data-copy=\"new-token\" hidden>Copy</button> "
                + "<span id=\"new-token-status\" role=\"status\" aria-live=\"polite\"></span></p>");
            sb.Append($"<script>{CopyScript}</script>");
        }
        sb.Append(Actions(Link("/pxar/webhook-token", "Generate new token")));

        var token = string.IsNullOrEmpty(v.NewWebhookToken) ? TokenPlaceholder : v.NewWebhookToken;
        sb.Append("<h3>Tautulli</h3>");
        sb.Append("<p>Webhook agent, trigger on Watched:</p>");
        sb.Append($"<p>URL: <code>{E(v.BaseUrl + "/pxar/trigger")}</code>, method POST</p>");
        sb.Append($"<p>JSON Headers: <code>{E("{\"X-Pxar-Token\": \"" + token + "\"}")}</code></p>");
        sb.Append($"<p>JSON Data: <code>{E("{\"rating_key\": \"{rating_key}\", \"account_id\": \"{user_id}\"}")}</code></p>");
        sb.Append("<p class=\"note\">Test Notifications sends the header and data fields of the dialog itself, not the saved ones, "
            + "so fill the header in there too. A test with empty data queues a full apply run.</p>");
        sb.Append("<h3>Plex</h3>");
        sb.Append($"<p>Webhook URL: <code>{E(v.BaseUrl + "/pxar/webhook/plex?token=" + token)}</code></p>");
        sb.Append($"<p class=\"note\">{(string.IsNullOrEmpty(v.NewWebhookToken) ? "Replace " + TokenPlaceholder + " with your webhook token; it is not shown here after it is generated. " : "")}"
            + "Use the address Plex and Tautulli reach Shoko on if it differs from this one.</p>");
        return sb.ToString();
    }

    /// <summary>
    /// Reveals each <c>button[data-copy]</c> and copies the text of the element it names. The clipboard API needs HTTPS
    /// or localhost; on plain HTTP the script selects the text and asks the browser to copy it. It holds no secret: it
    /// reads the token from the page. Only the answer that shows a new token runs it, allowed by
    /// <see cref="CopyScriptSource"/> in that answer's policy.
    /// </summary>
    private const string CopyScriptText = """
        (function () {
          document.querySelectorAll('button[data-copy]').forEach(function (button) {
            var source = document.getElementById(button.dataset.copy);
            var status = document.getElementById(button.dataset.copy + '-status');
            if (!source) { return; }
            function say(text) { if (status) { status.textContent = text; } }
            function selectAndCopy() {
              var range = document.createRange();
              range.selectNodeContents(source);
              var selection = window.getSelection();
              selection.removeAllRanges();
              selection.addRange(range);
              var copied = false;
              try { copied = document.execCommand('copy'); } catch (e) { copied = false; }
              say(copied ? 'Copied.' : 'Selected. Press Ctrl+C to copy.');
            }
            button.hidden = false;
            button.addEventListener('click', function () {
              if (navigator.clipboard && window.isSecureContext) {
                navigator.clipboard.writeText(source.textContent).then(function () { say('Copied.'); }, selectAndCopy);
              } else {
                selectAndCopy();
              }
            });
          });
        })();
        """;

    /// <summary>
    /// <paramref name="text"/> with every line ending as a single LF. The line breaks of a raw string literal are
    /// the ones of the source file, which depend on how it was checked out.
    /// </summary>
    internal static string LfOnly(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>
    /// The copy script as it is served and as it is hashed for <see cref="CopyScriptSource"/>: one LF-only text for
    /// both, so the hash in the policy always matches the script in the page.
    /// </summary>
    public static readonly string CopyScript = LfOnly(CopyScriptText);

    /// <summary>The <c>script-src</c> source that allows <see cref="CopyScript"/> and no other script.</summary>
    public static readonly string CopyScriptSource =
        "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(CopyScript))) + "'";

    /// <summary>Asks before replacing the webhook token, since the old one stops working at once.</summary>
    public static string WebhookTokenConfirm() => Message(
        "Generate a new webhook token?",
        "The current webhook token stops working at once. Tautulli and Plex must be updated with the new one, which is shown once.",
        NavPage.Status,
        PostButton(ButtonKind.Danger, "/pxar/webhook-token", "Generate new token"),
        Cancel);

    /// <summary>The new token alone, for when the Status page around it cannot be drawn.</summary>
    public static string WebhookTokenOnly(string token, string notice) => Message(
        "Webhook token",
        Raw($"{E(notice)} <code>{E(token)}</code>"),
        NavPage.Status);

    /// <summary>
    /// The only editor of the path map and the re-watch rule, which Shoko's settings form cannot draw. Plain form
    /// fields, no script: <c>plex_prefix[i]</c> and <c>shoko_prefix[i]</c> per row, plus one empty row to add an entry.
    /// </summary>
    private static string RulesForm(RulesView rules)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(rules.Error))
            sb.Append($"<p class=\"problem\" role=\"alert\">{E(rules.Error)}</p>");
        sb.Append("<form method=\"post\" action=\"/pxar/rules\">");
        sb.Append("<p><label>Re-watch of a newer release<select name=\"r2b\">");
        foreach (var (value, text) in new[]
        {
            ("Record", "Record: mark the newer file watched on AniDB with its own watch date"),
            ("Ignore", "Ignore: change nothing and only list it in the report"),
        })
            sb.Append($"<option value=\"{E(value)}\"{(value == rules.Rewatch ? " selected" : "")}>{E(text)}</option>");
        sb.Append("</select></label></p>");

        sb.Append("<h3>Path map</h3>");
        sb.Append("<p class=\"note\">Only needed when Plex and Shoko see the same files under different folders. "
            + "The longest matching prefix wins. A row with only one prefix is kept but has no effect. "
            + "Clear both prefixes of a row to remove it.</p>");
        sb.Append("<table><thead><tr><th scope=\"col\">Plex prefix</th><th scope=\"col\">Shoko prefix</th></tr></thead><tbody>");
        var rows = rules.Rows.Append(new PathMapRow("", "")).ToList();
        for (var i = 0; i < rows.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            sb.Append("<tr>"
                + $"<td><input type=\"text\" name=\"plex_prefix[{n}]\" value=\"{E(rows[i].Plex)}\" aria-label=\"Plex prefix, row {E(i + 1)}\"></td>"
                + $"<td><input type=\"text\" name=\"shoko_prefix[{n}]\" value=\"{E(rows[i].Shoko)}\" aria-label=\"Shoko prefix, row {E(i + 1)}\"></td>"
                + "</tr>");
        }

        sb.Append("</tbody></table>");
        sb.Append("<div class=\"actions\"><button type=\"submit\" class=\"primary\">Save rules</button></div></form>");
        sb.Append($"<p class=\"note\">While a run is active or waiting, this page reloads every {RefreshSeconds.ToString(CultureInfo.InvariantCulture)} seconds "
            + "and changes not yet saved here are lost.</p>");
        return sb.ToString();
    }

    /// <summary>
    /// The answer to a refused or failed Rules save when the Status page cannot be drawn because the stored settings
    /// cannot be read: the Rules panel as posted, with the reason, and nothing that reads the settings.
    /// </summary>
    public static string RulesOnly(RulesView rules, string settingsProblem)
    {
        var body = $"<h1>{ProductName}</h1>"
            + $"<p class=\"problem\" role=\"alert\">{E(settingsProblem)}</p>"
            + Panel("Rules", RulesForm(rules))
            + $"<p>{BackToStatus}</p>";
        return Layout("Rules", body, NavPage.Status, isSectionPage: true);
    }

    /// <summary>The four things an admin wants first, as tiles above the sections.</summary>
    private static string Summary(StatusView v)
    {
        // A stored token is not a checked link: say what is known, as the Plex account row does.
        var plex = !v.PlexTokenStored ? Span("bad", "not linked")
            : v.Problem.IsPlex ? Span("bad", "needs attention")
            : Span("ok", "token stored");
        var server = v.PlexUrl.Length > 0 ? Markup.Text(v.PlexUrl) : Markup.Text("no server chosen");
        var state = v.Last.Snapshot;
        var myList = state == SnapshotState.Ok.Value() ? Span("ok", "ok")
            : state == SnapshotState.Stale.Value() ? Span("warn", "stale")
            : state == SnapshotState.Unavailable.Value() ? Span("bad", "unavailable")
            : Span("note", "not known yet");
        return "<div class=\"stats\">"
            + Stat("Plex", plex, server)
            + Stat("AniDB MyList", myList, "at the last run")
            + Stat("Last run", LastResultBadge(v.Last.Status), LastRunTime(v.Last))
            + Stat("Next automatic run", NextPoll(v), v.Busy ? "a run is active or waiting" : null)
            + "</div>";
    }

    private static string WorkerStopped(StatusView v)
    {
        var waiting = v.QueuedRequests > 0
            ? $" {Plural(v.QueuedRequests, "request is", "requests are")} waiting."
            : "";
        var why = string.IsNullOrEmpty(v.LastError) ? "" : $"<br>Last error: {E(v.LastError)}";
        return "<div class=\"problem\">"
            + E($"The background worker is not running, so runs do not start.{waiting} Restart Shoko to start it again.")
            + why + "</div>";
    }

    private static Markup PlexAccount(StatusView v)
    {
        if (v.PlexTokenStored)
            return "token stored";
        // Unlinking removes the server address with the token, so only the libraries can be left over.
        var kept = v.PlexLibraries.Count > 0;
        return Span("bad", "not linked") + (kept ? ". The libraries below are kept for linking again." : "");
    }

    private static string SyncedUsers(int mapped) =>
        mapped == 0 ? "1 (the Plex owner)"
        : $"{(mapped + 1).ToString(CultureInfo.InvariantCulture)} (the Plex owner and {Plural(mapped, "other", "others")})";

    private static Markup LeftOutUsers(IReadOnlyList<(string Name, string Reason)> users) =>
        Raw(string.Join("<br>", users.Select(u => $"{E(u.Name)}: {Labelled(PxarLabels.ForReason(u.Reason), u.Reason).Html}")));

    private static Markup LibraryNotes(IReadOnlyList<string> reasons, bool canPickLibraries)
    {
        var lines = reasons.Select(reason => Labelled(PxarLabels.ForReason(reason), reason).Html);
        return Raw(string.Join("<br>", canPickLibraries ? lines.Append(Link("/pxar/link/sections", "Choose libraries").Html) : lines));
    }

    private static string MyList(StatusView v)
    {
        var state = v.Last.Snapshot;
        var shown = state == SnapshotState.Ok.Value() ? Span("ok", "ok")
            : state == SnapshotState.Stale.Value() ? Span("warn", "stale")
            : state == SnapshotState.Unavailable.Value() ? Span("bad", "unavailable")
            : Markup.Text("not known yet (no run has finished since Shoko started)");
        var html = $"<p>MyList at last run: {shown.Html}</p>";
        if (state == SnapshotState.Stale.Value())
            html += $"<p>{E("Stale or empty: the Plex owner's watch dates will not be written to Shoko until the MyList is available. Run 'Sync MyList' in Shoko.")}</p>";
        if (state == SnapshotState.Unavailable.Value())
        {
            html += $"<p>{E("Unavailable: Shoko could not load the AniDB MyList. Check Shoko's AniDB login and ban status.")}</p>";
            if (v.Problem.Kind == ProblemKind.SnapshotUnavailable && v.Problem.Detail.Length > 0)
                html += $"<p class=\"note\">{E(v.Problem.Detail)}</p>";
        }
        return html;
    }

    private static Markup Now(StatusView v)
    {
        if (v.RunStartedAt is not { } started)
            return "Idle";
        var mode = v.ActiveApply == true ? "apply" : "dry run";
        var source = string.IsNullOrEmpty(v.ActiveSource) ? "" : $" ({PxarLabels.ForSource(v.ActiveSource)})";
        return Markup.Text($"Running: {mode}{source}, started ") + Time(started);
    }

    private static Markup PollInterval(StatusView v)
    {
        var inUse = v.EffectivePollMinutes ?? v.ConfiguredPollMinutes;
        Markup shown = inUse > 0 ? "every " + Plural(inUse, "minute", "minutes") : "off";
        // The worker reads the interval once, when Shoko starts.
        return v.EffectivePollMinutes is { } effective && effective != v.ConfiguredPollMinutes
            ? shown + Raw(" ") + Span("warn", "Poll interval changed: restart Shoko to apply.")
            : shown;
    }

    private static Markup NextPoll(StatusView v) =>
        (v.EffectivePollMinutes ?? v.ConfiguredPollMinutes) <= 0 ? "polling is off"
        : v.NextPollAt is { } next ? Time(next)
        : "not scheduled yet";

    private static Markup LastRunTime(LastRunView last) =>
        last.At is not { } at ? "never"
        : last.FromHistory ? Time(at) + " (from the run history)"
        : Time(at);

    private static bool Threw(string? status) => status?.StartsWith(WorkerStatus.ErrorPrefix, StringComparison.Ordinal) == true;

    private static Markup LastResultBadge(string? status) => status switch
    {
        null => Markup.Text("none yet"),
        WorkerStatus.Ok => Span("ok", "OK"),
        WorkerStatus.Failed => Span("bad", "Writes failed"),
        WorkerStatus.SnapshotUnavailable => Span("bad", "MyList unavailable"),
        WorkerStatus.LedgerUnreadable => Span("bad", "Watch dates held back"),
        WorkerStatus.NoLibraryRead => Span("bad", "No library read"),
        WorkerStatus.NotConfigured => Span("warn", "Did not start"),
        WorkerStatus.Waiting => Span("warn", "Waiting for Shoko to start"),
        _ => Span("bad", "Failed"),
    };

    private static Markup LastResult(string? status) =>
        status is null ? "none yet" : LastResultBadge(status) + Raw($" <small>{E(status)}</small>");

    private static Markup LastCounts(LastRunView last) =>
        last.RunId is { } runId ? RunLink(runId) + Raw(": ") + Counts(last.Counts, last.Snapshot)
        : last.Status == WorkerStatus.NotConfigured ? "none (run did not start)"
        : Threw(last.Status) ? "none (run failed)"
        : "none yet";

    /// <summary>Whether the library picker can open: it asks the chosen server.</summary>
    private static bool CanPickLibraries(StatusView v) => v.PlexTokenStored && v.PlexUrl.Length > 0;

    private static string Problem(StatusView v)
    {
        var p = v.Problem;
        var body = p.Kind switch
        {
            ProblemKind.PlexTokenRejected =>
                Markup.Text("Plex rejected the stored token. Unlink and link with Plex again. ") + Link("/pxar/link/unlink", "Unlink Plex…"),
            ProblemKind.PlexUnreachable =>
                Markup.Text($"Plex did not answer at {v.PlexUrl}. ") + Link("/pxar/link/servers", "Choose a server"),
            ProblemKind.PlexRedirect =>
                Markup.Text($"The Plex URL {v.PlexUrl} redirects to another address. {RedirectNotFollowed} Choose the address the server answers on itself. ")
                + Link("/pxar/link/servers", "Choose a server"),
            ProblemKind.PlexServerChanged => Markup.Text(p.Detail),
            ProblemKind.PlexError => Markup.Text("Plex answered with an error: " + p.Detail),
            ProblemKind.LedgerUnavailable =>
                Markup.Text($"The ledger file could not be opened ({p.Detail}). No run will write until it can. Shoko's log has the details."),
            ProblemKind.FailedWrites =>
                Markup.Text(p.Detail + ". ") + (v.Last.RunId is { } runId ? RunLink(runId) : Raw("")),
            ProblemKind.LedgerUnreadable =>
                Markup.Text(p.Detail + " ") + (v.Last.RunId is { } heldBack ? RunLink(heldBack) : Raw("")),
            ProblemKind.NoLibraryRead =>
                Markup.Text(p.Detail + " ") + (CanPickLibraries(v) ? Link("/pxar/link/sections", "Choose libraries") : Raw("")),
            ProblemKind.NotConfigured => NotConfigured(v),
            _ => Markup.Text($"The run stopped on an unexpected error ({p.Detail}). Shoko's log has the details."),
        };
        return $"<div class=\"problem\">{body.Html}</div>";
    }

    private static Markup NotConfigured(StatusView v)
    {
        if (v.MissingSettings.Count == 0)
            return "The last run did not start because settings were missing. They are set now.";
        return Raw("The last run did not start.<ul>"
            + string.Concat(MissingSettingSteps(v.MissingSettings, v.PlexTokenStored, v.PlexUrl.Length > 0).Select(step => $"<li>{step.Html}</li>"))
            + "</ul>");
    }

    /// <summary>One line per missing setting, with a link to the step that sets it when that step is open.</summary>
    private static IEnumerable<Markup> MissingSettingSteps(IReadOnlyList<string> missing, bool tokenStored, bool serverChosen)
    {
        foreach (var name in missing)
        {
            yield return name switch
            {
                ReconcileWorker.MissingPlexToken => "No Plex token stored. Use Link with Plex on the status page.",
                ReconcileWorker.MissingPlexUrl => Markup.Text("No Plex server chosen. ")
                    + (tokenStored ? Link("/pxar/link/servers", "Choose a server") : "Link with Plex first."),
                ReconcileWorker.MissingPlexLibraries => Markup.Text("No Plex libraries selected. ")
                    + (tokenStored && serverChosen ? Link("/pxar/link/sections", "Choose libraries") : "Choose a server first."),
                _ => Markup.Text("Missing setting: " + name),
            };
        }
    }

    // ---- apply confirmation and the Plex link flow ---------------------------------------------------------------

    public static string ApplyConfirm(ApplyConfirmView v)
    {
        var sb = new StringBuilder("<h1>Apply changes</h1>");
        sb.Append($"<p>Apply marks episodes played in Plex and sets watch dates in Shoko and AniDB, up to {E(Plural(v.MaxWrites, "write", "writes"))}.</p>");
        if (v.SyncResumePositions)
            sb.Append("<p>It also copies resume positions between Plex and Shoko, within the same limit.</p>");
        sb.Append("<p>Nothing is ever marked unwatched.</p>");
        if (v.LatestDryRun is { } dry)
        {
            var started = RunStarted(dry.RunId) is { } at ? Raw(" (started ") + Time(at) + Raw(")") : Raw("");
            var writes = dry.Counts.GetValueOrDefault(Domain.Status.DryRun.Value());
            sb.Append($"<p>The newest full dry run, {RunLink(dry.RunId).Html}{started.Html}, would make {E(Plural(writes, "write", "writes"))}.</p>");
            if (v.CountsUnconfirmedFilms)
            {
                sb.Append("<p>Films of a movie library that is not confirmed are counted there, but apply does not write them until you save the libraries."
                    + (v.PlexTokenStored && v.PlexServerChosen ? " " + Link("/pxar/link/sections", "Choose libraries").Html : "") + "</p>");
            }
        }
        else
        {
            sb.Append("<p>There is no full dry run yet. A dry run shows what apply would change, and changes nothing.</p>");
        }
        sb.Append("<p>Apply plans again when it starts, so what it changes can differ from the dry run.</p>");
        if (v.MissingSettings.Count > 0)
        {
            sb.Append("<div class=\"problem\">Apply cannot start yet.<ul>"
                + string.Concat(MissingSettingSteps(v.MissingSettings, v.PlexTokenStored, v.PlexServerChosen).Select(step => $"<li>{step.Html}</li>"))
                + "</ul></div>");
            sb.Append(Actions(BackToStatus));
        }
        else
        {
            sb.Append(Actions(PostButton(ButtonKind.Primary, "/pxar/run?apply=true", "Apply now"), Cancel));
        }
        return Layout("Apply changes", Card(sb.ToString()), NavPage.Status);
    }

    /// <param name="minutesLeft">Whole minutes until the PIN stops being pending, rounded up.</param>
    public static string LinkPending(PendingPlexLink pin, int minutesLeft, string? notice = null)
    {
        var body = "<h1>Link with Plex</h1>"
            + (string.IsNullOrEmpty(notice) ? "" : $"<p class=\"notice\" role=\"status\">{E(notice)}</p>")
            + $"<ol><li><a href=\"{E(pin.AuthUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">Open plex.tv and approve the link</a>"
            + $" (opens in a new tab). Approve within {E(Plural(minutesLeft, "minute", "minutes"))}.</li>"
            + $"<li>Come back to this page and check: {PostButton(ButtonKind.Primary, "/pxar/link/check", "Check link status", (PxarUiEndpoints.PinField, pin.PinId)).Html}</li></ol>"
            + $"<p class=\"note\">This sign-in request was started {Time(pin.CreatedAt).Html}. Starting another one, here or in another tab, replaces it.</p>"
            + Actions(PostButton("/pxar/link/start", "Start over"), Cancel);
        return Layout("Link with Plex", Card(body), NavPage.Status);
    }

    public static string Unlink() => Layout(
        "Unlink Plex",
        Card("<h1>Unlink Plex</h1><p>Remove the stored Plex token and server address? Library choices are kept.</p>"
            + "<p>The token is also signed out at plex.tv, so a copy of it stops working. A token typed in by hand, "
            + "for example one copied from a browser, is signed out as well: that browser has to sign in to Plex again.</p>"
            + "<p class=\"note\">Runs cannot start until Plex is linked again.</p>"
            + Actions(PostButton(ButtonKind.Danger, "/pxar/link/unlink", "Remove the token"), Cancel)),
        NavPage.Status);

    /// <summary>Where an address the pages do not offer can still be set, in the words every page about it uses.</summary>
    private const string TypeItInSettings = "If this address is really wanted, type it into Plex URL in the Shoko settings.";

    /// <summary>The answer to picking a plain <c>http</c> address that is not on the local network.</summary>
    public static string AddressNotEncrypted(string uri) => Message(
        "Address not encrypted",
        $"{uri} is not encrypted and not on the local network, so the Plex token is not sent to it and the address was not saved. {TypeItInSettings}",
        NavPage.Status,
        Link("/pxar/link/servers", "Pick a different address"), BackToStatus);

    /// <param name="currentUrl">The saved server address, marked in the list.</param>
    public static string Servers(IReadOnlyList<PlexServer> servers, string currentUrl)
    {
        var rows = servers.SelectMany(s => s.Connections.Select(c => new[]
        {
            s.Name,
            c.Uri == currentUrl ? Markup.Text(c.Uri) + Raw(" <strong>(current)</strong>") : c.Uri,
            Markup.Text(c.Local ? "local network" : "remote") + (c.PlainHttp ? Raw(", ") + Span("warn", "not encrypted") : Raw("")),
            c.CanBePicked
                ? Raw($"<form method=\"post\" action=\"/pxar/link/server\"><input type=\"hidden\" name=\"uri\" value=\"{E(c.Uri)}\">"
                    + "<button type=\"submit\" class=\"primary\">Use this address</button></form>")
                : $"Not offered: the Plex token would be sent unencrypted outside the local network. {TypeItInSettings}",
        }));
        var body = "<h1>Choose a Plex server</h1>"
            + "<p class=\"note\">Shoko checks that the server answers at the address before saving it.</p>"
            + Table(["Server", "Address", "Network", "Action"], rows, "No Plex servers found. Only servers this Plex account owns are listed.", "Plex servers")
            + Actions(Cancel);
        return Layout("Plex server", body, NavPage.Status);
    }

    /// <param name="libraries">Every library of the server; the page offers the ones <see cref="PxarViews.IsOffered"/> names.</param>
    /// <param name="server">The Plex address the list was asked from. The form sends it back, so that it is saved for no other.</param>
    public static string Libraries(IReadOnlyList<PlexSection> libraries, IReadOnlyCollection<int> selected, string server)
    {
        var offered = libraries.Where(s => PxarViews.IsOffered(s, selected)).ToList();
        var boxes = string.Concat(offered.Select(s =>
            $"<div><label><input type=\"checkbox\" name=\"section\" value=\"{E(s.Key)}\"{(selected.Contains(s.Key) ? " checked" : "")}> "
            + $"{E(s.Title)} <span class=\"note\">({E(s.Type)}, id {E(s.Key)})</span>"
            + (PlexSectionTypes.CanBeSynced(s.Type) ? "" : " " + Span("warn", "not supported").Html) + "</label></div>"));
        var others = libraries.Count - offered.Count;
        var leftOut = others == 0 ? ""
            : $"<p class=\"note\">{Plural(others, "other library is", "other libraries are")} not listed: only TV and movie libraries can be synced.</p>";
        var confirms = offered.Exists(s => s.Type == PlexSectionTypes.Movie)
            ? $"<p>{E("Saving also confirms the movie libraries you ticked: the next apply run writes their past plays. Do a dry run first if you haven't.")}</p>"
            : "";
        var body = "<h1>Choose anime libraries</h1>"
            + (offered.Count == 0
                ? $"<p class=\"note\">No {(others == 0 ? "" : "TV or movie ")}libraries found on this server.</p>" + Actions(BackToStatus)
                : $"<form method=\"post\" action=\"/pxar/link/sections\"><input type=\"hidden\" name=\"server\" value=\"{E(server)}\">"
                  + $"<fieldset><legend>Libraries that hold anime</legend>{boxes}</fieldset>{leftOut}{confirms}"
                  + "<button type=\"submit\" class=\"primary\">Save libraries</button></form>" + Actions(Cancel));
        return Layout("Plex libraries", Card(body), NavPage.Status);
    }

    // ---- runs ----------------------------------------------------------------------------------------------------

    public static string Runs(IReadOnlyList<RunSummary> runs)
    {
        var rows = runs.Select(r => new[]
        {
            RunLink(r.RunId),
            RunStarted(r.RunId) is { } started ? Time(started) : "",
            PxarLabels.ForMode(r.Meta.Mode),
            r.Meta.Source is { } source ? PxarLabels.ForSource(source) : "",
            ScopeLabel(r),
            r.Meta.Snapshot,
            Markup.Text(r.Rows),
            Counts(r.Counts, r.Meta.Snapshot, r.Meta.Full),
        });
        return Layout(
            "Runs",
            "<h1>Runs</h1>" + Table(["Run", "Started (UTC)", "Kind", "Trigger", "Scope", "MyList", "Rows", "Result"], rows, "No runs yet.", "Runs"),
            NavPage.Runs,
            isSectionPage: true);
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

    /// <summary>What the pages show for a report's user cell, which is empty for the Plex owner.</summary>
    internal static string UserName(string stored) => stored.Length == 0 ? SyncUser.OwnerName : stored;

    private static readonly string[] RunHeaders =
    [
        "Episode and file", "What", "User", "Rule", "Result", "Reason", "Detail", "Plex item", "Shoko file", "AniDB file",
        "AniDB episodes", "AniDB anime", "Release group", "AniDB state", "AniDB view date (UTC)",
    ];

    private static Markup[] RunRow(ReportRow row)
    {
        var title = row.Value("title");
        var path = row.Value("path");
        var subject = title.Length == 0 && path.Length == 0
            ? Span("note", "not recorded")
            : Raw((title.Length > 0 ? $"<strong>{E(title)}</strong>" : "")
                + (title.Length > 0 && path.Length > 0 ? "<br>" : "")
                + (path.Length > 0 ? $"<span class=\"path\">{E(path)}</span>" : ""));
        var kind = row.Value("kind");
        var when = row.Value("when");
        var what = kind == ActionKind.SetFileWatched.Value() && when.Length > 0
            ? Markup.Text(PxarLabels.ForKind(kind) + " at ") + Time(when)
            : PxarLabels.ForKind(kind);
        var status = row.Value("status");
        var reason = row.Value("reason");
        var detail = row.Value("detail");
        var viewed = row.Value("anidb_viewdate");
        return
        [
            subject,
            what,
            UserName(row.Value("user")),
            row.Value("rule"),
            Labelled(PxarLabels.ForStatus(status), status),
            Labelled(PxarLabels.ForReason(reason), reason),
            Detail(detail),
            row.Value("rating_key"),
            row.Value("file_id"),
            row.Value("fid"),
            row.Value("eids"),
            row.Value("aid"),
            row.Value("release_group"),
            row.Value("anidb_state"),
            viewed.Length > 0 ? Time(viewed) : "",
        ];
    }

    /// <summary>A position row's detail can be a reason followed by both positions; the reason then gets its words.</summary>
    private static Markup Detail(string detail)
    {
        var positions = detail.IndexOf("; Plex ", StringComparison.Ordinal);
        return positions > 0 && PxarLabels.ForReason(detail[..positions]) is { } label
            ? Labelled(label, detail[..positions]) + Markup.Text(detail[positions..])
            : Labelled(PxarLabels.ForReason(detail), detail);
    }

    private static string RunSummaryLine(RunSummary run)
    {
        if (run.Meta.Mode == RunModes.Apply)
        {
            var applied = run.Counts.GetValueOrDefault(Domain.Status.Applied.Value());
            var failed = run.Counts.GetValueOrDefault(Domain.Status.Failed.Value());
            return $"<p>Apply run. {E(applied)} applied, {E(failed)} failed.</p>";
        }
        var writes = run.Counts.GetValueOrDefault(Domain.Status.DryRun.Value());
        var would = writes == 1 ? "1 write would be made." : writes.ToString(CultureInfo.InvariantCulture) + " writes would be made.";
        return $"<p>Dry run. Nothing was changed. {E(would)}"
            + (writes > 0 ? " " + Link("/pxar/run/apply", "Apply changes…").Html : "") + "</p>";
    }

    /// <param name="reasons">The reasons that occur in the run, for the reason filter and the legend.</param>
    public static string RunDetail(
        RunSummary run, IReadOnlyList<ReportRow> rows, int total, RunFilters f, IReadOnlyList<string> reasons)
    {
        var path = "/pxar/runs/" + run.RunId;
        var started = RunStarted(run.RunId) is { } at ? "Started " + Time(at).Html + ". " : "";
        var trigger = run.Meta.Source is { } source ? $"Trigger: {E(PxarLabels.ForSource(source))}. " : "";
        var facts = $"<p class=\"note\">{started}{trigger}Scope: {E(ScopeLabel(run))}. MyList: {E(run.Meta.Snapshot)}.</p>"
            + (run.Meta is { MylistRows: { } readRows, MylistIds: { } readLists }
                ? $"<p class=\"note\">MyList read: {E(readRows)} rows, {E(readLists)} lists</p>"
                : "");
        var form = $"<form method=\"get\" action=\"{E(path)}\">"
            + Select("rule", "Rule", PxarLabels.Rules.Select(r => (r.Rule, r.Rule)), Wire.CurrentRuleName(f.Rule))
            + Select("status", "Result", PxarLabels.Statuses.Select(s => (s.Wire, $"{s.Label.Name} ({s.Wire})")), f.Status)
            + Select("reason", "Reason", reasons.Select(r => (r, PxarLabels.ForReason(r) is { } label ? $"{label.Name} ({r})" : r)), f.Reason)
            + $"<label>Search <input type=\"search\" name=\"q\" value=\"{E(f.Search)}\" placeholder=\"Title or path…\" autocomplete=\"off\" spellcheck=\"false\"></label>"
            + "<button type=\"submit\" class=\"primary\">Filter</button></form>";
        var csv = Url(path + "/csv", ("rule", f.Rule), ("status", f.Status), ("reason", f.Reason), ("q", f.Search));
        var body = $"<h1>Run {E(run.RunId)}</h1>"
            + RunSummaryLine(run) + facts
            + $"<p>{Counts(run.Counts, run.Meta.Snapshot, run.Meta.Full).Html}</p>"
            + Legend(reasons)
            + form
            + $"<p class=\"note\">{E(rows.Count)} of {E(total)} rows. <a href=\"{E(csv)}\">Download CSV</a>"
            + (f.Any ? " " + Link(path, "Clear filters").Html : "") + "</p>"
            + Table(RunHeaders, rows.Select(RunRow), total == 0 ? "This run has no rows." : "No rows match the filters.", "Run rows");
        return Layout("Run " + run.RunId, body, NavPage.Runs);
    }

    /// <summary>A dropdown; a current value that is not among the options is added so the form echoes it.</summary>
    private static string Select(string name, string label, IEnumerable<(string Value, string Text)> options, string current)
    {
        var all = options.ToList();
        if (current.Length > 0 && !all.Exists(o => o.Value == current))
            all.Add((current, current));
        return $"<label>{E(label)} <select name=\"{E(name)}\"><option value=\"\">any</option>"
            + string.Concat(all.Select(o => $"<option value=\"{E(o.Value)}\"{(o.Value == current ? " selected" : "")}>{E(o.Text)}</option>"))
            + "</select></label>";
    }

    // ---- reported ------------------------------------------------------------------------------------------------

    /// <param name="previous">The full run before <paramref name="latest"/> of the same mode, which the change is against.</param>
    public static string Reported(RunSummary? latest, RunSummary? previous, IReadOnlyList<ReasonCount> counts)
    {
        const string meaning = "<p>Reported means: needs your attention. Nothing was changed for these items.</p>";
        if (latest is null)
            return Layout("Reported", "<h1>Reported items</h1>" + meaning + "<p class=\"note\">No complete run report yet.</p>", NavPage.Reported, isSectionPage: true);
        var mode = latest.Meta.Mode == RunModes.Apply ? "apply run" : "dry run";
        var intro = $"<p class=\"note\">From the latest full run, {RunLink(latest.RunId).Html} ({E(mode)}). "
            + (previous is null
                ? $"There is no earlier full {E(mode)} to compare with."
                : $"Change is against the previous full {E(mode)}, {RunLink(previous.RunId).Html}.")
            + "</p>";
        var rows = counts.Select(c => new[]
        {
            c.Rule,
            ReasonLink(latest.RunId, c),
            Markup.Text(c.Count),
            c.Change is { } d ? (d > 0 ? "+" : "") + d.ToString(CultureInfo.InvariantCulture) : "n/a",
            Markup.Text(string.Join(", ", (c.Users ?? []).Select(UserName))),
        });
        var body = "<h1>Reported items</h1>" + meaning + intro
            + Legend(counts.Select(c => c.Reason))
            + Table(["Rule", "Reason", "Items", "Change", "Users"], rows, "Nothing reported.", "Reported items");
        return Layout("Reported", body, NavPage.Reported, isSectionPage: true);
    }

    /// <summary>
    /// The reason with a link to its rows. Films that Shoko does not know are expected and can be many, so what that
    /// means stands beside them and not only in the folded legend.
    /// </summary>
    private static Markup ReasonLink(string runId, ReasonCount c)
    {
        var href = Url("/pxar/runs/" + runId, ("status", Domain.Status.Reported.Value()), ("rule", c.Rule), ("reason", c.Reason));
        return PxarLabels.ForReason(c.Reason) is { } label
            ? Link(href, label.Name) + Raw($" <small>{E(c.Reason)}</small>")
                + (c.Reason == Reasons.FilmNotInShoko ? Raw("<br>") + Span("note", label.Description) : Raw(""))
            : Link(href, c.Reason);
    }

    // ---- ledger --------------------------------------------------------------------------------------------------

    /// <param name="userName">The name of the mapped user a row belongs to; not asked for an owner row.</param>
    public static string Ledger(IReadOnlyList<LedgerRow> rows, Paging paging, Func<LedgerRow, string> userName)
    {
        var table = Table(
            [
                "Entry", "Run", "Recorded (UTC)", "Rule", "User", "Action", "Result", "Plex item", "Shoko file", "AniDB file",
                "Watch date written (UTC)", "Detail", "Attempts", "Before", "After",
            ],
            rows.Select(r => new[]
            {
                Markup.Text(r.Id),
                ReportReader.IsValidRunId(r.RunId) ? RunLink(r.RunId) : r.RunId,
                r.CreatedAt.Length > 0 ? Time(r.CreatedAt) : "",
                r.Rule,
                r.PlexAccountId is null ? SyncUser.OwnerName : userName(r),
                PxarLabels.ForKind(r.Kind),
                Labelled(PxarLabels.ForStatus(r.Status), r.Status),
                r.RatingKey,
                Markup.Text(r.FileId),
                Markup.Text(r.Fid),
                r.When.Length > 0 ? Time(r.When) : "",
                Labelled(PxarLabels.ForReason(r.Detail), r.Detail),
                Markup.Text(r.Attempts),
                Raw($"<pre>{E(r.Before)}</pre>"),
                Raw($"<pre>{E(r.After)}</pre>"),
            }),
            "The ledger is empty.",
            "Ledger rows");
        string PageUrl(int page) => Url(
            "/pxar/ledger",
            ("page", page.ToString(CultureInfo.InvariantCulture)),
            ("pageSize", paging.PageSize.ToString(CultureInfo.InvariantCulture)));
        var pager = "<p>"
            + (paging.Page > 1 ? Link(PageUrl(paging.Page - 1), "Newer").Html + " " : "")
            + $"Page {E(paging.Page)} of {E(paging.Last)} ({E(paging.Total)} rows)"
            + (paging.Page < paging.Last ? " " + Link(PageUrl(paging.Page + 1), "Older").Html : "")
            + "</p>";
        var intro = "<p class=\"note\">Every change this plugin made or tried, newest first. "
            + "It is what keeps a change from being made twice.</p>";
        return Layout("Ledger", "<h1>Ledger</h1>" + intro + pager + table, NavPage.Ledger, isSectionPage: true);
    }
}
