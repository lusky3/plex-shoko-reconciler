using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// How the admin pages word a refusal (G-X2 of specs/audit-g-review-fixes.md). It is an authentication scheme that
/// only the page routes name, and it decides nothing: who the caller is still comes from Shoko's own scheme, and
/// whether the caller may pass is still the <see cref="PxarAdminSession.PolicyName"/> policy, checked by the
/// authorization middleware before any page handler. This code runs only after that check has refused the caller,
/// and it can only choose the refusal: the plugin's own answer for a browser, Shoko's own for everyone else. If it
/// throws, the request fails without an answer from a handler.
/// </summary>
internal sealed class PxarPageRefusal : IAuthenticationHandler
{
    public const string SchemeName = "PxarPage";

    private HttpContext? _http;

    private HttpContext Http => _http ?? throw new InvalidOperationException("The handler was not initialised.");

    public Task InitializeAsync(AuthenticationScheme scheme, HttpContext context)
    {
        _http = context;
        return Task.CompletedTask;
    }

    /// <summary>The caller Shoko's own scheme sees. Without such a scheme there is no caller.</summary>
    public async Task<AuthenticateResult> AuthenticateAsync()
    {
        try
        {
            return await Http.AuthenticateAsync();
        }
        catch (InvalidOperationException)
        {
            return AuthenticateResult.NoResult();
        }
    }

    public Task ChallengeAsync(AuthenticationProperties? properties) =>
        RefuseAsync(() => Http.ChallengeAsync(properties));

    public Task ForbidAsync(AuthenticationProperties? properties) =>
        RefuseAsync(() => Http.ForbidAsync(properties));

    private async Task RefuseAsync(Func<Task> asBefore)
    {
        if (PxarUiEndpoints.SignedOutAnswer(Http.Request) is not { } answer)
        {
            await asBefore();
            return;
        }
        PxarUiEndpoints.SetPageHeaders(Http.Response);
        await answer.ExecuteAsync(Http);
    }
}
