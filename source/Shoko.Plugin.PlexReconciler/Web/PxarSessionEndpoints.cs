using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The sign-in for the admin pages when Shoko's web UI shows them in an iframe (specs/embedded-admin-session.md). The
/// iframe loads <c>/pxar/session</c>; a small script there reads the API key the web UI keeps for the signed-in user
/// and sends it to <c>POST /pxar/session</c>, which checks it the way Shoko does for the trigger route and answers with
/// a short-lived cookie for <c>/pxar</c>. These routes are anonymous: they are how a caller gets in.
/// </summary>
public static class PxarSessionEndpoints
{
    public const string PagePath = "/pxar/session";
    public const string ScriptPath = "/pxar/session.js";

    /// <summary>
    /// Scripts only from this plugin, requests only back to it, and inline styles for the page's few rules. No inline
    /// script: the page holds no code of its own.
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

    /// <summary>The pages Shoko's sidebar opens, by the <c>to</c> key of their <c>/pxar/session</c> address.</summary>
    private static readonly Dictionary<string, string> Targets = new(StringComparer.Ordinal)
    {
        ["status"] = "/pxar",
        ["runs"] = "/pxar/runs",
        ["reported"] = "/pxar/reported",
        ["ledger"] = "/pxar/ledger",
        ["users"] = "/pxar/users",
    };

    /// <summary>Where <c>to</c> leads: an allow-list lookup, so nothing the caller sent ever reaches a redirect or the page.</summary>
    private static string NextPath(string? to) =>
        to is not null && Targets.TryGetValue(to, out var path) ? path : "/pxar";

    /// <summary>The <c>to</c> key of the Status page, where every path that is not a sidebar page leads.</summary>
    private const string StatusKey = "status";

    /// <summary>
    /// The sign-in address that leads back to the sidebar page <paramref name="requested"/> belongs to, or to the
    /// Status page. The answer is built from the allow-list alone: the path is only compared, never copied.
    /// </summary>
    internal static string SignInAddress(PathString requested)
    {
        var path = requested.Value ?? "";
        foreach (var (key, target) in Targets)
        {
            if (key != StatusKey
                && path.StartsWith(target, StringComparison.OrdinalIgnoreCase)
                && (path.Length == target.Length || path[target.Length] == '/'))
                return PagePath + "?to=" + key;
        }
        return PagePath + "?to=" + StatusKey;
    }

    private static string Page(string next) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">"
        + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
        + "<meta name=\"color-scheme\" content=\"dark\"><meta name=\"theme-color\" content=\"" + PxarStyle.PageColor + "\">"
        + "<title>Plex AniDB Reconciler</title><style>" + PxarStyle.SignIn + "</style></head>"
        + "<body data-next=\"" + next + "\"><p id=\"message\" role=\"status\" aria-live=\"polite\">Signing in with your Shoko session…</p>"
        + "<noscript><p>This page needs JavaScript to sign in with your Shoko session.</p></noscript>"
        + "<script src=\"" + ScriptPath + "\"></script></body></html>";

    // Reads the key from where Shoko's web UI keeps it: the tab's sessionStorage ("state", apiSession.apikey), else
    // localStorage ("apiSession", apikey) when the user chose to be remembered.
    private const string Script = """
        (function () {
          var message = document.getElementById('message');
          var next = document.body.dataset.next || '/pxar';
          function say(text) { if (message) { message.textContent = text; } }
          function stored(area, name) {
            try { return JSON.parse(window[area].getItem(name) || 'null'); } catch (e) { return null; }
          }
          function findKey() {
            var state = stored('sessionStorage', 'state');
            if (state && state.apiSession && state.apiSession.apikey) { return state.apiSession.apikey; }
            var session = stored('localStorage', 'apiSession');
            return session && session.apikey ? session.apikey : null;
          }
          var key = findKey();
          if (!key) {
            say('Could not find your Shoko sign-in in this browser tab. Open this page from Shoko while signed in.');
            return;
          }
          fetch('/pxar/session', { method: 'POST', headers: { apikey: key }, credentials: 'same-origin', cache: 'no-store' })
            .then(function (response) {
              if (response.status === 204) { location.replace(next); }
              else if (response.status === 403) { say('Your Shoko user is not an administrator.'); }
              else { say('Signing in failed (HTTP ' + response.status + ').'); }
            })
            .catch(function () { say('Could not reach Shoko.'); });
        })();
        """;

    public static IEndpointRouteBuilder MapPxarSessionEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        routes.MapGet(PagePath, ShowPage).AllowAnonymous().AddEndpointFilter(Headers);
        routes.MapGet(ScriptPath, () => Results.Text(Script, "text/javascript", System.Text.Encoding.UTF8))
            .AllowAnonymous().AddEndpointFilter(Headers);
        routes.MapPost(PagePath, StartAsync).AllowAnonymous().AddEndpointFilter(Headers);
        return routes;
    }

    private static ValueTask<object?> Headers(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var headers = ctx.HttpContext.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = PxarUiEndpoints.ReferrerPolicy;
        return next(ctx);
    }

    private static IResult ShowPage(HttpContext ctx)
    {
        var next = NextPath(ctx.Request.Query["to"].FirstOrDefault());
        if (!PxarAdminSession.HasSession(ctx))
            return Results.Content(Page(next), "text/html; charset=utf-8", System.Text.Encoding.UTF8);
        ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
        ctx.Response.Headers.Location = next;
        return Results.Empty;
    }

    /// <summary>
    /// Checks the caller's API key the way Shoko does (its scheme, then the Admin policy) and starts a session. A request
    /// another site started is refused first: the key travels in a header, but nothing here may be driven cross-site.
    /// </summary>
    private static async Task<IResult> StartAsync(HttpContext ctx, [FromServices] PxarSessions sessions)
    {
        if (!SameOrigin.IsSameOrigin(ctx.Request))
            return Refusal(StatusCodes.Status403Forbidden, "cross_origin", "cross-origin request refused");
        var caller = await PxarEndpoints.AdminApiKeyAsync(ctx, ctx.RequestServices.GetService<IAuthorizationService>());
        switch (caller)
        {
            case PxarEndpoints.ApiKeyCaller.Admin:
                ctx.Response.Cookies.Append(PxarAdminSession.CookieName, sessions.Create(), new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Strict,
                    Secure = ctx.Request.IsHttps || OriginIsHttps(ctx.Request),
                    Path = "/pxar",
                    MaxAge = PxarSessions.MaxAge,
                    IsEssential = true,
                });
                return Results.NoContent();
            case PxarEndpoints.ApiKeyCaller.NotAdmin:
                return Refusal(StatusCodes.Status403Forbidden, "forbidden", "forbidden");
            default:
                return Refusal(StatusCodes.Status401Unauthorized, "unauthorized", "unauthorized");
        }
    }

    /// <summary>
    /// Behind a proxy that ends TLS the request arrives over plain HTTP, and the browser's <c>Origin</c> is what
    /// shows that the page is https. The same-origin check has already matched its host and port.
    /// </summary>
    private static bool OriginIsHttps(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin) && origin.Scheme == Uri.UriSchemeHttps;

    private static IResult Refusal(int status, string code, string error) =>
        Results.Json(new { error, code }, statusCode: status);
}
