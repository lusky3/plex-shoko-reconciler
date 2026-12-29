using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Shoko shows the plugin page as a plain iframe and has no cookie sessions, so the browser sends no credentials with
/// it. The bootstrap at <c>/pxar/session</c> trades the web UI's API key for a session cookie (specs/embedded-admin-session.md).
/// </summary>
public sealed class PxarSessionTests : IAsyncDisposable
{
    private const string AdminStatusCsp = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'self'";

    private readonly RunnerHarness _h = new();
    private readonly TempDirectory _tmp = new();
    private readonly FakeTimeProvider _time = new(RunnerHarness.Now);
    private readonly ReconcileWorker _worker;
    private readonly LedgerStore _ledger;
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    public PxarSessionTests()
    {
        var settings = new FakeSettings(_h.Config, _h.Rules);
        _worker = new ReconcileWorker(_h.Runner, settings, NullLogger<ReconcileWorker>.Instance, _h.Plex);
        _worker.Update(s => s with { LoopRunning = true });
        _ledger = new LedgerStore(_tmp.File("ledger.sqlite"));
        var reports = new ReportWriter(_tmp.File("reports"));
        _app = PxarTestHost.Start(
            services =>
            {
                services.AddSingleton<TimeProvider>(_time);
                services.AddSingleton<IReconcileSettings>(settings);
                services.AddSingleton<IPlexOAuthClient>(new FakePlexOAuth());
                services.AddSingleton(Mock.Of<IPlexClient>());
                services.AddSingleton(Mock.Of<IPlexServerProbe>());
                services.AddSingleton<PlexLinkService>();
                services.AddSingleton(_worker);
                services.AddSingleton(_h.PositionSync);
                services.AddSingleton<PositionQueue>();
                services.AddSingleton<PositionLoop>();
                services.AddSingleton(_ledger);
                services.AddSingleton(reports);
                services.AddSingleton<ReportReader>();
            },
            app => app.MapPxarEndpoints().MapPxarUiEndpoints());
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _ledger.Dispose();
        _tmp.Dispose();
        _h.Dispose();
    }

