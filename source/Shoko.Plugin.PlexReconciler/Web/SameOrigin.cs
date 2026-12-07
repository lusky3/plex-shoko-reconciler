using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// Cross-site request check for routes a browser reaches with the admin's Shoko session: state changes there must come
/// from Shoko's own pages, not from a page on another site.
/// </summary>
public static class SameOrigin
{
    /// <summary>
    /// False when the browser says another site started the request: <c>Sec-Fetch-Site: cross-site</c>, or an
    /// <c>Origin</c> or <c>Referer</c> that is not the request's own host and port. A request with none of these
    /// headers passes, so scripts and API clients keep working.
    /// </summary>
    public static bool IsSameOrigin(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site)
            && string.Equals(site.ToString().Trim(), "cross-site", StringComparison.OrdinalIgnoreCase))
            return false;
        return Names(request, "Origin") && Names(request, "Referer");
    }

    /// <summary>True when the header is absent or is an http(s) URL on the request's host and port.</summary>
    private static bool Names(HttpRequest request, string header)
    {
        if (!request.Headers.TryGetValue(header, out var values) || values.Count == 0)
            return true;
        if (!Uri.TryCreate(values.ToString(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;
        var host = request.Host;
        return string.Equals(uri.Host, host.Host, StringComparison.OrdinalIgnoreCase)
            && (host.Port is null ? uri.IsDefaultPort : uri.Port == host.Port);
    }

    /// <summary>
    /// Refuses requests that fail <see cref="IsSameOrigin"/> on every route of <paramref name="builder"/>, GETs
    /// included, answering with <paramref name="refused"/> (a 403 in the format the routes use).
    /// <para>
    /// The check compares host and port, not the scheme. Browsers send <c>Sec-Fetch-Site</c> only over HTTPS or to
    /// localhost, so on a plain-HTTP install a cross-site request without <c>Origin</c> and <c>Referer</c> (an
    /// image tag under a no-referrer policy) passes: no GET may change state. Behind a reverse proxy that rewrites
    /// <c>Host</c>, the browser's <c>Origin</c> no longer matches and every form post is refused.
    /// </para>
    /// </summary>
    public static TBuilder RequireSameOrigin<TBuilder>(this TBuilder builder, Func<IResult> refused)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(refused);
        return builder.AddEndpointFilter(async (ctx, next) =>
            IsSameOrigin(ctx.HttpContext.Request) ? await next(ctx) : refused());
    }
}
