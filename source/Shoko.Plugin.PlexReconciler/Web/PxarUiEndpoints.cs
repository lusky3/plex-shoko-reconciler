using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config.Exceptions;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The server-rendered admin pages of SPEC section 8. Every action is a form or a link, and the pages are served under
/// a CSP that forbids scripts. Two exceptions: the sign-in page (<see cref="PxarSessionEndpoints"/>) and the answer
/// that shows a new webhook token, whose copy button runs one script allowed by its hash. Every route needs Shoko's
/// Admin policy or the admin session cookie (<see cref="PxarAdminSession"/>). A GET only reads; what changes state is
/// a POST that must come from Shoko's own origin.
/// </summary>
public static class PxarUiEndpoints
{
    /// <summary>
    /// <c>form-action</c> and <c>base-uri</c> are listed because <c>default-src</c> does not cover them. A
    /// <c>&lt;meta http-equiv="refresh"&gt;</c> is not subject to any of these directives.
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'self'";

    /// <summary>
    /// <see cref="ContentSecurityPolicy"/> plus the hash of <see cref="PxarHtmlRenderer.CopyScript"/>, for the one
    /// answer that shows a new webhook token. No other script can run there either.
    /// </summary>
    public static readonly string TokenAnswerContentSecurityPolicy =
        ContentSecurityPolicy + "; script-src " + PxarHtmlRenderer.CopyScriptSource;

    /// <summary>
    /// Keeps page addresses out of requests to other sites. Not <c>no-referrer</c>: with that policy a browser sends
    /// <c>Origin: null</c> on the page's own form posts, and the same-origin check would refuse them.
    /// </summary>
    public const string ReferrerPolicy = "same-origin";

    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 500;

    public static IEndpointRouteBuilder MapPxarUiEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        // The anonymous sign-in for the iframe, which carries no credentials (see PxarSessionEndpoints).
        routes.MapPxarSessionEndpoints();
        // The policy is the same as on the JSON routes and is checked by the authorization middleware. The scheme
        // only words the refusal for a browser (see PxarPageRefusal); it lets nobody in.
        var ui = routes.MapGroup("/pxar").RequireAuthorization(
            new AuthorizeAttribute(PxarAdminSession.PolicyName) { AuthenticationSchemes = PxarPageRefusal.SchemeName });
        ui.AddEndpointFilter(async (ctx, next) =>
        {
            SetPageHeaders(ctx.HttpContext.Response);
            return await next(ctx);
        });
        // POSTs come from a form inside the embedded iframe: refuse any that another site initiated.
        var post = ui.MapGroup("").RequireSameOrigin(CrossOriginRefused);

        ui.MapGet("", Status);
        ui.MapGet("/run/apply", ApplyConfirm);
        post.MapPost("/run", Run);
        ui.MapGet("/runs", Runs);
        ui.MapGet("/runs/{runId}", RunDetail);
        ui.MapGet("/runs/{runId}/csv", RunCsv);
        ui.MapGet("/reported", Reported);
        ui.MapGet("/ledger", Ledger);

        post.MapPost("/rules", SaveRulesAsync);

        ui.MapGet("/users", UsersPage.ShowAsync);
        post.MapPost("/users", UsersPage.SaveAsync);

        ui.MapGet("/webhook-token", WebhookTokenConfirm);
        post.MapPost("/webhook-token", GenerateWebhookToken);

