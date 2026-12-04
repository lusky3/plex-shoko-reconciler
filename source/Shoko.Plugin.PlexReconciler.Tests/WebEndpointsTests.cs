using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Web;
using Microsoft.AspNetCore.Routing;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class WebEndpointsTests : IAsyncDisposable
{
    private const string Token = "hook-secret";

    private sealed class FakeOAuth : IPlexOAuthClient
    {
        public string? PollToken { get; set; }
        public bool Fail { get; set; }
        public List<string> StartedWith { get; } = [];
        public List<(string Token, string ClientId)> ResourceCalls { get; } = [];

        public Task<PlexPin> StartPinAsync(string clientId, CancellationToken ct = default)
        {
            if (Fail)
                throw new PlexException("plex.tv POST failed secret-token");
            StartedWith.Add(clientId);
            return Task.FromResult(new PlexPin(99, "CODE", PlexOAuthClient.BuildAuthUrl(clientId, "CODE")));
        }

        public Task<string?> PollPinAsync(long pinId, string clientId, CancellationToken ct = default) =>
            Fail ? throw new PlexException("plex.tv GET failed secret-token") : Task.FromResult(PollToken);

        public Task<IReadOnlyList<PlexServer>> GetResourcesAsync(string token, string clientId, CancellationToken ct = default)
        {
            ResourceCalls.Add((token, clientId));
            return Task.FromResult<IReadOnlyList<PlexServer>>(
                [new PlexServer("Home", [new PlexServerConnection("http://plex:32400", true)])]);
        }
    }

    /// <summary>Header <c>X-Test-Auth</c>: <c>admin</c> or <c>apikey</c> authenticates; anything else is anonymous.</summary>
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
            var identity = new ClaimsIdentity(claims, "Test");
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private readonly RunnerHarness _h = new();
    private readonly FakeOAuth _oauth = new();
    private readonly PlexReconcilerConfig _config;
    private readonly ReconcileWorker _worker;
    private readonly FakeSettings _settings;
    private readonly Microsoft.AspNetCore.Builder.WebApplication _app;
    private readonly HttpClient _client;

    public WebEndpointsTests()
    {
        _config = _h.Config;
        _config.WebhookToken = Token;
        _config.PlexSections = [];
        _config.PollMinutes = 15;
        _settings = new FakeSettings(_config);
        _worker = new ReconcileWorker(_h.Runner, _settings, NullLogger<ReconcileWorker>.Instance);

        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IReconcileSettings>(_settings);
        builder.Services.AddSingleton<IPlexOAuthClient>(_oauth);
        builder.Services.AddSingleton(_worker);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", null);
        builder.Services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("Admin")));
        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapPxarEndpoints();
        _app.StartAsync().GetAwaiter().GetResult();
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Req(HttpMethod method, string url, string? auth = null, HttpContent? content = null)
    {
        var r = new HttpRequestMessage(method, url) { Content = content };
        if (auth is not null)
            r.Headers.Add("X-Test-Auth", auth);
        return r;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private static MultipartFormDataContent Form(string payload)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(payload, Encoding.UTF8), "payload");
        return form;
    }

    private static string Scrobble(string ev, string ratingKey, int section) =>
        "{\"event\":\"" + ev + "\",\"Metadata\":{\"ratingKey\":\"" + ratingKey + "\",\"librarySectionID\":" + section + "}}";

    private TriggerRequest? Dequeued() => _worker.TryDequeue(out var r) ? r : null;

    // ---- auth endpoints ----

    [Theory]
    [InlineData("POST", "/pxar/auth/plex/start")]
    [InlineData("GET", "/pxar/auth/plex/poll?pinId=1")]
    [InlineData("GET", "/pxar/auth/plex/resources")]
    [InlineData("POST", "/pxar/auth/plex/unlink")]
    public async Task AuthEndpointsRequireAnAdmin(string method, string url)
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(new HttpMethod(method), url), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.SendAsync(Req(new HttpMethod(method), url, "apikey"), Ct)).StatusCode);
    }

    [Fact]
    public async Task StartReturnsPinAndKeepsAnExistingClientIdentifier()
    {
        _config.PlexClientIdentifier = "persisted-id";

        var response = await _client.SendAsync(Req(HttpMethod.Post, "/pxar/auth/plex/start", "admin"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal(99, body.GetProperty("pinId").GetInt64());
        Assert.Equal("CODE", body.GetProperty("code").GetString());
        Assert.Contains("clientID=persisted-id", body.GetProperty("authUrl").GetString());
        Assert.Equal(["persisted-id"], _oauth.StartedWith);
    }

    [Fact]
    public async Task StartGeneratesAndPersistsAMissingClientIdentifier()
    {
        _config.PlexClientIdentifier = "";

        var response = await _client.SendAsync(Req(HttpMethod.Post, "/pxar/auth/plex/start", "admin"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(Guid.TryParse(_config.PlexClientIdentifier, out _));
        Assert.Equal([_config.PlexClientIdentifier], _oauth.StartedWith);
    }

    [Fact]
    public async Task PollReportsPendingThenPersistsTheTokenWhenLinked()
    {
        var pending = await _client.SendAsync(Req(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin"), Ct);
        Assert.False((await Json(pending)).GetProperty("linked").GetBoolean());
        Assert.Equal("", _config.PlexToken);

        _oauth.PollToken = "plex-auth-token";
        var linked = await _client.SendAsync(Req(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin"), Ct);
        Assert.True((await Json(linked)).GetProperty("linked").GetBoolean());
        Assert.Equal("plex-auth-token", _config.PlexToken);
    }

    [Fact]
    public async Task PollWithoutAPinIdIsABadRequest() =>
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.SendAsync(Req(HttpMethod.Get, "/pxar/auth/plex/poll", "admin"), Ct)).StatusCode);

    [Fact]
    public async Task ResourcesNeedALinkedAccountAndListServers()
    {
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.SendAsync(Req(HttpMethod.Get, "/pxar/auth/plex/resources", "admin"), Ct)).StatusCode);

        _config.PlexToken = "linked-token";
        var response = await _client.SendAsync(Req(HttpMethod.Get, "/pxar/auth/plex/resources", "admin"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var server = (await Json(response)).GetProperty("servers")[0];
        Assert.Equal("Home", server.GetProperty("name").GetString());
        var connection = server.GetProperty("connections")[0];
        Assert.Equal("http://plex:32400", connection.GetProperty("uri").GetString());
        Assert.True(connection.GetProperty("local").GetBoolean());
        Assert.Equal("linked-token", _oauth.ResourceCalls.Single().Token);
    }

    [Fact]
    public async Task UnlinkClearsTheToken()
    {
        _config.PlexToken = "linked-token";

        var response = await _client.SendAsync(Req(HttpMethod.Post, "/pxar/auth/plex/unlink", "admin"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", _config.PlexToken);
    }

    // ---- Plex Pass webhook ----

    [Fact]
    public async Task ScrobbleWebhookEnqueuesAScopedApplyRun()
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "555", 4))), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = Dequeued();
        Assert.NotNull(queued);
        Assert.Equal(["555"], queued.RatingKeys);
        Assert.True(queued.Apply);
        Assert.Equal("plex_webhook", queued.Source);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task NonScrobbleEventsAreAcceptedButIgnored()
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.play", "555", 4))), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task ScrobblesOutsideTheConfiguredSectionsAreIgnored()
    {
        _config.PlexSections = [4];

        var other = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "1", 9))), Ct);
        Assert.Equal(HttpStatusCode.Accepted, other.StatusCode);
        Assert.Null(Dequeued());

        var mine = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "2", 4))), Ct);
        Assert.Equal(HttpStatusCode.Accepted, mine.StatusCode);
        Assert.Equal(["2"], Dequeued()!.RatingKeys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("wrong")]
    public async Task WebhookRejectsAMissingOrWrongToken(string token)
    {
        var url = token.Length == 0 ? "/pxar/webhook/plex" : $"/pxar/webhook/plex?token={token}";
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, url, content: Form(Scrobble("media.scrobble", "555", 4))), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task WebhookWithNoConfiguredTokenIsOpen()
    {
        _config.WebhookToken = "";

        var response = await _client.SendAsync(
            Req(HttpMethod.Post, "/pxar/webhook/plex", content: Form(Scrobble("media.scrobble", "7", 4))), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["7"], Dequeued()!.RatingKeys);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"event\":\"media.scrobble\"}")]
    [InlineData("{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"abc\"}}")]
    public async Task MalformedPayloadsAreRejected(string payload)
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload)), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task MissingPayloadFieldAndNonFormBodiesAreRejected()
    {
        var empty = new MultipartFormDataContent { { new StringContent("x"), "other" } };
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.SendAsync(Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: empty), Ct)).StatusCode);

        var json = new StringContent("{}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.SendAsync(Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: json), Ct)).StatusCode);
    }

    // ---- Tautulli trigger ----

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task TriggerWithRepeatedQueryKeysIsScoped()
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=10&rating_key=11&rating_key=10"), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await Json(response);
        Assert.True(body.GetProperty("queued").GetBoolean());
        Assert.Equal("scoped", body.GetProperty("scope").GetString());
        var queued = Dequeued()!;
        Assert.Equal(["10", "11"], queued.RatingKeys);
        Assert.True(queued.Apply);
        Assert.Equal("tautulli", queued.Source);
    }

    [Fact]
    public async Task TriggerAcceptsJsonRatingKeyStringOrNumberAndRatingKeys()
    {
        await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=1", content: JsonBody("""{"rating_key":"2","rating_keys":[3,"4"]}""")), Ct);
        Assert.Equal(["1", "2", "3", "4"], Dequeued()!.RatingKeys);

        await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: JsonBody("""{"rating_key":42}""")), Ct);
        Assert.Equal(["42"], Dequeued()!.RatingKeys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("""{"rating_key":""}""")]
    [InlineData("""{"rating_key":"12abc"}""")]
    [InlineData("""{"rating_key":-5}""")]
    [InlineData("""{"rating_key":true}""")]
    [InlineData("""{"rating_key":"123456789012345678901"}""")]
    public async Task EmptyOrInvalidBodiesTriggerAFullRun(string? body)
    {
        var content = body is null ? null : JsonBody(body);
        var response = await _client.SendAsync(Req(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: content), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("full", (await Json(response)).GetProperty("scope").GetString());
        var queued = Dequeued()!;
        Assert.Null(queued.RatingKeys);
        Assert.True(queued.Apply);
    }

    [Fact]
    public async Task TriggerAcceptsTheApiKeyIdentityWithoutAToken()
    {
        var response = await _client.SendAsync(Req(HttpMethod.Post, "/pxar/trigger?rating_key=5", "apikey"), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["5"], Dequeued()!.RatingKeys);
    }

    [Fact]
    public async Task TriggerWithNeitherApiKeyNorValidTokenIsUnauthorized()
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(HttpMethod.Post, "/pxar/trigger?rating_key=5"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(HttpMethod.Post, "/pxar/trigger?rating_key=5&token=nope"), Ct)).StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerWithNoConfiguredTokenOnlyAcceptsTheApiKey()
    {
        _config.WebhookToken = "";

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(HttpMethod.Post, "/pxar/trigger?rating_key=5&token="), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(HttpMethod.Post, "/pxar/trigger?rating_key=5"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await _client.SendAsync(Req(HttpMethod.Post, "/pxar/trigger?rating_key=5", "apikey"), Ct)).StatusCode);
    }

    // ---- QA hardening ----

    private sealed class ChunkedContent(string text, string contentType = "application/json") : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var chunk in _bytes.Chunk(7))
            {
                await stream.WriteAsync(chunk);
                await stream.FlushAsync();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        public override string ToString() => contentType;
    }

    private static HttpContent Chunked(string json)
    {
        var c = new ChunkedContent(json);
        c.Headers.ContentType = new("application/json");
        return c;
    }

    [Fact]
    public async Task ChunkedTriggerBodyWithoutContentLengthIsScoped()
    {
        var content = Chunked("""{"rating_key":"77"}""");
        Assert.Null(content.Headers.ContentLength);
        var response = await _client.SendAsync(Req(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: content), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["77"], Dequeued()!.RatingKeys);
    }

    [Fact]
    public async Task OversizedTriggerBodyIs413ByLengthAndWhenChunked()
    {
        var big = "{\"rating_key\":\"1\",\"pad\":\"" + new string('x', 1024 * 1024 + 10) + "\"}";
        var sized = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: JsonBody(big)), Ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, sized.StatusCode);

        var chunked = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: Chunked(big)), Ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerMixesValidInvalidAndDuplicateKeysAcrossQueryAndBody()
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=5&rating_key=abc&rating_key=5",
                content: JsonBody("""{"rating_key":"6","rating_keys":["5","x",7,-1,"7",true]}""")), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["5", "6", "7"], Dequeued()!.RatingKeys);
    }

    [Fact]
    public async Task RepeatedTokenQueryValuesAreNotAuthorized()
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/trigger?token=wrong&token={Token}"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(Dequeued());
        var none = await _client.SendAsync(Req(HttpMethod.Post, "/pxar/trigger?token=wrong&token=also-wrong"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
    }

    [Theory]
    [InlineData("\"4\"", true)]
    [InlineData("\"abc\"", false)]
    [InlineData("-4", false)]
    [InlineData("4", true)]
    public async Task WebhookSectionIdIsParsedStrictly(string sectionJson, bool queued)
    {
        _config.PlexSections = [4];
        var payload = "{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"9\",\"librarySectionID\":" + sectionJson + "}}";
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload)), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(queued, Dequeued() is not null);
    }

    [Fact]
    public async Task WebhookWithSectionsSetAndNoSectionIdIsIgnored()
    {
        _config.PlexSections = [4];
        var payload = "{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"9\"}}";
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload)), Ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task WebhookAcceptsABinaryThumbPartAndRejectsOversizedBodies()
    {
        var form = Form(Scrobble("media.scrobble", "555", 4));
        var jpeg = new ByteArrayContent(Enumerable.Range(0, 300 * 1024).Select(i => (byte)(i * 31)).ToArray());
        jpeg.Headers.ContentType = new("image/jpeg");
        form.Add(jpeg, "thumb", "poster.jpg");
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: form), Ct);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["555"], Dequeued()!.RatingKeys);

        var huge = Form(Scrobble("media.scrobble", "555", 4));
        huge.Add(new ByteArrayContent(new byte[3 * 1024 * 1024]), "thumb", "poster.jpg");
        var rejected = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: huge), Ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task WebhookRejectsUrlEncodedBodies()
    {
        var content = new FormUrlEncodedContent([new("payload", Scrobble("media.scrobble", "555", 4))]);
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: content), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task UpstreamPlexFailuresAre502WithoutLeakingDetails()
    {
        _oauth.Fail = true;
        _config.PlexToken = "linked-token";
        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Post, "/pxar/auth/plex/start"),
                     (HttpMethod.Get, "/pxar/auth/plex/poll?pinId=5"),
                 })
        {
            var response = await _client.SendAsync(Req(method, url, "admin"), Ct);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.DoesNotContain("secret-token", await response.Content.ReadAsStringAsync(Ct));
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    public async Task PollWithANonPositivePinIdIsABadRequest(string pinId) =>
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.SendAsync(Req(HttpMethod.Get, $"/pxar/auth/plex/poll?pinId={pinId}", "admin"), Ct)).StatusCode);

    // ---- healthz ----

    [Fact]
    public async Task HealthzIsAnonymousAndStaleBeforeTheLoopStarts()
    {
        var response = await _client.GetAsync("/pxar/healthz", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("stale", body.GetProperty("loop").GetString());
        Assert.Equal(0, body.GetProperty("failedRuns").GetInt32());
    }

    [Fact]
    public async Task HealthzIsOkWhileTheLoopBeats()
    {
        _worker.Update(s => s with { LoopRunning = true, Heartbeat = DateTimeOffset.UtcNow, LastStatus = "ok" });

        var response = await _client.GetAsync("/pxar/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("ok", body.GetProperty("loop").GetString());
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("unhealthy").ValueKind);
    }

    [Fact]
    public async Task HealthzIsUnavailableAfterThreeFailedRuns()
    {
        _worker.Update(s => s with
        {
            LoopRunning = true,
            Heartbeat = DateTimeOffset.UtcNow,
            ConsecutiveFailures = 3,
            LastStatus = "error:PlexException",
        });

        var response = await _client.GetAsync("/pxar/healthz", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("ok", body.GetProperty("loop").GetString());
        Assert.Equal(3, body.GetProperty("failedRuns").GetInt32());
        Assert.Contains("3 consecutive failed runs", body.GetProperty("unhealthy").GetString());
    }

    [Fact]
    public async Task HealthzIsStaleWhenTheHeartbeatIsOld()
    {
        _worker.Update(s => s with
        {
            LoopRunning = true,
            Heartbeat = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2 * 15 + 6),
        });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync("/pxar/healthz", Ct)).StatusCode);
    }
}

public sealed class PxarHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorkerStatus Beating(TimeSpan age) =>
        WorkerStatus.Initial with { LoopRunning = true, Heartbeat = Now - age };

    [Fact]
    public void IdleLoopIsOkWithinTwicePollPlusFiveMinutes()
    {
        Assert.Equal("ok", PxarHealth.Evaluate(Beating(TimeSpan.FromMinutes(35)), 15, Now).Loop);
        Assert.Equal("stale", PxarHealth.Evaluate(Beating(TimeSpan.FromMinutes(36)), 15, Now).Loop);
    }

    [Fact]
    public void PollingDisabledStillAllowsFiveMinutes()
    {
        Assert.Equal("ok", PxarHealth.Evaluate(Beating(TimeSpan.FromMinutes(5)), 0, Now).Loop);
        Assert.Equal("stale", PxarHealth.Evaluate(Beating(TimeSpan.FromMinutes(6)), 0, Now).Loop);
    }

    [Fact]
    public void ActiveRunIsOkUntilItIsSixHoursOldRegardlessOfHeartbeat()
    {
        var old = WorkerStatus.Initial with
        {
            LoopRunning = true,
            Heartbeat = Now - TimeSpan.FromHours(5),
            RunStartedAt = Now - TimeSpan.FromMinutes(359),
        };
        Assert.Equal("ok", PxarHealth.Evaluate(old, 15, Now).Loop);
        Assert.Equal("stale", PxarHealth.Evaluate(old with { RunStartedAt = Now - TimeSpan.FromMinutes(361) }, 15, Now).Loop);
    }

    [Fact]
    public void StoppedLoopOrMissingHeartbeatIsStale()
    {
        Assert.Equal("stale", PxarHealth.Evaluate(Beating(TimeSpan.Zero) with { LoopRunning = false }, 15, Now).Loop);
        Assert.Equal("stale", PxarHealth.Evaluate(WorkerStatus.Initial with { LoopRunning = true }, 15, Now).Loop);
    }

    [Fact]
    public void ThreeConsecutiveFailuresAreUnhealthyEvenWithAliveLoop()
    {
        var two = PxarHealth.Evaluate(Beating(TimeSpan.Zero) with { ConsecutiveFailures = 2 }, 15, Now);
        Assert.True(two.Ok);
        var three = PxarHealth.Evaluate(Beating(TimeSpan.Zero) with { ConsecutiveFailures = 3, LastStatus = "failed" }, 15, Now);
        Assert.False(three.Ok);
        Assert.Equal("3 consecutive failed runs (last: failed)", three.Unhealthy);
    }
}