    private Task<HttpResponseMessage> Send(
        HttpMethod method, string url, string? auth = null, string? cookie = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, url);
        if (auth is not null)
            request.Headers.Add(TestAuthHandler.Header, auth);
        if (cookie is not null)
            request.Headers.Add("Cookie", $"{PxarAdminSession.CookieName}={cookie}");
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        return _client.SendAsync(request);
    }

    private static string? CookieHeader(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(v => v.StartsWith(PxarAdminSession.CookieName + "=", StringComparison.Ordinal))
            : null;

    private static string CookieValue(string setCookie) =>
        setCookie[(PxarAdminSession.CookieName.Length + 1)..].Split(';')[0];

    private async Task<string> SignIn()
    {
        var response = await Send(HttpMethod.Post, "/pxar/session", auth: "admin");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return CookieValue(CookieHeader(response)!);
    }

    [Fact]
    public async Task TheBootstrapPageLoadsItsScriptAndAllowsNothingElse()
    {
        var response = await Send(HttpMethod.Get, "/pxar/session");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("<script src=\"/pxar/session.js\"></script>", body);
        Assert.DoesNotContain("<script>", body);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self'", csp);
        Assert.Contains("default-src 'none'", csp);
        Assert.DoesNotContain("unsafe-inline'", csp.Replace("style-src 'unsafe-inline'", ""));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task TheBootstrapPageUsesShokosDarkBackgroundSoTheIframeDoesNotFlashWhite()
    {
        var body = await (await Send(HttpMethod.Get, "/pxar/session")).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Contains("<meta name=\"color-scheme\" content=\"dark\">", body);
        Assert.Contains("<meta name=\"theme-color\" content=\"#282e38\">", body);
        Assert.Contains("background:var(--page)", body);
        Assert.Contains("role=\"status\" aria-live=\"polite\"", body);
    }

    [Fact]
    public async Task TheScriptReadsTheWebUisKeyAndPostsItAsAnApiKeyHeader()
    {
        var response = await Send(HttpMethod.Get, "/pxar/session.js");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("javascript", response.Content.Headers.ContentType?.MediaType);
        var script = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("sessionStorage", script);
        Assert.Contains("localStorage", script);
        Assert.Contains("apikey", script);
        Assert.Contains("/pxar/session", script);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Theory]
    [InlineData("status", "/pxar")]
    [InlineData("runs", "/pxar/runs")]
    [InlineData("reported", "/pxar/reported")]
    [InlineData("ledger", "/pxar/ledger")]
    [InlineData("users", "/pxar/users")]
    public async Task Session_RedirectsToTheNamedPage(string to, string target)
    {
        var cookie = await SignIn();
        var response = await Send(HttpMethod.Get, "/pxar/session?to=" + to, cookie: cookie);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(target, response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("https%3A%2F%2Fevil.example")]
    [InlineData("%2F%2Fevil.example")]
    [InlineData("..%2Fx")]
    [InlineData("")]
    [InlineData("nope")]
    public async Task Session_IgnoresUnknownAndAbsoluteTo(string to)
    {
        var cookie = await SignIn();
        var response = await Send(HttpMethod.Get, "/pxar/session?to=" + to, cookie: cookie);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/pxar", response.Headers.Location?.OriginalString);

        var shell = await (await Send(HttpMethod.Get, "/pxar/session?to=" + to)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("data-next=\"/pxar\"", shell);
        Assert.DoesNotContain("evil", shell);
    }

    [Fact]
    public async Task SessionScript_KeepsTo()
    {
        var shell = await (await Send(HttpMethod.Get, "/pxar/session?to=ledger")).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("data-next=\"/pxar/ledger\"", shell);
        Assert.DoesNotContain("<script>", shell);

        var script = await (await Send(HttpMethod.Get, "/pxar/session.js")).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("dataset.next", script);
        Assert.Contains("location.replace(next)", script);
        Assert.DoesNotContain("location.replace('/pxar')", script);
    }

    [Fact]
    public async Task AnAdminCallerGetsAHardenedSessionCookie()
    {
        var response = await Send(HttpMethod.Post, "/pxar/session", auth: "admin");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = CookieHeader(response);
        Assert.NotNull(cookie);
        var attributes = cookie!.Split(';').Select(a => a.Trim().ToLowerInvariant()).ToList();
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=strict", attributes);
        Assert.Contains("path=/pxar", attributes);
        Assert.True(CookieValue(cookie).Length >= 43);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    // Behind a proxy that ends TLS the request arrives over http, and only the browser's Origin shows the page is https.
    [Theory]
    [InlineData("http://localhost/pxar/session", null, false)]
    [InlineData("http://localhost/pxar/session", "http://localhost", false)]
    [InlineData("http://localhost/pxar/session", "https://localhost", true)]
    [InlineData("http://localhost/pxar/session", "HTTPS://LOCALHOST", true)]
    [InlineData("https://localhost/pxar/session", null, true)]
    [InlineData("https://localhost/pxar/session", "https://localhost", true)]
    public async Task TheSessionCookieIsSecureWhenTheRequestOrItsOriginIsHttps(string url, string? origin, bool secure)
    {
        var response = origin is null
            ? await Send(HttpMethod.Post, url, auth: "admin")
            : await Send(HttpMethod.Post, url, auth: "admin", headers: ("Origin", origin));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var attributes = CookieHeader(response)!.Split(';').Select(a => a.Trim().ToLowerInvariant()).ToList();
        Assert.Equal(secure, attributes.Contains("secure"));
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("apikey", HttpStatusCode.Forbidden)]
    public async Task OnlyAnAdminCanStartASession(string? auth, HttpStatusCode expected)
    {
        var response = await Send(HttpMethod.Post, "/pxar/session", auth: auth);

        Assert.Equal(expected, response.StatusCode);
        Assert.Null(CookieHeader(response));
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Origin", "https://evil.example")]
    public async Task ACrossSiteRequestCannotStartASession(string header, string value)
    {
        var response = await Send(HttpMethod.Post, "/pxar/session", auth: "admin", headers: (header, value));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(CookieHeader(response));
    }

    [Fact]
    public async Task TheCookieAloneOpensTheAdminPagesAndJsonRoutes()
    {
        var cookie = await SignIn();

        foreach (var url in new[] { "/pxar", "/pxar/runs", "/pxar/api/runs", "/pxar/auth/plex/poll?pinId=99" })
        {
            var response = await Send(HttpMethod.Get, url, cookie: cookie);
            Assert.True(HttpStatusCode.Unauthorized != response.StatusCode && HttpStatusCode.Forbidden != response.StatusCode,
                $"GET {url} answered {(int)response.StatusCode} to a valid session cookie");
        }

        var page = await Send(HttpMethod.Get, "/pxar", cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(AdminStatusCsp, page.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task ABootstrapPageRequestWithAValidCookieGoesStraightToTheAdminPage()
    {
        var cookie = await SignIn();

        var response = await Send(HttpMethod.Get, "/pxar/session", cookie: cookie);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/pxar", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task ACookieAuthenticatedStateChangeStillRefusesACrossSiteRequest()
    {
        var cookie = await SignIn();

        var response = await Send(HttpMethod.Post, "/pxar/run", cookie: cookie, headers: ("Sec-Fetch-Site", "cross-site"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/pxar")]
    [InlineData("/pxar/api/runs")]
    public async Task AForgedCookieIsNoLogin(string url)
    {
        var response = await Send(HttpMethod.Get, url, cookie: "forged-" + new string('a', 40));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AnIdleCookieStopsWorking()
    {
        var cookie = await SignIn();
        _time.Advance(PxarSessions.IdleTimeout + TimeSpan.FromMinutes(1));

        var response = await Send(HttpMethod.Get, "/pxar", cookie: cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TheCookieDoesNotOpenTheTriggerRoute()
    {
        var cookie = await SignIn();

        var response = await Send(HttpMethod.Post, "/pxar/trigger", cookie: cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
