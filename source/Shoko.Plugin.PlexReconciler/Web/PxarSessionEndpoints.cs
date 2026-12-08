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

    private static readonly string Page =
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">"
        + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
        + "<meta name=\"color-scheme\" content=\"dark\"><meta name=\"theme-color\" content=\"" + PxarStyle.PageColor + "\">"
        + "<title>Plex AniDB Reconciler</title><style>" + PxarStyle.SignIn + "</style></head>"
        + "<body><p id=\"message\" role=\"status\" aria-live=\"polite\">Signing in with your Shoko session…</p>"
        + "<noscript><p>This page needs JavaScript to sign in with your Shoko session.</p></noscript>"
        + "<script src=\"" + ScriptPath + "\"></script></body></html>";

    // Reads the key from where Shoko's web UI keeps it: the tab's sessionStorage ("state", apiSession.apikey), else
    // localStorage ("apiSession", apikey) when the user chose to be remembered.
    private const string Script = """
        (function () {
          var message = document.getElementById('message');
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
              if (response.status === 204) { location.replace('/pxar'); }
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
        if (!PxarAdminSession.HasSession(ctx))
            return Results.Content(Page, "text/html; charset=utf-8", System.Text.Encoding.UTF8);
        ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
        ctx.Response.Headers.Location = "/pxar";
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
                    Secure = ctx.Request.IsHttps,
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

    private static IResult Refusal(int status, string code, string error) =>
        Results.Json(new { error, code }, statusCode: status);
}
