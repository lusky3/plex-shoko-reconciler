using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The server-rendered admin pages of SPEC section 8. No JavaScript: the Plex link flow is forms and links, and the
/// pages are served under a CSP that forbids scripts. Every route needs the Shoko Admin policy.
/// </summary>
public static partial class PxarUiEndpoints
{
    public const string ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'self'";
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 500;

    [GeneratedRegex(@"\A[A-Za-z0-9]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PinCodePattern();

    public static IEndpointRouteBuilder MapPxarUiEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var ui = routes.MapGroup("/pxar").RequireAuthorization(PxarEndpoints.AdminPolicy);
        ui.AddEndpointFilter(async (ctx, next) =>
        {
            var headers = ctx.HttpContext.Response.Headers;
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            return await next(ctx);
        });
        // POSTs come from a form inside the embedded iframe: refuse any that another site initiated.
        var post = ui.MapGroup("").AddEndpointFilter(async (ctx, next) =>
            IsSameOrigin(ctx.HttpContext.Request)
                ? await next(ctx)
                : Html(StatusCodes.Status403Forbidden, PxarHtmlRenderer.Message("Forbidden", "Cross-origin request refused.")));

        ui.MapGet("", StatusAsync);
        post.MapPost("/run", Run);
        ui.MapGet("/runs", Runs);
        ui.MapGet("/runs/{runId}", RunDetail);
        ui.MapGet("/runs/{runId}/csv", RunCsv);
        ui.MapGet("/reported", Reported);
        ui.MapGet("/ledger", Ledger);

        post.MapPost("/link/start", LinkStartAsync);
        ui.MapGet("/link/check", LinkCheckAsync);
        ui.MapGet("/link/servers", LinkServersAsync);
        post.MapPost("/link/server", LinkServerAsync);
        ui.MapGet("/link/sections", LinkSectionsAsync);
        post.MapPost("/link/sections", LinkSaveSectionsAsync);
        post.MapPost("/link/unlink", LinkUnlink);
        return routes;
    }

    /// <summary>True when the request carries no <c>Origin</c>/<c>Referer</c> or one whose host matches the request's.</summary>
    internal static bool IsSameOrigin(HttpRequest request)
    {
        foreach (var name in new[] { "Origin", "Referer" })
        {
            if (!request.Headers.TryGetValue(name, out var values) || values.Count == 0)
                continue;
            if (!Uri.TryCreate(values.ToString(), UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https"))
                return false;
            var host = request.Host;
            var same = string.Equals(uri.Host, host.Host, StringComparison.OrdinalIgnoreCase)
                && (host.Port is null ? uri.IsDefaultPort : uri.Port == host.Port);
            if (!same)
                return false;
        }
        return true;
    }

    private static IResult Html(int status, string html) =>
        Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);

    private static IResult Page(string html) => Html(StatusCodes.Status200OK, html);

    private static IResult NotFound(string what) =>
        Html(StatusCodes.Status404NotFound, PxarHtmlRenderer.Message("Not found", what + " not found."));

    private static IResult PlexUnavailable() =>
        Html(StatusCodes.Status502BadGateway, PxarHtmlRenderer.Message("Plex unavailable", "Plex could not be reached. Check the server and try again."));

    // ---- status --------------------------------------------------------------------------------------------

    private static async Task<IResult> StatusAsync(
        HttpContext ctx, IReconcileSettings settings, ReconcileWorker worker, IShokoSnapshotReader shoko)
    {
        var config = settings.Current;
        DateTimeOffset? fetchedAt = null;
        bool? fresh = null;
        string? error = null;
        try
        {
            var snapshot = await shoko.ReadAsync(ctx.RequestAborted);
            (fetchedAt, fresh) = (snapshot.FetchedAt, snapshot.Fresh);
        }
        catch (ShokoException)
        {
            error = "Shoko could not read the MyList";
        }
        var s = worker.Status;
        return Page(PxarHtmlRenderer.Status(new StatusView(
            !string.IsNullOrEmpty(config.PlexToken),
            config.PlexUrl,
            config.PlexSections,
            !string.IsNullOrEmpty(config.WebhookToken),
            fetchedAt,
            fresh,
            error,
            s.LoopRunning,
            s.RunStartedAt,
            s.NextPollAt,
            s.LastRunAt,
            s.LastStatus,
            s.LastRun?.RunId,
            s.LastRun?.Counts,
            config.PollMinutes)));
    }

    private static IResult Run(string? apply, ReconcileWorker worker)
    {
        if (!bool.TryParse(apply, out var applyRun))
            return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", "apply must be true or false."));
        worker.Enqueue(new TriggerRequest(null, applyRun, "web_ui"));
        return SeeOther("/pxar");
    }

    private static IResult SeeOther(string location) => new SeeOtherResult(location);

    private sealed class SeeOtherResult(string location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
            httpContext.Response.Headers.Location = location;
            return Task.CompletedTask;
        }
    }

    // ---- runs ----------------------------------------------------------------------------------------------

    private static IResult Runs(ReportReader reports) => Page(PxarHtmlRenderer.Runs(reports.Runs()));

    private static RunFilters FiltersOf(HttpRequest request) => new(
        request.Query["rule"].ToString(),
        request.Query["status"].ToString(),
        request.Query["reason"].ToString(),
        request.Query["q"].ToString());

    private static IResult RunDetail(string runId, HttpRequest request, ReportReader reports)
    {
        if (reports.Summary(runId) is not { } run || reports.Rows(runId) is not { } rows)
            return NotFound("Run");
        var filters = FiltersOf(request);
        return Page(PxarHtmlRenderer.RunDetail(run, rows.Where(filters.Matches).ToList(), rows.Count, filters));
    }

    private static IResult RunCsv(string runId, HttpRequest request, ReportReader reports)
    {
        if (reports.Summary(runId) is null || reports.Rows(runId) is not { } rows)
            return NotFound("Run");
        var filters = FiltersOf(request);
        var csv = ReportReader.ToCsv(rows.Where(filters.Matches));
        return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", runId + ".csv");
    }

    private static IResult Reported(ReportReader reports)
    {
        var full = reports.Runs().Where(r => r.ListsEverything).Take(2).ToList();
        var latest = full.FirstOrDefault();
        var previous = full.Count > 1 ? full[1] : null;
        return Page(PxarHtmlRenderer.Reported(latest, previous, latest is null ? [] : ReportReader.ReasonChanges(latest, previous)));
    }

    // ---- ledger --------------------------------------------------------------------------------------------

    private static IResult Ledger(HttpRequest request, LedgerStore ledger)
    {
        var size = int.TryParse(request.Query["pageSize"], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : DefaultPageSize;
        size = Math.Clamp(size, 1, MaxPageSize);
        var page = int.TryParse(request.Query["page"], NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 1;
        var total = ledger.Count();
        var last = (int)Math.Max(1, (total + size - 1) / size);
        page = Math.Clamp(page, 1, last);
        return Page(PxarHtmlRenderer.Ledger(ledger.Page((page - 1) * size, size), total, page, size));
    }

    // ---- Plex link flow ------------------------------------------------------------------------------------

    private static async Task<IResult> LinkStartAsync(IReconcileSettings settings, IPlexOAuthClient oauth, HttpContext ctx)
    {
        if (string.IsNullOrWhiteSpace(settings.Current.PlexClientIdentifier))
            settings.Update(c =>
            {
                if (string.IsNullOrWhiteSpace(c.PlexClientIdentifier))
                    c.PlexClientIdentifier = Guid.NewGuid().ToString("D");
            });
        try
        {
            return Page(PxarHtmlRenderer.LinkPending(await oauth.StartPinAsync(settings.Current.PlexClientIdentifier, ctx.RequestAborted)));
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }
    }

    private static async Task<IResult> LinkCheckAsync(
        string? pinId, string? code, IReconcileSettings settings, IPlexOAuthClient oauth, HttpContext ctx)
    {
        if (!long.TryParse(pinId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0
            || code is null || !PinCodePattern().IsMatch(code))
            return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", "pinId and code are required."));
        var clientId = settings.Current.PlexClientIdentifier;
        try
        {
            var token = await oauth.PollPinAsync(id, clientId, ctx.RequestAborted);
            if (token is null)
                return Page(PxarHtmlRenderer.LinkPending(
                    new PlexPin(id, code, PlexOAuthClient.BuildAuthUrl(clientId, code)),
                    "Not approved yet. Approve the link on plex.tv, then check again."));
            settings.Update(c => c.PlexToken = token);
            return SeeOther("/pxar/link/servers");
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }
    }

    private static async Task<IResult> LinkServersAsync(IReconcileSettings settings, IPlexOAuthClient oauth, HttpContext ctx)
    {
        var config = settings.Current;
        if (string.IsNullOrEmpty(config.PlexToken))
            return SeeOther("/pxar");
        try
        {
            return Page(PxarHtmlRenderer.Servers(await oauth.GetResourcesAsync(config.PlexToken, config.PlexClientIdentifier, ctx.RequestAborted)));
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }
    }

    private static async Task<IFormCollection?> TryReadFormAsync(HttpRequest request, CancellationToken ct)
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

    private static async Task<IResult> LinkServerAsync(IReconcileSettings settings, IPlexOAuthClient oauth, HttpContext ctx)
    {
        var config = settings.Current;
        if (string.IsNullOrEmpty(config.PlexToken))
            return SeeOther("/pxar");
        var form = await TryReadFormAsync(ctx.Request, ctx.RequestAborted);
        if (form is null)
            return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", "Form body required."));
        var uri = form["uri"].ToString();
        try
        {
            var servers = await oauth.GetResourcesAsync(config.PlexToken, config.PlexClientIdentifier, ctx.RequestAborted);
            if (!servers.Any(s => s.Connections.Any(c => c.Uri == uri)))
                return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", "Unknown server address."));
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }
        settings.Update(c => c.PlexUrl = uri);
        return SeeOther("/pxar/link/sections");
    }

    private static async Task<IResult> LinkSectionsAsync(IReconcileSettings settings, IPlexClient plex, HttpContext ctx)
    {
        if (string.IsNullOrEmpty(settings.Current.PlexToken) || string.IsNullOrEmpty(settings.Current.PlexUrl))
            return SeeOther("/pxar");
        try
        {
            return Page(PxarHtmlRenderer.Sections(await plex.GetSectionsAsync(ctx.RequestAborted), settings.Current.PlexSections));
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }
    }

    private static async Task<IResult> LinkSaveSectionsAsync(IReconcileSettings settings, IPlexClient plex, HttpContext ctx)
    {
        if (string.IsNullOrEmpty(settings.Current.PlexToken) || string.IsNullOrEmpty(settings.Current.PlexUrl))
            return SeeOther("/pxar");
        var form = await TryReadFormAsync(ctx.Request, ctx.RequestAborted);
        if (form is null)
            return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", "Form body required."));
        var picked = new List<int>();
        foreach (var raw in form["section"])
        {
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < PlexReconcilerConfig.MinSectionId)
                return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", "Section ids must be whole numbers of at least 1."));
            if (!picked.Contains(id))
                picked.Add(id);
        }
        try
        {
            var known = (await plex.GetSectionsAsync(ctx.RequestAborted)).Select(s => s.Key).ToHashSet();
            if (!picked.All(known.Contains))
                return Html(StatusCodes.Status400BadRequest, PxarHtmlRenderer.Message("Bad request", "Unknown library section."));
        }
        catch (PlexException)
        {
            return PlexUnavailable();
        }
        picked.Sort();
        settings.Update(c => c.PlexSections = picked);
        return SeeOther("/pxar");
    }

    private static IResult LinkUnlink(IReconcileSettings settings)
    {
        settings.Update(c => c.PlexToken = "");
        return SeeOther("/pxar");
    }
}
