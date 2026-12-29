using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// G-X2 of specs/audit-g-review-fixes.md: a browser without a valid admin session is sent to the sign-in page on a
/// GET and told that nothing was saved on a POST. Every other caller and route answers as before, and no protected
/// handler runs for a caller the <c>PxarAdmin</c> policy does not accept.
/// </summary>
public sealed class PxarExpiredSessionTests : IAsyncDisposable
{
    private const string BrowserAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
    private const string PageCsp = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'self'";
    private const string RunA = "20260101T000000Z-aaaaaa";
    private const string PlexSecret = "PLEX-SECRET-TOKEN-123";
    private const string WebhookSecret = "WEBHOOK-SECRET-456";

    private static readonly string[] SignInAddresses =
        ["/pxar/session?to=status", "/pxar/session?to=runs", "/pxar/session?to=reported", "/pxar/session?to=ledger", "/pxar/session?to=users"];

    /// <summary>Every form route of the admin pages, with the form a browser would send.</summary>
    private static readonly string[] PagePosts =
    [
        "/pxar/run?apply=true",
        "/pxar/rules",
        "/pxar/webhook-token",
        "/pxar/link/start",
        "/pxar/link/check",
        "/pxar/link/server",
        "/pxar/link/sections",
        "/pxar/link/unlink",
    ];

    /// <summary>Every page a GET opens.</summary>
    private static readonly string[] PageGets =
    [
        "/pxar",
        "/pxar/run/apply",
        "/pxar/runs",
        "/pxar/runs/" + RunA,
        "/pxar/runs/" + RunA + "/csv",
        "/pxar/reported",
        "/pxar/ledger",
        "/pxar/webhook-token",
        "/pxar/link/pending",
        "/pxar/link/servers",
        "/pxar/link/sections",
        "/pxar/link/unlink",
    ];

    /// <summary>An authorization service that always fails the way a broken one would.</summary>
    private sealed class BrokenAuthorization : IAuthorizationService
    {
        public int Calls { get; private set; }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
        {
            Calls++;
            throw new TimeoutException("the authorization service is broken");
        }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
        {
            Calls++;
            throw new TimeoutException("the authorization service is broken");
        }
    }

    private readonly RunnerHarness _h = new();
    private readonly TempDirectory _tmp = new();
    private readonly FakeTimeProvider _time = new(RunnerHarness.Now);
    private readonly FakePlexOAuth _oauth = new();
    private readonly ReconcileWorker _worker;
    private readonly LedgerStore _ledger;
    private readonly List<WebApplication> _apps = [];
    private readonly HttpClient _client;

    public PxarExpiredSessionTests()
    {
        _h.Config.PlexToken = PlexSecret;
        _h.Config.WebhookToken = WebhookSecret;
        _h.Config.PlexUrl = "http://plex:32400";
        _worker = new ReconcileWorker(_h.Runner, new FakeSettings(_h.Config, _h.Rules), NullLogger<ReconcileWorker>.Instance, _h.Plex);
        _worker.Update(s => s with { LoopRunning = true });
        _ledger = new LedgerStore(_tmp.File("ledger.sqlite"));
        _client = Host().GetTestClient();
    }

    /// <summary>The plugin's routes on a test host; <paramref name="authorization"/> replaces the authorization service.</summary>
    private WebApplication Host(IAuthorizationService? authorization = null)
    {
        var app = PxarTestHost.Start(
            services =>
            {
                if (authorization is not null)
                    services.AddSingleton(authorization);
                services.AddSingleton<TimeProvider>(_time);
                services.AddSingleton<IReconcileSettings>(new FakeSettings(_h.Config, _h.Rules));
                services.AddSingleton<IPlexOAuthClient>(_oauth);
                services.AddSingleton(Mock.Of<IPlexClient>(p =>
                    p.GetSectionsAsync(It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<PlexSection>>(new[] { new PlexSection(7, "Anime", "show") })));
                services.AddSingleton(Mock.Of<IPlexServerProbe>());
                services.AddSingleton<PlexLinkService>();
                services.AddSingleton(_worker);
                services.AddSingleton(_h.PositionSync);
                services.AddSingleton<PositionQueue>();
                services.AddSingleton<PositionLoop>();
                services.AddSingleton(_ledger);
                services.AddSingleton(new ReportWriter(_tmp.File("reports")));
                services.AddSingleton<ReportReader>();
            },
            app => app.MapPxarEndpoints().MapPxarUiEndpoints());
        _apps.Add(app);
        return app;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        foreach (var app in _apps)
            await app.DisposeAsync();
        _ledger.Dispose();
        _tmp.Dispose();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Request(
        HttpMethod method, string url, string? accept = BrowserAccept, string? auth = null, string? cookie = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, url);
        if (method == HttpMethod.Post)
        {
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["r2b"] = "Ignore",
                ["plex_prefix[0]"] = "/changed",
                ["shoko_prefix[0]"] = "/changed",
                ["pin"] = "99",
                ["uri"] = "http://plex:32400",
                ["section"] = "7",
            });
        }
        if (accept is not null)
            request.Headers.TryAddWithoutValidation("Accept", accept);
        if (auth is not null)
            request.Headers.Add(TestAuthHandler.Header, auth);
        if (cookie is not null)
            request.Headers.Add("Cookie", $"{PxarAdminSession.CookieName}={cookie}");
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private Task<HttpResponseMessage> Send(
        HttpMethod method, string url, string? accept = BrowserAccept, string? auth = null, string? cookie = null, params (string Name, string Value)[] headers) =>
        _client.SendAsync(Request(method, url, accept, auth, cookie, headers), Ct);

