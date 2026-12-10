using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The <see cref="PolicyName"/> policy the admin routes require: Shoko's own Admin policy (an admin API key, as before),
/// or the session cookie that <see cref="PxarSessionEndpoints"/> hands to an admin. Because it is an authorization
/// policy, a caller with neither is still answered 401 and a signed-in non-admin 403 by Shoko's own pipeline,
/// except a browser on the page routes, which gets the plugin's own answer (see <see cref="PxarPageRefusal"/>).
/// </summary>
public static class PxarAdminSession
{
    public const string CookieName = "pxar_session";
    public const string PolicyName = "PxarAdmin";

    public static IServiceCollection AddPxarAdminSessions(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(sp => new PxarSessions(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddAuthorizationCore(options =>
            options.AddPolicy(PolicyName, policy => policy.AddRequirements(new AdminOrSessionRequirement())));
        services.AddSingleton<IAuthorizationHandler, AdminOrSessionHandler>();
        // A scheme of the plugin's own, named by the page routes alone. Shoko's schemes and defaults are untouched.
        services.Configure<AuthenticationOptions>(options =>
        {
            if (!options.SchemeMap.ContainsKey(PxarPageRefusal.SchemeName))
                options.AddScheme<PxarPageRefusal>(PxarPageRefusal.SchemeName, displayName: null);
        });
        return services;
    }

    /// <summary>True when the request carries a live admin session cookie.</summary>
    internal static bool HasSession(HttpContext http) =>
        http.RequestServices.GetService<PxarSessions>() is { } sessions
        && http.Request.Cookies.TryGetValue(CookieName, out var token)
        && sessions.IsValid(token);

    private sealed class AdminOrSessionRequirement : IAuthorizationRequirement;

    private sealed class AdminOrSessionHandler : AuthorizationHandler<AdminOrSessionRequirement>
    {
        protected override async Task HandleRequirementAsync(
            AuthorizationHandlerContext context, AdminOrSessionRequirement requirement)
        {
            // Endpoint routing passes the request as the resource. Without one there is nothing to look at.
            if (context.Resource is not HttpContext http)
                return;
            // Resolved here, not in the constructor: the authorization service itself depends on its handlers.
            var authorization = http.RequestServices.GetService<IAuthorizationService>();
            if (await PxarEndpoints.AdminApiKeyAsync(http, authorization) == PxarEndpoints.ApiKeyCaller.Admin
                || HasSession(http))
                context.Succeed(requirement);
        }
    }
}
