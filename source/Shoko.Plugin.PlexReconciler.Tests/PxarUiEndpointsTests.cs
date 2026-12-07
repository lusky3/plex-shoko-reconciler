using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PxarUiEndpointsTests : IAsyncDisposable
{
    private const string PlexSecret = "PLEX-SECRET-TOKEN-123";
    private const string WebhookSecret = "WEBHOOK-SECRET-456";
    private const string RunA = "20260101T000000Z-aaaaaa";
    private const string RunB = "20260102T000000Z-bbbbbb";
    private const string RunC = "20260103T000000Z-cccccc";
    private const string Script = "<script>alert(\"x\")&</script>";

    private sealed class FakeOAuth : IPlexOAuthClient
    {
        public string? PollToken { get; set; }
        public bool Fail { get; set; }
        public IReadOnlyList<PlexServer> Servers { get; set; } =
            [new PlexServer("Home", [new PlexServerConnection("http://plex:32400", true)])];

        public Task<PlexPin> StartPinAsync(string clientId, CancellationToken ct = default) =>
            Fail
                ? throw new PlexException("plex.tv failed")
                : Task.FromResult(new PlexPin(99, "CODE", PlexOAuthClient.BuildAuthUrl(clientId, "CODE")));

        public Task<string?> PollPinAsync(long pinId, string clientId, CancellationToken ct = default) =>
            Fail ? throw new PlexException("plex.tv failed") : Task.FromResult(PollToken);

        public Task<IReadOnlyList<PlexServer>> GetResourcesAsync(string token, string clientId, CancellationToken ct = default) =>
            Fail ? throw new PlexException("plex.tv failed") : Task.FromResult(Servers);
    }

    private sealed class PlexWithSections : IPlexClient
    {
        public IReadOnlyList<PlexSection> Sections { get; set; } =
            [new PlexSection(4, "Anime", "show"), new PlexSection(7, "TV", "show")];

        public Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct = default) =>
            Task.FromResult(Sections);

        public Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task MarkPlayedAsync(string ratingKey, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Auth", out var who))
                return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.Name, who.ToString()) };
            if (who == "admin")
                claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), "Test")));
        }
    }

    private readonly RunnerHarness _h = new();
    private readonly TempDirectory _tmp = new();
    private readonly PlexReconcilerConfig _config;
    private readonly ReconcileWorker _worker;
    private readonly FakeOAuth _oauth = new();
    private readonly PlexWithSections _plex = new();
    private readonly ReportWriter _reports;
    private readonly LedgerStore _ledger;
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    public PxarUiEndpointsTests()
    {
        _config = _h.Config;
        _config.PlexToken = PlexSecret;
        _config.WebhookToken = WebhookSecret;
        _config.PlexUrl = "http://plex:32400";
        var settings = new FakeSettings(_config);
        _worker = new ReconcileWorker(_h.Runner, settings, NullLogger<ReconcileWorker>.Instance);
        _reports = new ReportWriter(_tmp.File("reports"));
        _ledger = new LedgerStore(_tmp.File("ledger.sqlite"));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IReconcileSettings>(settings);
        builder.Services.AddSingleton<IPlexOAuthClient>(_oauth);
        builder.Services.AddSingleton<IPlexClient>(_plex);
        builder.Services.AddSingleton<PlexLinkService>();
        builder.Services.AddSingleton<IShokoSnapshotReader>(_h.Shoko);
        builder.Services.AddSingleton(_worker);
        builder.Services.AddSingleton(_ledger);
        builder.Services.AddSingleton(_reports);
        builder.Services.AddSingleton<ReportReader>();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", null);
        builder.Services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("Admin")));
        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapPxarEndpoints().MapPxarUiEndpoints();
        _app.StartAsync().GetAwaiter().GetResult();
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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string? auth = "admin", string? origin = null, string? referer = null, HttpContent? content = null)
    {
        var r = new HttpRequestMessage(method, url) { Content = content };
        if (auth is not null)
            r.Headers.Add("X-Test-Auth", auth);
        if (origin is not null)
            r.Headers.Add("Origin", origin);
        if (referer is not null)
            r.Headers.Referrer = new Uri(referer);
        return _client.SendAsync(r, Ct);
    }

    private async Task<string> Get(string url)
    {
        var r = await Send(HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadAsStringAsync(Ct);
    }

    private static FormUrlEncodedContent Form(params (string, string)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));

    private static ReconcileAction Act(Rule rule, string reason, string? ratingKey = "rk1", ActionKind kind = ActionKind.Report) =>
        new(kind, rule, ratingKey, 3, 33, new[] { 52 }, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), reason);

    private void Publish(string runId, bool full, string snapshot, params Outcome[] outcomes) =>
        _reports.Publish(new RunMeta(runId, "plan", full, snapshot), outcomes);

    // ---- escaping ------------------------------------------------------------------------------------------

    [Fact]
    public async Task RunDetailEscapesRowsReasonsAndEchoedFilters()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, Script, "<rk>&\""), Status.Reported, Script));
        var page = await Get($"/pxar/runs/{RunA}");
        Assert.DoesNotContain("<script>", page);
        Assert.Contains("&lt;script&gt;alert(&quot;x&quot;)&amp;&lt;/script&gt;", page);
        Assert.Contains("&lt;rk&gt;&amp;&quot;", page);

        var echoed = await Get($"/pxar/runs/{RunA}?q={Uri.EscapeDataString(Script)}&reason={Uri.EscapeDataString(Script)}&rule=%22%3E%3Cb%3E&status=%22%3E%3Ci%3E");
        Assert.DoesNotContain("<script>", echoed);
        Assert.DoesNotContain("<b>", echoed);
        Assert.DoesNotContain("<i>", echoed);
        Assert.Contains("value=\"&lt;script&gt;alert(&quot;x&quot;)&amp;&lt;/script&gt;\"", echoed);
        Assert.Contains("&quot;&gt;&lt;b&gt;", echoed);
    }

    [Fact]
    public async Task LedgerEscapesJsonAndColumns()
    {
        _ledger.Record(RunA, Act(Rule.R1, "r", "<rk>", ActionKind.MarkPlexPlayed), Status.Applied, Script,
            new Dictionary<string, object?> { ["note"] = Script }, new Dictionary<string, object?> { ["a"] = "\"&" });
        var page = await Get("/pxar/ledger");
        Assert.DoesNotContain("<script>", page);
        Assert.Contains("&lt;rk&gt;", page);
        Assert.Contains("<pre>", page);
        Assert.Contains("&lt;script&gt;", page);
    }

    // ---- CSV formula guard -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+cmd")]
    [InlineData("-cmd")]
    [InlineData("@SUM(A1)")]
    [InlineData("\tcmd")]
    [InlineData("\rcmd")]
    public async Task FormulaCellsAreGuardedInCsvAndStrippedButEscapedInHtml(string cell)
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match"), Status.Reported, cell + "<i>"));
        var csv = await (await Send(HttpMethod.Get, $"/pxar/runs/{RunA}/csv")).Content.ReadAsStringAsync(Ct);
        var rows = ReportReader.ParseCsv(csv);
        Assert.Equal("'" + cell + "<i>", rows[1][ReportRow.IndexOf("detail")]);

        var html = await Get($"/pxar/runs/{RunA}");
        Assert.Contains(System.Net.WebUtility.HtmlEncode(cell + "<i>"), html);
        Assert.DoesNotContain("'" + System.Net.WebUtility.HtmlEncode(cell), html);
        Assert.DoesNotContain("<i>", html);
    }

    [Fact]
    public async Task CsvDownloadHeadersAndFilters()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match", "rk1"), Status.Reported),
            new Outcome(Act(Rule.R2b, "other", "rk2"), Status.Reported));
        var r = await Send(HttpMethod.Get, $"/pxar/runs/{RunA}/csv?rule=R2b");
        Assert.StartsWith("text/csv", r.Content.Headers.ContentType!.ToString());
        Assert.Equal("attachment", r.Content.Headers.ContentDisposition!.DispositionType);
        var rows = ReportReader.ParseCsv(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal(2, rows.Count);
        Assert.Equal("rk2", rows[1][ReportRow.IndexOf("rating_key")]);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
    }

    // ---- filters ---------------------------------------------------------------------------------------------

    private void PublishFilterRun() => Publish(RunA, true, "ok",
        new Outcome(Act(Rule.R4, "no_shoko_match", "rkAlpha"), Status.Reported),
        new Outcome(Act(Rule.R2b, "new_release", "rkBeta"), Status.Reported),
        new Outcome(Act(Rule.R2, "new_watch", "rkGamma", ActionKind.SetFileWatched), Status.Applied),
        new Outcome(Act(Rule.R4, "other_reason", "rkDelta"), Status.Skipped));

    [Theory]
    [InlineData("rule=R4", new[] { "rkAlpha", "rkDelta" })]
    [InlineData("status=applied", new[] { "rkGamma" })]
    [InlineData("reason=new_release", new[] { "rkBeta" })]
    [InlineData("q=RKALPHA", new[] { "rkAlpha" })]
    [InlineData("rule=R4&status=skipped", new[] { "rkDelta" })]
    [InlineData("rule=R4&status=applied", new string[0])]
    [InlineData("rule=R4&status=reported&reason=no_shoko_match&q=alpha", new[] { "rkAlpha" })]
    public async Task FiltersNarrowTheRunDetailAndCsv(string query, string[] expected)
    {
        PublishFilterRun();
        var all = new[] { "rkAlpha", "rkBeta", "rkGamma", "rkDelta" };
        var page = await Get($"/pxar/runs/{RunA}?{query}");
        foreach (var key in all)
            Assert.Equal(expected.Contains(key), page.Contains($"<td>{key}</td>"));
        var csv = ReportReader.ParseCsv(await (await Send(HttpMethod.Get, $"/pxar/runs/{RunA}/csv?{query}")).Content.ReadAsStringAsync(Ct));
        Assert.Equal(expected.Order(), csv.Skip(1).Select(r => r[ReportRow.IndexOf("rating_key")]).Order());
    }

    // ---- run id validation -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("..%2F..%2Fetc%2Fpasswd")]
    [InlineData("20260101T000000Z-AAAAAA")]
    [InlineData("20260101T000000Z-aaaaaaa")]
    [InlineData("20260101T000000Z-zzzzzz")]
    [InlineData("not-a-run")]
    public async Task InvalidOrUnknownRunIdsAre404(string runId)
    {
        foreach (var suffix in new[] { "", "/csv" })
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/pxar/runs/{runId}{suffix}")).StatusCode);
    }

    [Fact]
    public async Task RunsListIsNewestFirstWithModeScopeAndCounts()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "x"), Status.Reported));
        Publish(RunB, false, "stale");
        var page = await Get("/pxar/runs");
        Assert.True(page.IndexOf(RunB, StringComparison.Ordinal) < page.IndexOf(RunA, StringComparison.Ordinal));
        Assert.Contains("scoped", page);
        Assert.Contains("stale", page);
        Assert.Contains("reported: 1", page);
    }

    // ---- authorization and headers ---------------------------------------------------------------------------

    public static TheoryData<string, string> Routes => new()
    {
        { "GET", "/pxar" },
        { "POST", "/pxar/run?apply=false" },
        { "GET", "/pxar/runs" },
        { "GET", "/pxar/runs/" + RunA },
        { "GET", "/pxar/runs/" + RunA + "/csv" },
        { "GET", "/pxar/reported" },
        { "GET", "/pxar/ledger" },
        { "POST", "/pxar/link/start" },
        { "GET", "/pxar/link/check?pinId=1&code=CODE" },
        { "GET", "/pxar/link/servers" },
        { "POST", "/pxar/link/server" },
        { "GET", "/pxar/link/sections" },
        { "POST", "/pxar/link/sections" },
        { "POST", "/pxar/link/unlink" },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryUiRouteRequiresAdmin(string method, string url)
    {
        var anonymous = await Send(new HttpMethod(method), url, auth: null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var user = await Send(new HttpMethod(method), url, auth: "apikey");
        Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
    }

    [Theory]
    [InlineData("/pxar")]
    [InlineData("/pxar/runs")]
    [InlineData("/pxar/runs/" + RunA)]
    [InlineData("/pxar/reported")]
    [InlineData("/pxar/ledger")]
    [InlineData("/pxar/link/servers")]
    [InlineData("/pxar/link/sections")]
    [InlineData("/pxar/runs/nope")]
    public async Task HtmlRoutesCarryTheSecurityHeaders(string url)
    {
        Publish(RunA, true, "ok");
        var r = await Send(HttpMethod.Get, url);
        Assert.Equal(PxarUiEndpoints.ContentSecurityPolicy, r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'self'", PxarUiEndpoints.ContentSecurityPolicy);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", r.Headers.GetValues("Cache-Control").Single());
    }

    [Fact]
    public async Task PagesNeverContainScriptOrSecrets()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match"), Status.Reported));
        _ledger.Record(RunA, Act(Rule.R1, "r", "rk", ActionKind.MarkPlexPlayed), Status.Applied);
        var status = await Get("/pxar");
        Assert.Contains("Plex token</td><td>set</td>", status);
        Assert.Contains("Webhook token</td><td>set</td>", status);
        foreach (var url in new[] { "/pxar", "/pxar/runs", $"/pxar/runs/{RunA}", "/pxar/reported", "/pxar/ledger", "/pxar/link/servers", "/pxar/link/sections" })
        {
            var page = await Get(url);
            Assert.DoesNotContain(PlexSecret, page);
            Assert.DoesNotContain(WebhookSecret, page);
            Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
        }
        _config.PlexToken = "";
        _config.WebhookToken = "";
        var unset = await Get("/pxar");
        Assert.Contains("Plex token</td><td>not set</td>", unset);
        Assert.Contains("Link with Plex", unset);
    }

    // ---- reported --------------------------------------------------------------------------------------------

    [Fact]
    public async Task ReportedShowsDeltaIncludingReasonsThatDroppedToZero()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported),
            new Outcome(Act(Rule.R2b, "gone_reason", "b"), Status.Reported),
            new Outcome(Act(Rule.R2b, "gone_reason", "c"), Status.Reported));
        Publish(RunB, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "d"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "e"), Status.Reported));
        Publish(RunC, false, "ok", new Outcome(Act(Rule.R4, "scoped_only", "z"), Status.Reported));
        var page = await Get("/pxar/reported");
        Assert.Contains(RunB, page);
        Assert.DoesNotContain("scoped_only", page);
        Assert.Matches(@"no_shoko_match</a></td><td>3</td><td>\+2</td>", page);
        Assert.Matches(@"gone_reason</a></td><td>0</td><td>-2</td>", page);
    }

    [Fact]
    public async Task ReportedWithoutRunsSaysSo()
    {
        Assert.Contains("No complete run report yet", await Get("/pxar/reported"));
    }

    // ---- ledger ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task LedgerIsNewestFirstAndPagesAreBounded()
    {
        for (var i = 1; i <= 5; i++)
            _ledger.Record(RunA, Act(Rule.R1, "r", "rk" + i, ActionKind.MarkPlexPlayed), Status.Applied);
        var p2 = await Get("/pxar/ledger?page=2&pageSize=2");
        Assert.Contains("Page 2 of 3 (5 rows)", p2);
        Assert.Contains("<td>rk3</td>", p2);
        Assert.Contains("<td>rk2</td>", p2);
        Assert.DoesNotContain("<td>rk5</td>", p2);
        Assert.Contains("Page 1 of 5", await Get("/pxar/ledger?pageSize=0"));
        Assert.Contains("Page 3 of 3", await Get("/pxar/ledger?page=99&pageSize=2"));
        Assert.Contains("Page 1 of 3", await Get("/pxar/ledger?page=0&pageSize=2"));
        var big = await Get("/pxar/ledger?pageSize=100000");
        Assert.Contains("Page 1 of 1", big);
        Assert.Contains("<td>rk1</td>", big);
        Assert.True(big.IndexOf("<td>rk5</td>", StringComparison.Ordinal) < big.IndexOf("<td>rk1</td>", StringComparison.Ordinal));
        Assert.Contains("Page 1 of 1", await Get("/pxar/ledger?pageSize=abc&page=abc"));
    }

    [Fact]
    public async Task LedgerClampsPageSizeTo500()
    {
        for (var i = 0; i < 3; i++)
            _ledger.Record(RunA, Act(Rule.R1, "r", "rk", ActionKind.MarkPlexPlayed), Status.Applied);
        Assert.Equal(500, PxarUiEndpoints.MaxPageSize);
        Assert.Equal(100, PxarUiEndpoints.DefaultPageSize);
        Assert.Contains("Page 1 of 1", await Get("/pxar/ledger?pageSize=501"));
    }

    // ---- run trigger -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task SameOriginPostQueuesARunAndRedirects(string apply, bool expected)
    {
        var r = await Send(HttpMethod.Post, $"/pxar/run?apply={apply}", origin: "http://localhost");
        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal("/pxar", r.Headers.Location!.OriginalString);
        Assert.True(_worker.TryDequeue(out var request));
        Assert.Equal(new TriggerRequest(null, expected, "web_ui"), request);
    }

    [Theory]
    [InlineData("http://evil.example", null)]
    [InlineData("null", null)]
    [InlineData(null, "http://evil.example/page")]
    [InlineData("http://localhost", "http://evil.example/page")]
    [InlineData("http://localhost:8111", null)]
    public async Task CrossOriginPostIsRejected(string? origin, string? referer)
    {
        var r = await Send(HttpMethod.Post, "/pxar/run?apply=true", origin: origin, referer: referer);
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.False(_worker.TryDequeue(out _));
    }

    [Fact]
    public async Task PostWithSameOriginRefererIsAllowedAndBadApplyIs400()
    {
        Assert.Equal(HttpStatusCode.SeeOther, (await Send(HttpMethod.Post, "/pxar/run?apply=false", referer: "http://localhost/pxar")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/pxar/run?apply=maybe", origin: "http://localhost")).StatusCode);
    }

    [Fact]
    public async Task EveryPostRouteRejectsCrossOrigin()
    {
        foreach (var url in new[] { "/pxar/link/start", "/pxar/link/server", "/pxar/link/sections", "/pxar/link/unlink" })
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, url, origin: "http://evil.example")).StatusCode);
        Assert.Equal(PlexSecret, _config.PlexToken);
    }

    // ---- Plex link flow --------------------------------------------------------------------------------------

    [Fact]
    public async Task LinkFlowIsServerDrivenFromStartToSections()
    {
        _config.PlexToken = "";
        _config.PlexUrl = "";
        var start = await Send(HttpMethod.Post, "/pxar/link/start", origin: "http://localhost");
        var html = await start.Content.ReadAsStringAsync(Ct);
        Assert.Contains("target=\"_blank\" rel=\"noopener noreferrer\"", html);
        Assert.Contains("https://app.plex.tv/auth", html);
        Assert.Contains("action=\"/pxar/link/check\"", html);
        Assert.Contains("Check link status", html);

        var pending = await Get("/pxar/link/check?pinId=99&code=CODE");
        Assert.Contains("Not approved yet", pending);
        Assert.Equal("", _config.PlexToken);

        _oauth.PollToken = "NEW-TOKEN";
        var done = await Send(HttpMethod.Get, "/pxar/link/check?pinId=99&code=CODE");
        Assert.Equal(HttpStatusCode.SeeOther, done.StatusCode);
        Assert.Equal("/pxar/link/servers", done.Headers.Location!.OriginalString);
        Assert.Equal("NEW-TOKEN", _config.PlexToken);

        var servers = await Get("/pxar/link/servers");
        Assert.Contains("http://plex:32400", servers);
        Assert.DoesNotContain("NEW-TOKEN", servers);
        var unknown = await Send(HttpMethod.Post, "/pxar/link/server", content: Form(("uri", "http://evil:1")));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var pick = await Send(HttpMethod.Post, "/pxar/link/server", content: Form(("uri", "http://plex:32400")));
        Assert.Equal(HttpStatusCode.SeeOther, pick.StatusCode);
        Assert.Equal("http://plex:32400", _config.PlexUrl);

        var sections = await Get("/pxar/link/sections");
        Assert.Contains("type=\"checkbox\" name=\"section\" value=\"4\"", sections);
        var bad = await Send(HttpMethod.Post, "/pxar/link/sections", content: Form(("section", "0")));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var unknownSection = await Send(HttpMethod.Post, "/pxar/link/sections", content: Form(("section", "99")));
        Assert.Equal(HttpStatusCode.BadRequest, unknownSection.StatusCode);
        var save = await Send(HttpMethod.Post, "/pxar/link/sections", content: Form(("section", "7"), ("section", "4"), ("section", "4")));
        Assert.Equal(HttpStatusCode.SeeOther, save.StatusCode);
        Assert.Equal([4, 7], _config.PlexSections);

        var unlink = await Send(HttpMethod.Post, "/pxar/link/unlink", origin: "http://localhost");
        Assert.Equal(HttpStatusCode.SeeOther, unlink.StatusCode);
        Assert.Equal("", _config.PlexToken);
    }

    [Theory]
    [InlineData("/pxar/link/check")]
    [InlineData("/pxar/link/check?pinId=0&code=CODE")]
    [InlineData("/pxar/link/check?pinId=1&code=%22%3E%3Cscript%3E")]
    [InlineData("/pxar/link/check?pinId=1")]
    public async Task LinkCheckValidatesItsInput(string url) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, url)).StatusCode);

    [Fact]
    public async Task StatusShowsWorkerAndMyListState()
    {
        var page = await Get("/pxar");
        Assert.Contains("Last fetched", page);
        Assert.Contains("action=\"/pxar/run?apply=false\"", page);
        Assert.Contains("action=\"/pxar/run?apply=true\"", page);
        Assert.Contains("Next scheduled run", page);
        _h.Shoko.Unavailable = true;
        Assert.Contains("MyList unavailable", await Get("/pxar"));
    }

    // ---- QA regression and hardening tests -------------------------------------------------------------------

    [Fact]
    public async Task RunDetailStatusDropdownMatchesCsvWireStatuses()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed), Status.DryRun),
            new Outcome(Act(Rule.R2, "new_watch", "rk2", ActionKind.SetFileWatched), Status.SkippedLedger));
        var page = await Get($"/pxar/runs/{RunA}");
        Assert.Contains("<option value=\"dry_run\">dry_run</option>", page);
        Assert.Contains("<option value=\"skipped_ledger\">skipped_ledger</option>", page);
        Assert.DoesNotContain("<option value=\"planned\">", page);
        Assert.DoesNotContain("<option value=\"shoko_changed\">", page);
        var filtered = await Get($"/pxar/runs/{RunA}?status=dry_run");
        Assert.Contains("<td>rk1</td>", filtered);
        Assert.DoesNotContain("<td>rk2</td>", filtered);
    }

    [Theory]
    [InlineData("20260101T000000Z-aaaaaa\n")]
    [InlineData("\u0662\u0660\u0662\u0666\u0660\u0661\u0660\u0661T\u0660\u0660\u0660\u0660\u0660\u0660Z-aaaaaa")]
    public void RunIdValidationRejectsTrailingNewlineAndNonAsciiDigits(string runId) =>
        Assert.False(ReportReader.IsValidRunId(runId));

    [Fact]
    public async Task LinkCheckRejectsTrailingNewlineInCode()
    {
        var r = await Send(HttpMethod.Get, "/pxar/link/check?pinId=1&code=CODE%0A");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task NonFormPostToServerAndSectionsReturns400WithSecurityHeaders()
    {
        foreach (var url in new[] { "/pxar/link/server", "/pxar/link/sections" })
        {
            var r = await Send(HttpMethod.Post, url, origin: "http://localhost");
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal(PxarUiEndpoints.ContentSecurityPolicy, r.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Contains("no-store", r.Headers.GetValues("Cache-Control").Single());
        }
    }

    [Fact]
    public async Task PostSaveSectionsRedirectsWhenUnlinked()
    {
        _config.PlexToken = "";
        var r = await Send(HttpMethod.Post, "/pxar/link/sections", origin: "http://localhost", content: Form(("section", "4")));
        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal("/pxar", r.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task CrossOriginGuardRejectsNonHttpSchemes()
    {
        var r = await Send(HttpMethod.Post, "/pxar/run?apply=false", origin: "ftp://localhost");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal(PxarUiEndpoints.ContentSecurityPolicy, r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task StatusRouteMatchesWithTrailingSlashAndSecurityHeaders()
    {
        var r = await Send(HttpMethod.Get, "/pxar/");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(PxarUiEndpoints.ContentSecurityPolicy, r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("<h1>Plex Reconciler</h1>", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task FiveXxHtmlErrorResponseCarriesSecurityHeaders()
    {
        _oauth.Fail = true;
        var r = await Send(HttpMethod.Post, "/pxar/link/start", origin: "http://localhost");
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        Assert.Equal(PxarUiEndpoints.ContentSecurityPolicy, r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", r.Headers.GetValues("Cache-Control").Single());
    }

    [Fact]
    public async Task Phase3RoutesAreUnaffectedByUiGroup()
    {
        var health = await Send(HttpMethod.Get, "/pxar/healthz", auth: null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        Assert.False(health.Headers.Contains("Content-Security-Policy"));

        var trigger = await Send(HttpMethod.Post, $"/pxar/trigger?token={WebhookSecret}&rating_key=42", auth: null);
        Assert.Equal(HttpStatusCode.Accepted, trigger.StatusCode);
        Assert.False(trigger.Headers.Contains("Content-Security-Policy"));

        var form = new MultipartFormDataContent();
        form.Add(new StringContent("{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"77\",\"librarySectionID\":4}}"), "payload");
        var hook = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={WebhookSecret}", auth: null, content: form);
        Assert.Equal(HttpStatusCode.Accepted, hook.StatusCode);
        Assert.False(hook.Headers.Contains("Content-Security-Policy"));

        var authStart = await Send(HttpMethod.Post, "/pxar/auth/plex/start", auth: "admin");
        Assert.Equal(HttpStatusCode.OK, authStart.StatusCode);
        Assert.False(authStart.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task ServersSectionsStatusAndReportedLinksEscapeDynamicValues()
    {
        _oauth.Servers = [new PlexServer(Script, [new PlexServerConnection("http://plex:32400/\"<x>", true)])];
        var servers = await Get("/pxar/link/servers");
        Assert.DoesNotContain("<script>", servers);
        Assert.DoesNotContain("<x>", servers);
        Assert.Contains("&lt;script&gt;", servers);

        _plex.Sections = [new PlexSection(4, Script, "<type>&\"")];
        var sections = await Get("/pxar/link/sections");
        Assert.DoesNotContain("<script>", sections);
        Assert.DoesNotContain("<type>", sections);
        Assert.Contains("&lt;script&gt;", sections);

        _config.PlexUrl = "http://plex:32400/\"<b>";
        var status = await Get("/pxar");
        Assert.DoesNotContain("<b>", status);
        Assert.Contains("&lt;b&gt;", status);

        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "bad&reason\"<tag>"), Status.Reported));
        var reported = await Get("/pxar/reported");
        Assert.DoesNotContain("<tag>", reported);
        Assert.Contains("reason=bad%26reason%22%3Ctag%3E", reported);
        Assert.Contains("\">bad&amp;reason&quot;&lt;tag&gt;</a>", reported);
    }

    [Fact]
    public async Task ReportedSkipsUnavailableRunsAndKeepsZeroDropsWhenLatestIsClean()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported));
        Publish(RunB, true, "ok");
        Publish(RunC, true, "unavailable");
        var page = await Get("/pxar/reported");
        Assert.Contains(RunB, page);
        Assert.DoesNotContain(RunC, page);
        Assert.Matches(@"no_shoko_match</a></td><td>0</td><td>-1</td>", page);
    }
}