    /// <summary>A form post the way the admin pages send it: from Shoko's own origin.</summary>
    private Task<HttpResponseMessage> Post(string url, string? accept = BrowserAccept, string? auth = null, string? cookie = null) =>
        Send(HttpMethod.Post, url, accept, auth, cookie, ("Origin", "http://localhost"));

    private async Task<string> SignIn()
    {
        var response = await Send(HttpMethod.Post, "/pxar/session", accept: null, auth: "admin");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var setCookie = response.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(PxarAdminSession.CookieName + "=", StringComparison.Ordinal));
        return setCookie[(PxarAdminSession.CookieName.Length + 1)..].Split(';')[0];
    }

    /// <summary>Everything a page route could change, as one comparable value.</summary>
    private string State() => string.Join(
        '|',
        _h.Config.PlexToken, _h.Config.PlexUrl, _h.Config.WebhookToken, _h.Config.PlexClientIdentifier,
        _h.Rules.R2bPolicy, string.Join(',', _h.Rules.PathMap ?? []), string.Join(',', _h.Rules.PlexSections ?? []),
        _worker.Status.QueuedRequests, _oauth.StartedWith.Count, _oauth.Polled.Count, _oauth.ResourceCalls.Count);

    private static void AssertPageHeaders(HttpResponseMessage response)
    {
        Assert.Equal(PageCsp, response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("same-origin", response.Headers.GetValues("Referrer-Policy").Single());
    }

    private static async Task AssertBareRefusal(HttpResponseMessage response, HttpStatusCode expected, string what)
    {
        Assert.True(expected == response.StatusCode, $"{what}: {(int)response.StatusCode}");
        Assert.Null(response.Headers.Location);
        Assert.False(response.Headers.Contains("Content-Security-Policy"), what + " carries a CSP");
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
    }

    // ---- GET: to the sign-in page --------------------------------------------------------------------------

    [Theory]
    [InlineData("/pxar", "status")]
    [InlineData("/pxar/", "status")]
    [InlineData("/pxar/runs", "runs")]
    [InlineData("/pxar/RUNS", "runs")]
    [InlineData("/pxar/runs/" + RunA, "runs")]
    [InlineData("/pxar/runs/" + RunA + "/csv", "runs")]
    [InlineData("/pxar/reported", "reported")]
    [InlineData("/pxar/ledger", "ledger")]
    [InlineData("/pxar/ledger?page=2&pageSize=50", "ledger")]
    [InlineData("/pxar/users", "users")]
    [InlineData("/pxar/users?x=1", "users")]
    [InlineData("/pxar/run/apply", "status")]
    [InlineData("/pxar/webhook-token", "status")]
    [InlineData("/pxar/link/pending", "status")]
    [InlineData("/pxar/link/servers", "status")]
    [InlineData("/pxar/link/sections", "status")]
    [InlineData("/pxar/link/unlink", "status")]
    public async Task ABrowserWithoutASessionIsSentToTheSignInPageForThePageItAskedFor(string url, string to)
    {
        var response = await Send(HttpMethod.Get, url);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/pxar/session?to=" + to, response.Headers.Location?.OriginalString);
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
        AssertPageHeaders(response);
    }

    [Theory]
    [InlineData("/pxar/runs?to=https%3A%2F%2Fevil.example", "/pxar/session?to=runs")]
    [InlineData("/pxar?to=%2F%2Fevil.example&next=https://evil.example", "/pxar/session?to=status")]
    [InlineData("/pxar/runs/%0d%0aSet-Cookie:%20x=1", "/pxar/session?to=runs")]
    [InlineData("/pxar/runs/https:%2F%2Fevil.example/csv", "/pxar/session?to=runs")]
    [InlineData("/pxar/ledger?%0d%0aLocation:%20https://evil.example", "/pxar/session?to=ledger")]
    public async Task TheSignInAddressNeverCarriesAnythingTheCallerSent(string url, string location)
    {
        var response = await Send(HttpMethod.Get, url);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(location, response.Headers.Location?.OriginalString);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/pxar")]
    [InlineData("/pxar/")]
    [InlineData("/pxar/runsx")]
    [InlineData("/pxar/runs/../../evil")]
    [InlineData("//evil.example/pxar/runs")]
    [InlineData("/pxar/ledger/\r\nSet-Cookie: x=1")]
    [InlineData("/pxar/reported/https://evil.example")]
    [InlineData("/elsewhere/pxar/ledger")]
    public void TheSignInAddressIsAlwaysOneOfTheFourKnownOnes(string? path)
    {
        var address = PxarSessionEndpoints.SignInAddress(path is null ? default : new PathString(path));

        Assert.Contains(address, SignInAddresses);
    }

    [Theory]
    [InlineData("/pxar/runsx")]
    [InlineData("/elsewhere/pxar/ledger")]
    [InlineData("//evil.example/pxar/runs")]
    [InlineData("/pxar/link/servers")]
    public void APathThatIsNoSidebarPageLeadsToTheStatusPage(string path) =>
        Assert.Equal("/pxar/session?to=status", PxarSessionEndpoints.SignInAddress(new PathString(path)));

    [Fact]
    public async Task EveryPageGetAnswersABrowserWithoutASessionWithTheSignInRedirect()
    {
        foreach (var url in PageGets)
        {
            var response = await Send(HttpMethod.Get, url);
            Assert.True(HttpStatusCode.SeeOther == response.StatusCode, $"GET {url}: {(int)response.StatusCode}");
            Assert.Contains(response.Headers.Location?.OriginalString, SignInAddresses);
        }
    }

    // ---- POST: nothing was saved ---------------------------------------------------------------------------

    [Fact]
    public async Task AFormPostedWithoutASessionGetsTheExpiredPageAndChangesNothing()
    {
        var before = State();

        foreach (var url in PagePosts)
        {
            var response = await Post(url);

            Assert.True(HttpStatusCode.Unauthorized == response.StatusCode, $"POST {url}: {(int)response.StatusCode}");
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Null(response.Headers.Location);
            AssertPageHeaders(response);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Contains("<h1>Session expired</h1>", body);
            Assert.Contains("nothing was saved", body);
            Assert.Contains("<a href=\"/pxar/session\">Sign in again</a>", body);
            Assert.DoesNotContain("<script", body);
            Assert.DoesNotContain(PlexSecret, body);
            Assert.DoesNotContain(WebhookSecret, body);
            Assert.True(before == State(), $"POST {url} changed state");
        }
        Assert.False(_worker.TryDequeue(out _));
    }

    [Theory]
    [InlineData("Origin", "http://evil.example")]
    [InlineData("Referer", "http://evil.example/page")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    public async Task ACrossSitePostWithoutASessionIsStillRefusedAsCrossSite(string header, string value)
    {
        var before = State();

        foreach (var url in PagePosts)
        {
            var response = await Send(HttpMethod.Post, url, headers: (header, value));

            Assert.True(HttpStatusCode.Forbidden == response.StatusCode, $"POST {url} with {header}: {(int)response.StatusCode}");
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Contains("Cross-origin request refused.", body);
            Assert.DoesNotContain("Session expired", body);
            AssertPageHeaders(response);
        }
        Assert.Equal(before, State());
    }

    // ---- no word about earlier sessions --------------------------------------------------------------------

    [Fact]
    public async Task AnExpiredAForgedAndAMissingCookieGetTheSameAnswers()
    {
        var idle = await SignIn();
        _time.Advance(PxarSessions.IdleTimeout + TimeSpan.FromMinutes(1));
        var cookies = new[] { null, idle, "forged-" + new string('a', 40), "" };

        var gets = new List<string>();
        var posts = new List<string>();
        foreach (var cookie in cookies)
        {
            var get = await Send(HttpMethod.Get, "/pxar/runs", cookie: cookie);
            gets.Add((int)get.StatusCode + " " + get.Headers.Location?.OriginalString + " " + await get.Content.ReadAsStringAsync(Ct));
            var post = await Post("/pxar/rules", cookie: cookie);
            posts.Add((int)post.StatusCode + " " + await post.Content.ReadAsStringAsync(Ct));
        }

        Assert.Single(gets.Distinct(StringComparer.Ordinal));
        Assert.StartsWith("303 /pxar/session?to=runs", gets[0], StringComparison.Ordinal);
        Assert.Single(posts.Distinct(StringComparer.Ordinal));
        Assert.StartsWith("401 ", posts[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignedInNonAdminBrowserGetsTheSameAnswersAsOneWithoutASession()
    {
        var before = State();

        var get = await Send(HttpMethod.Get, "/pxar/ledger", auth: "apikey");
        Assert.Equal(HttpStatusCode.SeeOther, get.StatusCode);
        Assert.Equal("/pxar/session?to=ledger", get.Headers.Location?.OriginalString);

        var post = await Post("/pxar/rules", auth: "apikey");
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.Contains("Session expired", await post.Content.ReadAsStringAsync(Ct));
        Assert.Equal(before, State());
    }

    // ---- everyone else: as before --------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("*/*")]
    [InlineData("application/json")]
    [InlineData("text/plain, application/xhtml+xml")]
    public async Task ACallerThatDoesNotAskForHtmlKeepsTheBare401(string? accept)
    {
        var before = State();

        foreach (var url in PageGets)
            await AssertBareRefusal(await Send(HttpMethod.Get, url, accept), HttpStatusCode.Unauthorized, $"GET {url}");
        foreach (var url in PagePosts)
        {
            await AssertBareRefusal(await Post(url, accept), HttpStatusCode.Unauthorized, $"POST {url}");
            // Without a login the answer was a 401 before the cross-site check, and still is.
            await AssertBareRefusal(
                await Send(HttpMethod.Post, url, accept, headers: ("Origin", "http://evil.example")), HttpStatusCode.Unauthorized, $"cross-site POST {url}");
        }
        Assert.Equal(before, State());
    }

    [Fact]
    public async Task ANonAdminThatDoesNotAskForHtmlKeepsTheBare403()
    {
        foreach (var url in PageGets)
            await AssertBareRefusal(await Send(HttpMethod.Get, url, accept: null, auth: "apikey"), HttpStatusCode.Forbidden, $"GET {url}");
        foreach (var url in PagePosts)
            await AssertBareRefusal(await Post(url, accept: "application/json", auth: "apikey"), HttpStatusCode.Forbidden, $"POST {url}");
    }

    [Theory]
    [InlineData("GET", "/pxar/api/runs")]
    [InlineData("GET", "/pxar/api/runs/" + RunA)]
    [InlineData("GET", "/pxar/auth/plex/poll?pinId=99")]
    [InlineData("GET", "/pxar/auth/plex/resources")]
    [InlineData("POST", "/pxar/auth/plex/start")]
    [InlineData("POST", "/pxar/auth/plex/poll?pinId=99")]
    [InlineData("POST", "/pxar/auth/plex/unlink")]
    [InlineData("GET", "/pxar/healthz")]
    [InlineData("POST", "/pxar/trigger")]
    [InlineData("POST", "/pxar/webhook/plex")]
    [InlineData("GET", "/pxar/session")]
    [InlineData("GET", "/pxar/session?to=ledger")]
    [InlineData("GET", "/pxar/session.js")]
    [InlineData("POST", "/pxar/session")]
    public async Task TheOtherRoutesAnswerABrowserWithoutASessionExactlyAsTheyAnswerAnyoneElse(string method, string url)
    {
        var before = State();

        var plain = await Describe(await Send(new HttpMethod(method), url, accept: null));
        var browser = await Describe(await Send(new HttpMethod(method), url));

        Assert.Equal(plain, browser);
        Assert.DoesNotContain("Session expired", browser);
        Assert.DoesNotContain("Location: /pxar/session?to=", browser);
        Assert.Equal(before, State());
    }

    [Theory]
    [InlineData("GET", "/pxar/api/runs")]
    [InlineData("GET", "/pxar/auth/plex/poll?pinId=99")]
    [InlineData("POST", "/pxar/auth/plex/unlink")]
    [InlineData("POST", "/pxar/trigger")]
    [InlineData("POST", "/pxar/webhook/plex")]
    public async Task TheJsonRoutesStillAnswer401ToABrowserWithoutASession(string method, string url)
    {
        var response = await Send(new HttpMethod(method), url);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal(PlexSecret, _h.Config.PlexToken);
    }

    /// <summary>The whole answer as text: status, headers and body.</summary>
    private static async Task<string> Describe(HttpResponseMessage response)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .Select(h => h.Key + ": " + string.Join(", ", h.Value))
            .Order(StringComparer.Ordinal);
        return (int)response.StatusCode + "\n" + string.Join('\n', headers) + "\n\n" + await response.Content.ReadAsStringAsync(Ct);
    }

    // ---- signed in: every page works -----------------------------------------------------------------------

    [Fact]
    public async Task ABrowserWithAValidSessionOrAnAdminKeyStillGetsEveryPage()
    {
        var cookie = await SignIn();

        foreach (var url in PageGets)
        {
            var bySession = await Send(HttpMethod.Get, url, cookie: cookie);
            var byKey = await Send(HttpMethod.Get, url, auth: "admin");
            foreach (var response in new[] { bySession, byKey })
            {
                Assert.True(
                    response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden),
                    $"GET {url}: {(int)response.StatusCode}");
                Assert.DoesNotContain("/pxar/session", response.Headers.Location?.OriginalString ?? "");
                AssertPageHeaders(response);
            }
            Assert.Equal(bySession.StatusCode, byKey.StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/pxar", cookie: cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/pxar/runs", auth: "admin")).StatusCode);
    }

    [Fact]
    public async Task AFormPostedWithAValidSessionOrAnAdminKeyIsStillHandled()
    {
        var cookie = await SignIn();

        var bySession = await Post("/pxar/run?apply=false", cookie: cookie);
        Assert.Equal(HttpStatusCode.SeeOther, bySession.StatusCode);
        Assert.Equal("/pxar?queued=dry", bySession.Headers.Location?.OriginalString);
        Assert.True(_worker.TryDequeue(out _));

        var byKey = await Post("/pxar/rules", auth: "admin");
        Assert.Equal(HttpStatusCode.SeeOther, byKey.StatusCode);
        Assert.Equal("/pxar?saved=rules", byKey.Headers.Location?.OriginalString);
        Assert.Equal(R2bPolicy.Ignore, _h.Rules.R2bPolicy);

        var crossSite = await Send(HttpMethod.Post, "/pxar/run?apply=true", cookie: cookie, headers: ("Origin", "http://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);
        Assert.False(_worker.TryDequeue(out _));
    }

    // ---- fail closed ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(BrowserAccept)]
    [InlineData(null)]
    public async Task WhenTheAuthorizationServiceThrowsNoPageHandlerRunsAndNothingIsSaved(string? accept)
    {
        var broken = new BrokenAuthorization();
        var app = Host(broken);
        using var client = app.GetTestClient();
        // A session that is valid in every way: only the broken service stands between it and the pages.
        var cookie = app.Services.GetRequiredService<PxarSessions>().Create();
        var before = State();

        foreach (var (method, url) in PageGets.Select(u => (HttpMethod.Get, u)).Concat(PagePosts.Select(u => (HttpMethod.Post, u))))
        {
            foreach (var (auth, session) in new[] { ("admin", (string?)null), (null, cookie), ((string?)null, (string?)null) })
            {
                var calls = broken.Calls;
                HttpStatusCode? status = null;
                string body = "";
                try
                {
                    var response = await client.SendAsync(Request(method, url, accept, auth, session, ("Origin", "http://localhost")), Ct);
                    status = response.StatusCode;
                    body = await response.Content.ReadAsStringAsync(Ct);
                }
                catch (TimeoutException)
                {
                    // The failure reached the host: the request ended without an answer from any handler.
                }

                Assert.True(broken.Calls > calls, $"{method} {url} was answered without asking the authorization service");
                Assert.True(
                    status is null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.InternalServerError
                    || (status == HttpStatusCode.SeeOther && method == HttpMethod.Get && accept is not null),
                    $"{method} {url}: {status}");
                Assert.DoesNotContain("Plex AniDB Reconciler</h1>", body);
                Assert.DoesNotContain(WebhookSecret, body);
                Assert.True(before == State(), $"{method} {url} changed state");
            }
        }
        Assert.False(_worker.TryDequeue(out _));
    }

    [Fact]
    public async Task WhenThePolicyRefusesNoPageHandlerRunsEvenForAnAuthenticatedCaller()
    {
        var before = State();

        foreach (var url in PagePosts)
        {
            var response = await Post(url, auth: "apikey");
            Assert.True(HttpStatusCode.Unauthorized == response.StatusCode, $"POST {url}: {(int)response.StatusCode}");
            Assert.True(before == State(), $"POST {url} changed state");
        }
        Assert.False(_worker.TryDequeue(out _));
    }
}