        post.MapPost("/link/start", LinkStartAsync);
        ui.MapGet("/link/pending", LinkPending);
        post.MapPost("/link/check", LinkCheckAsync);
        ui.MapGet("/link/servers", LinkServersAsync);
        post.MapPost("/link/server", LinkServerAsync);
        ui.MapGet("/link/sections", LinkLibrariesAsync);
        post.MapPost("/link/sections", LinkSaveLibrariesAsync);
        ui.MapGet("/link/unlink", LinkUnlinkConfirm);
        post.MapPost("/link/unlink", LinkUnlinkAsync);
        return routes;
    }

    /// <summary>The headers every answer of the admin pages carries.</summary>
    internal static void SetPageHeaders(HttpResponse response)
    {
        var headers = response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = ReferrerPolicy;
    }

    private static IResult CrossOriginRefused() => Html(
        StatusCodes.Status403Forbidden,
        PxarHtmlRenderer.Message("Forbidden", "Cross-origin request refused.", NavPage.Status));

    /// <summary>
    /// The plugin's own answer to a page request the admin policy has refused, or <c>null</c> when the caller keeps
    /// Shoko's bare refusal. Only a caller whose <c>Accept</c> header names <c>text/html</c> gets one: a GET goes to
    /// the sign-in page, and a POST is told that nothing was saved. A cross-site POST gets the cross-site refusal
    /// first, as it would with a session. Nothing here depends on whether the caller ever had a session.
    /// </summary>
    internal static IResult? SignedOutAnswer(HttpRequest request)
    {
        if (!request.Headers.Accept.Any(value => value?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true))
            return null;
        if (HttpMethods.IsGet(request.Method))
            return SeeOther(PxarSessionEndpoints.SignInAddress(request.Path));
        if (!HttpMethods.IsPost(request.Method))
            return null;
        return SameOrigin.IsSameOrigin(request)
            ? Html(StatusCodes.Status401Unauthorized, PxarHtmlRenderer.SessionExpired())
            : CrossOriginRefused();
    }

    private static IResult Html(int status, string html) =>
        Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);

    internal static IResult Page(string html) => Html(StatusCodes.Status200OK, html);

    internal static IResult BadRequest(string message, NavPage section = NavPage.Status, params Markup[] actions) =>
        Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", message, section, actions));

    private static IResult NotFound(string what, NavPage section) =>
        Html(StatusCodes.Status404NotFound, PxarHtmlRenderer.Message("Not found", what + " not found.", section));

    private static IResult BadGateway(string html) => Html(StatusCodes.Status502BadGateway, html);

    internal static IResult SeeOther(string location) => new SeeOtherResult(location);

    private sealed class SeeOtherResult(string location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
            httpContext.Response.Headers.Location = location;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The answer to a settings save that threw: Shoko's reason when it refused the values, otherwise a page that
    /// points at the log, where the failure is written. <paramref name="what"/> names what was being saved, as in
    /// "the libraries". Nothing was saved in either case. The log names the failure by its type alone, as the JSON
    /// routes do: the text of a save failure may quote stored values.
    /// </summary>
    internal static IResult SaveFailed(Exception ex, string what, ILogger logger, params Markup[] actions)
    {
        if (ex is ConfigurationValidationException)
            return BadRequest($"Shoko refused {what}: {ex.Message}", NavPage.Status, actions);
        logger.LogError("Shoko could not save {What} ({Type})", what, ex.GetType().Name);
        return Html(
            StatusCodes.Status500InternalServerError,
            PxarHtmlRenderer.Message("Not saved", $"Shoko could not save {what}. See the Shoko log for details.", NavPage.Status, actions));
    }

    private static Markup RetryButton(string action, string label) => PxarHtmlRenderer.PostButton(action, label);

    private static Markup RetryLink(string href, string label) =>
        Markup.Trusted($"<a href=\"{Markup.Encode(href)}\">{Markup.Encode(label)}</a>");

    // ---- status and starting a run -------------------------------------------------------------------------

    // The values of "unlinked" on the Status page, one for each way an unlink can end at plex.tv.
    private const string UnlinkedSignedOut = "1";
    private const string UnlinkedNotSignedOut = "local";
    private const string UnlinkedNothingStored = "none";

    /// <summary>
    /// What the last form did, as a fixed sentence. Only known values of known parameters are mapped, so no text
    /// from the query string is ever shown.
    /// </summary>
    /// <param name="hasPairs">Whether other Plex accounts are paired, whose ids mean the chosen server's accounts.</param>
    internal static string? Notice(IQueryCollection query, bool hasPairs = false) =>
        query["queued"].ToString() switch
        {
            "dry" => "Dry run queued.",
            "apply" => "Apply run queued.",
            "already" => "An apply run is already waiting.",
            "already-dry" => "A dry run is already waiting.",
            "full" => "The queue is full. Try again shortly.",
            _ => query["unlinked"] == UnlinkedSignedOut ? "The Plex token and server address were removed, and the token was signed out at plex.tv. Library choices are kept for linking again."
                : query["unlinked"] == UnlinkedNotSignedOut ? "The Plex token and server address were removed here, but the token could not be signed out at plex.tv. "
                    + $"To stop it working, remove the \"{PlexOAuthClient.Product}\" device under authorised devices in your Plex account. Library choices are kept for linking again."
                : query["unlinked"] == UnlinkedNothingStored ? "No Plex token was stored. The server address was removed. Library choices are kept for linking again."
                : query["saved"] == "libraries" ? "Libraries saved."
                    // The libraries are saved last after choosing a server, and nothing here knows whether one was chosen.
                    + (hasPairs ? " If you chose another server, check the user pairs: another server may use different account ids." : "")
                : query["saved"] == "rules" ? "Rules saved."
                : query["saved"] == "users" ? "Users saved. The first apply run also saves the past plays of a newly paired account, so do a dry run first."
                : null,
        };

    /// <summary>The worker's last attempt; after a restart, when it has none, the newest report on disk.</summary>
    private static LastRunView LastRun(WorkerStatus s, ReportReader reports)
    {
        if (s.LastRunAt is not null || s.LastStatus is not null)
            return new LastRunView(s.LastRunAt, s.LastStatus, s.LastRun?.RunId, s.LastRun?.Counts, s.LastRun?.Snapshot.Value(), FromHistory: false);
        if (reports.Runs().FirstOrDefault() is not { } newest)
            return LastRunView.Never;
        // In the order of ReconcileWorker.Classify; a report does not record that ledger rows were unreadable.
        var status = newest.Meta.Snapshot == SnapshotState.Unavailable.Value() ? WorkerStatus.SnapshotUnavailable
            : newest.Meta.NoLibraryRead ? WorkerStatus.NoLibraryRead
            : newest.Counts.GetValueOrDefault(Domain.Status.Failed.Value()) > 0 ? WorkerStatus.Failed
            : WorkerStatus.Ok;
        return new LastRunView(PxarHtmlRenderer.RunStarted(newest.RunId), status, newest.RunId, newest.Counts, newest.Meta.Snapshot, FromHistory: true);
    }

    /// <summary>
    /// The paired accounts the run shown as the last one left out. A report read from disk names them by their rows.
    /// </summary>
    private static List<(string Name, string Reason)> LeftOutUsers(WorkerStatus s, LastRunView last, ReportReader reports)
    {
        if (!last.FromHistory)
            return [.. (s.LastRun?.LeftOutUsers ?? []).Select(left => (SyncUser.Label(left.User.PlexAccountId, left.User.Name), left.Reason))];
        var users = last.RunId is { } runId ? reports.Summary(runId)?.ReasonUsers : null;
        return
        [
            .. from reason in new[] { Reasons.UserMappingInvalid, Reasons.UserReadFailed }
               from name in users?.GetValueOrDefault((Rule.R4.ToString(), reason)) ?? []
               select (name, reason),
        ];
    }

    /// <summary>With the setting off the ledger is not read, and an unreadable one is left to the other pages to report.</summary>
    private static PositionsView Positions(HttpRequest request, PlexReconcilerConfig config, ReconcileRules rules)
    {
        if (!config.SyncResumePositions)
            return PositionsView.Off;
        var names = AccountNames(rules);
        var copies = request.HttpContext.RequestServices.GetRequiredService<PairedCopies>().Latest(config.PlexUrl ?? "");
        return OwnerPositions(request, config) with
        {
            PairedUsers = UsersPage.Stored(rules).Count,
            WebhookTokenSet = TokenGuard.IsSet(config.WebhookToken),
            Paired = [.. copies.Select(copy => (copy, SyncUser.Label(copy.PlexAccountId, names.GetValueOrDefault(copy.PlexAccountId))))],
        };
    }

    private static PositionsView OwnerPositions(HttpRequest request, PlexReconcilerConfig config)
    {
        var store = request.HttpContext.RequestServices.GetRequiredService<PositionStore>();
        try
        {
            // What is stored belongs to the configured server and the owner's user, as for a run. Without a user there is none.
            if (request.HttpContext.RequestServices.GetRequiredService<IShokoUserReader>().ListUsers().OwnerId is not { } owner)
                return new PositionsView(true, [], 0, null);
            var scope = new PositionScope(config.PlexUrl ?? "", owner);
            return new PositionsView(true, store.Latest(scope, PositionsPanel.Rows), store.Conflicts(scope), null);
        }
        catch (ShokoException)
        {
            return new PositionsView(true, [], 0, "Shoko's users could not be read, so it is not known whose positions to show.");
        }
        catch (LedgerUnavailableException ex)
        {
            return new PositionsView(true, [], 0, $"The ledger file could not be opened ({ex.Cause}). Shoko's log has the details.");
        }
    }

    private static IResult Status(
        HttpRequest request, [FromServices] IReconcileSettings settings, [FromServices] ReconcileWorker worker, [FromServices] ReportReader reports) =>
        Page(StatusPage(request, settings, worker, reports, rulesForm: null));

    /// <summary>
    /// The Status page. <paramref name="rulesForm"/> is the Rules panel to show instead of the stored rules, for the
    /// answer to a refused save: it keeps what the admin typed.
    /// </summary>
    private static string StatusPage(
        HttpRequest request, IReconcileSettings settings, ReconcileWorker worker, ReportReader reports, RulesView? rulesForm,
        string? notice = null, string? newWebhookToken = null)
    {
        var config = settings.Current;
        var rules = settings.Rules;
        var s = worker.Status;
        var last = LastRun(s, reports);
        var mapped = UsersPage.Stored(rules).Count;
        // The summaries are cached by the reader, so this is a directory listing plus cache hits.
        var runs = reports.Runs();
        return PxarHtmlRenderer.Status(new StatusView
        {
            Notice = notice ?? Notice(request.Query, hasPairs: mapped > 0),
            Positions = Positions(request, config, rules),
            Rules = rulesForm ?? new RulesView(
                rules.R2bPolicy.ToString(), [.. (rules.PathMap ?? []).Select(e => new PathMapRow(e.PlexPrefix ?? "", e.ShokoPrefix ?? ""))]),
            PlexTokenStored = !string.IsNullOrEmpty(config.PlexToken),
            PlexUrl = config.PlexUrl ?? "",
            PlexLibraries = rules.PlexSections ?? [],
            WebhookTokenSet = TokenGuard.IsSet(config.WebhookToken),
            NewWebhookToken = newWebhookToken,
            PathMapEntries = rules.PathMap?.Count ?? 0,
            ShokoUserId = config.ShokoUserId,
            MappedUsers = mapped,
            LeftOutUsers = LeftOutUsers(s, last, reports),
            LibraryNotes = PxarViews.LibraryNotes(runs, rules, config.PlexUrl),
            BaseUrl = request.Scheme + "://" + request.Host.Value,
            LoopRunning = s.LoopRunning,
            RunStartedAt = s.RunStartedAt,
            ActiveApply = s.ActiveApply,
            ActiveSource = s.ActiveSource,
            QueuedRequests = s.QueuedRequests,
            NextPollAt = s.NextPollAt,
            ConfiguredPollMinutes = Math.Clamp(config.PollMinutes, 0, PlexReconcilerConfig.MaxPollMinutes),
            EffectivePollMinutes = s.EffectivePollMinutes,
            Last = last,
            LastError = s.LastError,
            // A problem read from the run history has no error text to explain.
            Problem = last.FromHistory ? RunProblem.None : RunProblem.From(s.LastStatus, s.LastError, s.LastPlexFailure),
            MissingSettings = ReconcileWorker.MissingSettings(config, rules),
            PlayTiming = PxarViews.PlayTiming(
                runs, request.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow()),
        });
    }

    private const string NewTokenNotice = "New webhook token saved. Copy it now; it won't be shown again. Reloading this page generates another one.";

    private static IResult WebhookTokenConfirm() => Page(PxarHtmlRenderer.WebhookTokenConfirm());

    /// <summary>
    /// Saves a new webhook token and answers with the Status page showing it. The answer is a plain 200, never a
    /// redirect, so the token is in no address; it is in no log line either, and the old token stays if the save fails.
    /// </summary>
    private static IResult GenerateWebhookToken(
        HttpRequest request, [FromServices] IReconcileSettings settings, [FromServices] ReconcileWorker worker,
        [FromServices] ReportReader reports, [FromServices] ILogger<ReconcileWorker> logger)
    {
        var token = PlexReconcilerConfig.NewWebhookToken();
        try
        {
            settings.Update(c => c.WebhookToken = token);
        }
        catch (ConfigurationValidationException ex)
        {
            return BadRequest("Shoko refused the webhook token: " + ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The webhook token could not be saved");
            return Html(
                StatusCodes.Status500InternalServerError,
                PxarHtmlRenderer.Message("Webhook token not saved", "The webhook token could not be saved. See the Shoko log for details.", NavPage.Status));
        }

        try
        {
            var page = Page(StatusPage(request, settings, worker, reports, rulesForm: null, NewTokenNotice, token));
            // The only /pxar answer with a script: the copy button, allowed by its hash and nothing else.
            request.HttpContext.Response.Headers.ContentSecurityPolicy = TokenAnswerContentSecurityPolicy;
            return page;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The token is saved but the page around it cannot be drawn: show the token alone rather than lose it.
            logger.LogError(ex, "The status page could not be drawn for the webhook token answer");
            return Page(PxarHtmlRenderer.WebhookTokenOnly(token, NewTokenNotice));
        }
    }

    private const string RulesSaved = "saved=rules";
    private const string PlexPrefixField = "plex_prefix";
    private const string ShokoPrefixField = "shoko_prefix";

    /// <summary>
    /// The form of the Rules panel as the rules it stands for, or why it cannot be saved. Rows are paired by the index
    /// in their field names (<c>plex_prefix[3]</c>, <c>shoko_prefix[3]</c>) and kept in that order; prefixes are
    /// trimmed. A row with both prefixes empty is dropped, a row with one is kept (a run ignores it). Two rows with
    /// both prefixes and the same Plex prefix are refused: the prefix is the row's key and the second would never
    /// apply. Rows with one prefix are left out of that check, since a run ignores them.
    /// </summary>
    internal static (R2bPolicy? Policy, List<PathMapRow> Rows, string? Error) ParseRules(IFormCollection form)
    {
        var plexByRow = new SortedDictionary<int, string>();
        var shokoByRow = new Dictionary<int, string>();
        foreach (var key in form.Keys)
        {
            var value = form[key].ToString().Trim();
            if (IndexOf(key, PlexPrefixField) is { } plexRow)
                plexByRow[plexRow] = value;
            else if (IndexOf(key, ShokoPrefixField) is { } shokoRow)
                shokoByRow[shokoRow] = value;
        }

        var rows = plexByRow.Keys.Union(shokoByRow.Keys).Order()
            .Select(i => new PathMapRow(plexByRow.GetValueOrDefault(i, ""), shokoByRow.GetValueOrDefault(i, "")))
            .Where(r => r.Plex.Length > 0 || r.Shoko.Length > 0)
            .ToList();
        var raw = form["r2b"].ToString();
        R2bPolicy? policy = Enum.GetNames<R2bPolicy>().Contains(raw, StringComparer.Ordinal) ? Enum.Parse<R2bPolicy>(raw) : null;
        var error = policy is null ? "Re-watch rule must be Record or Ignore."
            // Compared as the path matcher compares them. A row with one prefix is skipped: the matcher ignores it.
            : rows.Where(r => r.Plex.Length > 0 && r.Shoko.Length > 0)
                .GroupBy(r => PathMatcher.PrefixKey(r.Plex), StringComparer.Ordinal).Any(g => g.Count() > 1)
                ? "Each Plex prefix may appear only once."
            : null;
        return (policy, rows, error);
    }

    /// <summary>The row number in <c>name[3]</c>; <c>null</c> when the key is another field or has no valid number.</summary>
    private static int? IndexOf(string key, string name) =>
        key.Length > name.Length + 2 && key.StartsWith(name + "[", StringComparison.Ordinal) && key[^1] == ']'
        && int.TryParse(key.AsSpan(name.Length + 1, key.Length - name.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? index
            : null;

    private static async Task<IResult> SaveRulesAsync(
        HttpRequest request, [FromServices] IReconcileSettings settings, [FromServices] ReconcileWorker worker,
        [FromServices] ReportReader reports, [FromServices] ILogger<ReconcileWorker> logger, CancellationToken ct)
    {
        if (await TryReadFormAsync(request, ct) is not { } form)
            return BadRequest("Form body required.");
        var (policy, rows, error) = ParseRules(form);
        if (policy is not { } chosen || error is not null)
        {
            // Show the form again as it was sent, with the reason; an unknown rule selects neither option.
            var shown = new RulesView(form["r2b"].ToString(), rows, error);
            return Html(StatusCodes.Status400BadRequest, RulesAnswer(request, settings, worker, reports, shown, logger));
        }

        try
        {
            settings.UpdateRules(r =>
            {
                r.R2bPolicy = chosen;
                r.PathMap = [.. rows.Select(x => new PathMapEntry(x.Plex, x.Shoko))];
            });
        }
        catch (ConfigurationValidationException ex)
        {
            return Html(
                StatusCodes.Status400BadRequest,
                RulesAnswer(request, settings, worker, reports, new RulesView(chosen.ToString(), rows, "Shoko refused the rules: " + ex.Message), logger));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The rules could not be saved");
            return Html(
                StatusCodes.Status500InternalServerError,
                RulesAnswer(request, settings, worker, reports, new RulesView(chosen.ToString(), rows, "The rules could not be saved. See the Shoko log for details."), logger));
        }

        return SeeOther("/pxar?" + RulesSaved);
    }

    /// <summary>
    /// The Status page with <paramref name="shown"/> as its Rules panel. When the stored settings cannot be read,
    /// drawing it would throw again, so the answer is then the Rules panel alone and the problem by type only.
    /// </summary>
    private static string RulesAnswer(
        HttpRequest request, IReconcileSettings settings, ReconcileWorker worker, ReportReader reports, RulesView shown, ILogger logger)
    {
        try
        {
            return StatusPage(request, settings, worker, reports, shown);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The status page could not be drawn for the rules answer");
            return PxarHtmlRenderer.RulesOnly(shown, ReconcileWorker.SettingsUnreadable(ex.GetType().Name));
        }
    }

    private static IResult ApplyConfirm([FromServices] IReconcileSettings settings, [FromServices] ReportReader reports)
    {
        var config = settings.Current;
        var rules = settings.Rules;
        var dryRun = reports.Runs().FirstOrDefault(r => r.Meta.Full && r.Meta.Mode != RunModes.Apply);
        return Page(PxarHtmlRenderer.ApplyConfirm(new ApplyConfirmView
        {
            MaxWrites = config.MaxWrites,
            SyncResumePositions = config.SyncResumePositions,
            LatestDryRun = dryRun,
            CountsUnconfirmedFilms = dryRun is not null
                && PxarViews.LibraryNotes([dryRun], rules, config.PlexUrl).Contains(Reasons.LibraryNotConfirmed),
            MissingSettings = ReconcileWorker.MissingSettings(config, rules),
            PlexTokenStored = !string.IsNullOrEmpty(config.PlexToken),
            PlexServerChosen = !string.IsNullOrEmpty(config.PlexUrl),
        }));
    }

    private static IResult Run(string? apply, [FromServices] ReconcileWorker worker)
    {
        if (!bool.TryParse(apply, out var applyRun))
            return BadRequest("apply must be true or false.");
        var queued = worker.TryEnqueue(new TriggerRequest(null, applyRun, RunSources.WebUi)) switch
        {
            EnqueueOutcome.Queued => applyRun ? "apply" : "dry",
            EnqueueOutcome.Coalesced => applyRun ? "already" : "already-dry",
            _ => "full",
        };
        return SeeOther("/pxar?queued=" + queued);
    }

    // ---- runs ----------------------------------------------------------------------------------------------

    private static IResult Runs([FromServices] ReportReader reports) => Page(PxarHtmlRenderer.Runs(reports.Runs()));

    private static RunFilters FiltersOf(HttpRequest request) => new(
        request.Query["rule"].ToString(),
        request.Query["status"].ToString(),
        request.Query["reason"].ToString(),
        request.Query["q"].ToString());

    private static IResult RunDetail(string runId, HttpRequest request, [FromServices] ReportReader reports)
    {
        if (reports.Summary(runId) is not { } run || reports.Rows(runId) is not { } rows)
            return NotFound("Run", NavPage.Runs);
        var filters = FiltersOf(request);
        var reasons = rows.Select(r => r.Value("reason")).Where(r => r.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return Page(PxarHtmlRenderer.RunDetail(run, rows.Where(filters.Matches).ToList(), rows.Count, filters, reasons));
    }

    private static IResult RunCsv(string runId, HttpRequest request, [FromServices] ReportReader reports)
    {
        if (reports.Summary(runId) is null || reports.Rows(runId) is not { } rows)
            return NotFound("Run", NavPage.Runs);
        var filters = FiltersOf(request);
        var csv = ReportReader.ToCsv(rows.Where(filters.Matches));
        return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", runId + ".csv");
    }

    /// <summary>
    /// The latest full run against the full run before it of the same mode. A dry run and an apply run a minute
    /// apart list the same items, so comparing across modes would show no change almost every time.
    /// </summary>
    private static IResult Reported([FromServices] ReportReader reports)
    {
        var full = reports.Runs().Where(r => r.ListsEverything).ToList();
        var latest = full.FirstOrDefault();
        var previous = latest is null ? null : full.Skip(1).FirstOrDefault(r => r.Meta.Mode == latest.Meta.Mode);
        return Page(PxarHtmlRenderer.Reported(latest, previous, latest is null ? [] : ReportReader.ReasonChanges(latest, previous)));
    }

    // ---- ledger --------------------------------------------------------------------------------------------

    private static int QueryInt(HttpRequest request, string name, int fallback) =>
        int.TryParse(request.Query[name], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    /// <summary>The name each account is paired under now, by account id.</summary>
    private static Dictionary<long, string> AccountNames(ReconcileRules rules) =>
        // A file edited by hand can hold one account twice.
        UserMapping.ToUsers(UsersPage.Stored(rules))
            .DistinctBy(user => user.PlexAccountId)
            .ToDictionary(user => user.PlexAccountId, user => user.Name);

    /// <summary>
    /// The name each ledger row's account is paired under now, else its id. The settings are read once, and only
    /// when a row of a mapped user is shown; when they cannot be read the page still opens, with ids.
    /// </summary>
    private static Func<LedgerRow, string> UserNames(IReconcileSettings settings, ILogger logger)
    {
        var names = new Lazy<Dictionary<long, string>>(() =>
        {
            try
            {
                return AccountNames(settings.Rules);
            }
            catch (Exception ex)
            {
                logger.LogWarning("The Ledger page cannot name its users: the settings cannot be read ({Error})", ex.GetType().Name);
                return [];
            }
        });
        return row => SyncUser.Label(row.PlexAccountId!.Value, names.Value.GetValueOrDefault(row.PlexAccountId.Value));
    }

    private static IResult Ledger(
        HttpRequest request, [FromServices] LedgerStore ledger, [FromServices] IReconcileSettings settings,
        [FromServices] ILogger<ReconcileWorker> logger)
    {
        try
        {
            var paging = Paging.For(
                ledger.Count(), QueryInt(request, "page", 1), QueryInt(request, "pageSize", DefaultPageSize), MaxPageSize);
            return Page(PxarHtmlRenderer.Ledger(ledger.Page(paging.Offset, paging.PageSize), paging, UserNames(settings, logger)));
        }
        catch (LedgerUnavailableException ex)
        {
            return Html(StatusCodes.Status503ServiceUnavailable, PxarHtmlRenderer.LedgerUnavailable(ex.Cause));
        }
    }

    // ---- Plex link flow ------------------------------------------------------------------------------------

    private static async Task<IResult> LinkStartAsync([FromServices] PlexLinkService link, CancellationToken ct)
    {
        try
        {
            await link.StartAsync(ct);
            return SeeOther("/pxar/link/pending");
        }
        catch (PlexException)
        {
            return BadGateway(PxarHtmlRenderer.PlexTvUnavailable(RetryButton("/pxar/link/start", "Try again")));
        }
    }

    private static IResult LinkPending(HttpRequest request, [FromServices] PlexLinkService link, [FromServices] TimeProvider clock)
    {
        if (link.Pending is not { } pending)
            return link.IsLinked ? SeeOther("/pxar/link/servers") : Page(PxarHtmlRenderer.LinkExpired());
        var minutes = Math.Max(1, (int)Math.Ceiling((pending.ExpiresAt - clock.GetUtcNow()).TotalMinutes));
        var notice = request.Query["waiting"] == "1" ? "Not approved yet. Approve the link on plex.tv, then check again." : null;
        return Page(PxarHtmlRenderer.LinkPending(pending, minutes, notice));
    }

    /// <summary>Name of the hidden form field that carries the id of the PIN a pending page was rendered for.</summary>
    public const string PinField = "pin";

    /// <summary>
    /// Completes the PIN the form was rendered for, and only while it is the one this server is waiting on. The
    /// pending PIN can be replaced from another tab or by another admin; without the id a stale page would then
    /// complete a request its user never approved. The id comes from the form body alone and the code from nowhere,
    /// so a crafted link cannot name a PIN, and a PIN this server did not start is never asked about.
    /// </summary>
    private static async Task<IResult> LinkCheckAsync(
        HttpRequest request, [FromServices] PlexLinkService link, [FromServices] ILogger<ReconcileWorker> logger, CancellationToken ct)
    {
        var form = await TryReadFormAsync(request, ct);
        var named = long.TryParse(form?[PinField].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;
        if (!named)
            return NotThePendingRequest(link);
        try
        {
            return await link.CompleteAsync(id, ct) switch
            {
                PlexLinkState.Linked => SeeOther("/pxar/link/servers"),
                PlexLinkState.Pending => SeeOther("/pxar/link/pending?waiting=1"),
                PlexLinkState.Expired => Html(StatusCodes.Status410Gone, PxarHtmlRenderer.LinkExpired()),
                _ => NotThePendingRequest(link),
            };
        }
        catch (PlexException)
        {
            return BadGateway(PxarHtmlRenderer.PlexTvUnavailable(PxarHtmlRenderer.PostButton("/pxar/link/check", "Check again", (PinField, id))));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Past plex.tv, completing a link only saves the token. The request stays pending, so it can be checked again.
            return SaveFailed(
                ex, "the Plex token", logger,
                PxarHtmlRenderer.PostButton("/pxar/link/check", "Check again", (PinField, id)), RetryLink("/pxar", "Back to status"));
        }
    }

    /// <summary>The answer to a check that names no PIN, or another one than the pending one.</summary>
    private static IResult NotThePendingRequest(PlexLinkService link) =>
        link.Pending is not null ? Html(StatusCodes.Status409Conflict, PxarHtmlRenderer.LinkReplaced())
        : link.IsLinked ? SeeOther("/pxar/link/servers")
        : Html(StatusCodes.Status410Gone, PxarHtmlRenderer.LinkExpired());

    private static IResult PlexTvFailure(PlexException ex) => BadGateway(
        ex.Kind == PlexFailureKind.TokenRejected
            ? PxarHtmlRenderer.PlexTokenRejected()
            : PxarHtmlRenderer.PlexTvUnavailable(RetryLink("/pxar/link/servers", "Try again")));

    internal static IResult PlexServerFailure(PlexException ex, string plexUrl, params Markup[] back) => BadGateway(ex.Kind switch
    {
        PlexFailureKind.TokenRejected => PxarHtmlRenderer.PlexTokenRejected(back),
        PlexFailureKind.Redirect => PxarHtmlRenderer.PlexServerRedirects(plexUrl, back),
        _ => PxarHtmlRenderer.PlexServerUnreachable(plexUrl, back),
    });

    private static async Task<IResult> LinkServersAsync(
        [FromServices] IReconcileSettings settings, [FromServices] IPlexOAuthClient oauth, CancellationToken ct)
    {
        var config = settings.Current;
        if (string.IsNullOrEmpty(config.PlexToken))
            return SeeOther("/pxar");
        try
        {
            var servers = await oauth.GetResourcesAsync(config.PlexToken, config.PlexClientIdentifier, ct);
            return Page(PxarHtmlRenderer.Servers(servers, config.PlexUrl ?? ""));
        }
        catch (PlexException ex)
        {
            return PlexTvFailure(ex);
        }
    }

    internal static async Task<IFormCollection?> TryReadFormAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return null;
        try
        {
            return await request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or BadHttpRequestException or IOException)
        {
            return null;
        }
    }

    private static async Task<IResult> LinkServerAsync(
        HttpRequest request,
        [FromServices] IReconcileSettings settings,
        [FromServices] IPlexOAuthClient oauth,
        [FromServices] IPlexServerProbe probe,
        [FromServices] ILogger<ReconcileWorker> logger,
        CancellationToken ct)
    {
        var config = settings.Current;
        if (string.IsNullOrEmpty(config.PlexToken))
            return SeeOther("/pxar");
        if (await TryReadFormAsync(request, ct) is not { } form)
            return BadRequest("Form body required.");
        var uri = form["uri"].ToString();
        try
        {
            // Only an address plex.tv lists for this account may receive the account token.
            var servers = await oauth.GetResourcesAsync(config.PlexToken, config.PlexClientIdentifier, ct);
            var listed = servers.SelectMany(s => s.Connections).Where(c => c.Uri == uri).ToList();
            if (listed.Count == 0)
                return BadRequest("Unknown server address.", NavPage.Status, RetryLink("/pxar/link/servers", "Back to the server list"));
            // The list offers no button for such an address; a hand-made post gets the same answer.
            if (!listed.Any(c => c.CanBePicked))
                return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.AddressNotEncrypted(uri));
        }
        catch (PlexException ex)
        {
            return PlexTvFailure(ex);
        }
        try
        {
            await probe.ProbeAsync(uri, ct);
        }
        catch (PlexException ex)
        {
            return BadGateway(ex.Kind switch
            {
                PlexFailureKind.TokenRejected => PxarHtmlRenderer.PlexTokenRejected(),
                PlexFailureKind.Redirect => PxarHtmlRenderer.AddressRedirects(uri),
                _ => PxarHtmlRenderer.AddressNotReachable(uri),
            });
        }
        try
        {
            settings.Update(c => c.PlexUrl = uri);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SaveFailed(ex, "the Plex server address", logger);
        }
        return SeeOther("/pxar/link/sections");
    }

    /// <summary>Whether a token and a server address are stored.</summary>
    internal static bool CanAskPlexServer(PlexReconcilerConfig config) =>
        !string.IsNullOrEmpty(config.PlexToken) && !string.IsNullOrEmpty(config.PlexUrl);

    private static async Task<IResult> LinkLibrariesAsync(
        [FromServices] IReconcileSettings settings, [FromServices] IPlexClient plex, CancellationToken ct)
    {
        var config = settings.Current;
        if (!CanAskPlexServer(config))
            return SeeOther("/pxar");
        // Taken before Plex is asked: a save of this page counts for no other server.
        var server = config.PlexUrl;
        try
        {
            return Page(PxarHtmlRenderer.Libraries(await plex.GetSectionsAsync(ct), settings.Rules.PlexSections ?? [], server));
        }
        catch (PlexException ex)
        {
            return PlexServerFailure(ex, config.PlexUrl);
        }
    }

    /// <summary>
    /// The ticked library ids of the picker form, sorted and without repeats; or why the form cannot be saved.
    /// </summary>
    internal static (IReadOnlyList<int>? Ids, string? Error) ParseLibraryIds(IFormCollection form)
    {
        var picked = new SortedSet<int>();
        foreach (var raw in form["section"])
        {
            if (string.IsNullOrEmpty(raw))
                continue;
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < PlexReconcilerConfig.MinSectionId)
                return (null, "Library ids must be whole numbers of at least 1.");
            picked.Add(id);
        }
        // With no library a run scans nothing and still reports success.
        return picked.Count == 0 ? (null, "Select at least one library.") : ([.. picked], null);
    }

    private const string StaleLibraryPage =
        "This page was opened for another Plex server or an earlier version. Open the library list again.";

    private static async Task<IResult> LinkSaveLibrariesAsync(
        HttpRequest request, [FromServices] IReconcileSettings settings, [FromServices] IPlexClient plex,
        [FromServices] ILogger<ReconcileWorker> logger, CancellationToken ct)
    {
        var config = settings.Current;
        if (!CanAskPlexServer(config))
            return SeeOther("/pxar");
        // Taken before anything is awaited: the ids are confirmed for no other address, even when it changes meanwhile.
        var server = config.PlexUrl;
        if (await TryReadFormAsync(request, ct) is not { } form)
            return BadRequest("Form body required.");
        var back = RetryLink("/pxar/link/sections", "Back to the library list");
        // Another server uses the same ids for other libraries, which nobody ticked.
        if (!string.Equals(form["server"].ToString(), server, StringComparison.Ordinal))
            return BadRequest(StaleLibraryPage, NavPage.Status, back);
        var (picked, error) = ParseLibraryIds(form);
        if (picked is null)
            return BadRequest(error ?? "Select at least one library.", NavPage.Status, back);
        try
        {
            var saved = settings.Rules.PlexSections ?? [];
            var listed = await plex.GetSectionsAsync(ct);
            // The list may then be the new server's, so it says nothing about the ticked ids.
            if (!string.Equals(settings.Current.PlexUrl, server, StringComparison.Ordinal))
                return BadRequest(StaleLibraryPage, NavPage.Status, back);
            var known = listed.Where(s => PxarViews.IsOffered(s, saved)).Select(s => s.Key).ToHashSet();
            if (!picked.All(known.Contains))
                return BadRequest("Unknown library.", NavPage.Status, back);
        }
        catch (PlexException ex)
        {
            return PlexServerFailure(ex, config.PlexUrl);
        }
        try
        {
            // Saving the picker, which says so, is what confirms a movie library: a run writes for it from now on.
            settings.UpdateRules(r =>
            {
                r.PlexSections = [.. picked];
                r.ConfirmedSections = [.. picked];
                r.ConfirmedServer = server;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SaveFailed(ex, "the libraries", logger);
        }
        return SeeOther("/pxar?saved=libraries");
    }

    private static IResult LinkUnlinkConfirm([FromServices] PlexLinkService link) =>
        link.IsLinked ? Page(PxarHtmlRenderer.Unlink()) : SeeOther("/pxar");

    /// <summary>Removes the link, then says on the Status page whether the token was also signed out at plex.tv.</summary>
    private static async Task<IResult> LinkUnlinkAsync([FromServices] PlexLinkService link, [FromServices] ILogger<ReconcileWorker> logger)
    {
        PlexSignOut signOut;
        try
        {
            signOut = await link.UnlinkAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SaveFailed(ex, "the removal of the Plex link", logger);
        }
        return SeeOther("/pxar?unlinked=" + signOut switch
        {
            PlexSignOut.SignedOut => UnlinkedSignedOut,
            PlexSignOut.Failed => UnlinkedNotSignedOut,
            _ => UnlinkedNothingStored,
        });
    }
}
