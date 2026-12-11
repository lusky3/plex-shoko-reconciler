using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Header <c>X-Test-Auth</c>: <c>admin</c> is a Shoko admin, any other value an authenticated non-admin; absent is anonymous.</summary>
internal sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Header = "X-Test-Auth";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var who))
            return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new(ClaimTypes.Name, who.ToString()) };
        if (who == "admin")
            claims.Add(new Claim(ClaimTypes.Role, "Admin"));
        var identity = new ClaimsIdentity(claims, "Test");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
    }
}

/// <summary>plex.tv double for the route tests: PIN 99 unless told otherwise, and a switch for each way plex.tv can answer.</summary>
internal sealed class FakePlexOAuth : IPlexOAuthClient
{
    /// <summary>Text no response may contain: the fake's failures carry it the way a real one could carry a token.</summary>
    public const string SecretInFailures = "secret-token";

    public string? PollToken { get; set; }

    /// <summary>The id of the next PIN that is started.</summary>
    public long NextPinId { get; set; } = 99;
    public bool Fail { get; set; }

    /// <summary>plex.tv answers 404 for the PIN.</summary>
    public bool PinGone { get; set; }
    public TimeSpan? ExpiresIn { get; set; }
    public List<string> StartedWith { get; } = [];
    public List<long> Polled { get; } = [];
    public List<(string Token, string ClientId)> ResourceCalls { get; } = [];
    public IReadOnlyList<PlexServer> Servers { get; set; } =
        [new PlexServer("Home", [new PlexServerConnection("http://plex:32400", true)])];

    public Task<PlexPin> StartPinAsync(string clientId, CancellationToken ct = default)
    {
        if (Fail)
            throw new PlexException("plex.tv POST failed " + SecretInFailures);
        StartedWith.Add(clientId);
        return Task.FromResult(new PlexPin(NextPinId, "CODE", PlexOAuthClient.BuildAuthUrl(clientId, "CODE")) { ExpiresIn = ExpiresIn });
    }

    public Task<string?> PollPinAsync(long pinId, string clientId, CancellationToken ct = default)
    {
        Polled.Add(pinId);
        if (PinGone)
            throw new PlexPinExpiredException("plex.tv GET api/v2/pins/99 failed with HTTP 404");
        return Fail ? throw new PlexException("plex.tv GET failed " + SecretInFailures) : Task.FromResult(PollToken);
    }

    public Task<IReadOnlyList<PlexServer>> GetResourcesAsync(string token, string clientId, CancellationToken ct = default)
    {
        ResourceCalls.Add((token, clientId));
        return Fail ? throw new PlexException("plex.tv GET failed " + SecretInFailures) : Task.FromResult(Servers);
    }

    /// <summary>plex.tv fails the sign-out alone; <see cref="Fail"/> fails it too.</summary>
    public bool SignOutFail { get; set; }

    /// <summary>Every token plex.tv was asked to sign out, with the client identifier that was sent.</summary>
    public List<(string Token, string ClientId)> SignOuts { get; } = [];

    public Task SignOutAsync(string token, string clientId, CancellationToken ct = default)
    {
        SignOuts.Add((token, clientId));
        // The failure quotes the token, the way a careless one could: no response and no log line may repeat it.
        return Fail || SignOutFail
            ? throw new PlexException("plex.tv DELETE failed " + SecretInFailures + " " + token)
            : Task.CompletedTask;
    }
}

/// <summary>The in-memory host every route test uses: test authentication, the Admin policy and routing.</summary>
internal static class PxarTestHost
{
    public static WebApplication Start(Action<IServiceCollection> services, Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        services(builder.Services);
        builder.Services.AddPxarAdminSessions();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", null);
        builder.Services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("Admin")));
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        map(app);
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }
}
