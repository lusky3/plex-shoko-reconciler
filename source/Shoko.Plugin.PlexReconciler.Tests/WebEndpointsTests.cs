using System.Net;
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
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class WebEndpointsTests : IAsyncDisposable
{
    private const string Token = "hook-secret";

    private readonly RunnerHarness _h = new();
    private readonly TempDirectory _tmp = new();
    private readonly FakePlexOAuth _oauth = new();
    private readonly PlexReconcilerConfig _config;
    private readonly ReconcileRules _rules;
    private readonly ReconcileRunner _runner;
    private readonly ReconcileWorker _worker;
    private readonly FakeSettings _settings;
    private readonly PositionQueue _positions;
    private readonly PositionLoop _loop;
    private readonly Microsoft.AspNetCore.Builder.WebApplication _app;
    private readonly HttpClient _client;
    private readonly CapturingLogger<PositionLoop> _loopLog = new();

    public WebEndpointsTests()
    {
        _config = _h.Config;
        _rules = _h.Rules;
        _config.WebhookToken = Token;
        _rules.PlexSections = [4];
        _config.PollMinutes = 15;
        _settings = new FakeSettings(_config, _rules);
        var reports = new ReportWriter(_tmp.File("reports"));
        _runner = new ReconcileRunner(
            _h.Plex, _h.Shoko, _h.Shoko, _h.Shoko, _h.Shoko, _h.Ledger, reports, _settings, new FixedTime(RunnerHarness.Now),
            NullLogger<ReconcileRunner>.Instance);
        _worker = new ReconcileWorker(_runner, _settings, NullLogger<ReconcileWorker>.Instance, _h.Plex);

        _positions = new PositionQueue(_h.Clock);
        _loop = new PositionLoop(_positions, _worker, _h.PositionSync, _h.Clock, _loopLog);

        _app = PxarTestHost.Start(
            services =>
            {
                services.AddSingleton<IReconcileSettings>(_settings);
                services.AddSingleton<IPlexOAuthClient>(_oauth);
                services.AddSingleton<PlexLinkService>();
                services.AddSingleton(reports);
                services.AddSingleton<ReportReader>();
                services.AddSingleton(_worker);
                services.AddSingleton(_loop);
            },
            app => app.MapPxarEndpoints());
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _loop.Dispose();
        _tmp.Dispose();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Req(
        HttpMethod method, string url, string? auth = null, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        var r = new HttpRequestMessage(method, url) { Content = content };
        if (auth is not null)
            r.Headers.Add("X-Test-Auth", auth);
        foreach (var (name, value) in headers)
            r.Headers.TryAddWithoutValidation(name, value);
        return r;
    }

    private Task<HttpResponseMessage> Send(
        HttpMethod method, string url, string? auth = null, HttpContent? content = null, params (string Name, string Value)[] headers) =>
        _client.SendAsync(Req(method, url, auth, content, headers), Ct);

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    /// <summary>Asserts the status and the stable machine-readable code every JSON error carries beside its text.</summary>
    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await Json(response);
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
    }

    private static MultipartFormDataContent Form(string payload)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(payload, Encoding.UTF8), "payload");
        return form;
    }

    private static string Scrobble(string ev, string ratingKey, int section) =>
        "{\"event\":\"" + ev + "\",\"Metadata\":{\"ratingKey\":\"" + ratingKey + "\",\"librarySectionID\":" + section + "}}";

    private TriggerRequest? Dequeued() => _worker.TryDequeue(out var r) ? r : null;

    /// <summary>Takes every scoped place in the queue with requests too large to merge into.</summary>
    private void FillTheQueue()
    {
        var size = ReconcileWorker.MaxRatingKeysPerRequest;
        foreach (var apply in new[] { true, false })
            for (var i = 0; i < ReconcileWorker.MaxQueuedScopedRequests / 2; i++)
            {
                var keys = Enumerable.Range(1_000_000 + i * size, size)
                    .Select(k => k.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
                Assert.Equal(EnqueueOutcome.Queued, _worker.TryEnqueue(new TriggerRequest(keys, apply, "filler")));
            }
    }

    // ---- auth endpoints ----

    public static TheoryData<string, string> AuthRoutes => new()
    {
        { "POST", "/pxar/auth/plex/start" },
        { "GET", "/pxar/auth/plex/poll?pinId=99" },
        { "POST", "/pxar/auth/plex/poll?pinId=99" },
        { "GET", "/pxar/auth/plex/resources" },
        { "POST", "/pxar/auth/plex/unlink" },
    };

    [Theory]
    [MemberData(nameof(AuthRoutes))]
    public async Task AuthEndpointsRequireAnAdmin(string method, string url)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(new HttpMethod(method), url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(new HttpMethod(method), url, "apikey")).StatusCode);
    }

    [Theory]
    [MemberData(nameof(AuthRoutes))]
    public async Task AuthEndpointsRefuseAnotherOrigin(string method, string url)
    {
        _config.PlexToken = "linked-token";
        _oauth.PollToken = "attacker-approved-token";
        foreach (var header in new[]
                 {
                     ("Origin", "http://evil.example"),
                     ("Referer", "http://evil.example/page"),
                     ("Sec-Fetch-Site", "cross-site"),
                 })
        {
            var response = await Send(new HttpMethod(method), url, "admin", null, header);
            await AssertError(response, HttpStatusCode.Forbidden, "cross_origin");
        }

        Assert.Equal("linked-token", _config.PlexToken);
        Assert.Empty(_oauth.StartedWith);
        Assert.Empty(_oauth.Polled);
        Assert.Empty(_oauth.ResourceCalls);
    }

    [Fact]
    public async Task AuthEndpointsAcceptTheirOwnOrigin()
    {
        var response = await Send(
            HttpMethod.Post, "/pxar/auth/plex/start", "admin", null,
            ("Origin", "http://localhost"), ("Referer", "http://localhost/pxar"), ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AuthResponsesAreNeverCached()
    {
        var started = await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");
        var pending = await Send(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin");
        var badPin = await Send(HttpMethod.Get, "/pxar/auth/plex/poll", "admin");
        var notLinked = await Send(HttpMethod.Get, "/pxar/auth/plex/resources", "admin");
        var unlinked = await Send(HttpMethod.Post, "/pxar/auth/plex/unlink", "admin");
        var refused = await Send(HttpMethod.Post, "/pxar/auth/plex/unlink", "admin", null, ("Origin", "http://evil.example"));

        foreach (var response in new[] { started, pending, badPin, notLinked, unlinked, refused })
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task StartReturnsPinAndKeepsAnExistingClientIdentifier()
    {
        _config.PlexClientIdentifier = "persisted-id";

        var response = await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");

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

        var response = await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(Guid.TryParse(_config.PlexClientIdentifier, out _));
        Assert.Equal([_config.PlexClientIdentifier], _oauth.StartedWith);
    }

    [Fact]
    public async Task PollReportsPendingThenPersistsTheTokenWhenLinked()
    {
        await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");

        var pending = await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");
        Assert.False((await Json(pending)).GetProperty("linked").GetBoolean());
        Assert.Equal("", _config.PlexToken);

        _oauth.PollToken = "plex-auth-token";
        var linked = await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");
        Assert.True((await Json(linked)).GetProperty("linked").GetBoolean());
        Assert.Equal("plex-auth-token", _config.PlexToken);
    }

    [Fact]
    public async Task TheGetPollOnlyReportsAndNeverStoresTheToken()
    {
        await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");
        _oauth.PollToken = "plex-auth-token"; // approved on plex.tv

        var approved = await Send(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin");

        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.False((await Json(approved)).GetProperty("linked").GetBoolean());
        Assert.Equal("", _config.PlexToken);
        Assert.Empty(_oauth.Polled); // plex.tv is not asked either

        await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");
        var linked = await Send(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin");
        Assert.True((await Json(linked)).GetProperty("linked").GetBoolean());
        Assert.Single(_oauth.Polled);
    }

    [Fact]
    public async Task TheGetPollReportsAnExpiredAndAnUnknownPinLikeThePost()
    {
        await AssertError(await Send(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin"), HttpStatusCode.Conflict, "unknown_pin");

        await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");
        _oauth.PinGone = true;
        await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");

        var expired = await Send(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin");
        await AssertError(expired, HttpStatusCode.Gone, "pin_expired");
        Assert.True((await Json(expired)).GetProperty("expired").GetBoolean());
    }

    [Theory]
    [InlineData(false, 99)]
    [InlineData(true, 12345)]
    public async Task PollForAPinThisServerDidNotStartIsRefusedWithoutAskingPlex(bool started, long pinId)
    {
        if (started)
            await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");
        _oauth.PollToken = "attacker-approved-token";

        var response = await Send(HttpMethod.Post, $"/pxar/auth/plex/poll?pinId={pinId}", "admin");

        await AssertError(response, HttpStatusCode.Conflict, "unknown_pin");
        Assert.Equal("", _config.PlexToken);
        Assert.Empty(_oauth.Polled);
    }

    [Fact]
    public async Task PollOfAnExpiredPinSaysSoWithAStableCode()
    {
        await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");
        _oauth.PinGone = true;

        var response = await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");

        await AssertError(response, HttpStatusCode.Gone, "pin_expired");
        var body = await Json(response);
        Assert.False(body.GetProperty("linked").GetBoolean());
        Assert.True(body.GetProperty("expired").GetBoolean());
        Assert.Equal("", _config.PlexToken);
    }

    [Fact]
    public async Task PollWithoutAPinIdIsABadRequest()
    {
        await AssertError(await Send(HttpMethod.Get, "/pxar/auth/plex/poll", "admin"), HttpStatusCode.BadRequest, "pin_id_required");
        await AssertError(await Send(HttpMethod.Post, "/pxar/auth/plex/poll", "admin"), HttpStatusCode.BadRequest, "pin_id_required");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    public async Task PollWithANonPositivePinIdIsABadRequest(string pinId)
    {
        await AssertError(
            await Send(HttpMethod.Get, $"/pxar/auth/plex/poll?pinId={pinId}", "admin"), HttpStatusCode.BadRequest, "pin_id_required");
        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/auth/plex/poll?pinId={pinId}", "admin"), HttpStatusCode.BadRequest, "pin_id_required");
    }

    [Fact]
    public async Task ResourcesNeedALinkedAccountAndListServers()
    {
        await AssertError(await Send(HttpMethod.Get, "/pxar/auth/plex/resources", "admin"), HttpStatusCode.Conflict, "not_linked");

        _config.PlexToken = "linked-token";
        var response = await Send(HttpMethod.Get, "/pxar/auth/plex/resources", "admin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var server = (await Json(response)).GetProperty("servers")[0];
        Assert.Equal("Home", server.GetProperty("name").GetString());
        var connection = server.GetProperty("connections")[0];
        Assert.Equal("http://plex:32400", connection.GetProperty("uri").GetString());
        Assert.True(connection.GetProperty("local").GetBoolean());
        Assert.Equal("linked-token", _oauth.ResourceCalls.Single().Token);
    }

    [Fact]
    public async Task UnlinkClearsTheTokenAndThePendingPin()
    {
        _config.PlexToken = "linked-token";
        await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");

        var response = await Send(HttpMethod.Post, "/pxar/auth/plex/unlink", "admin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await Json(response);
        Assert.False(json.GetProperty("linked").GetBoolean());
        Assert.True(json.GetProperty("signedOut").GetBoolean());
        Assert.Equal("", _config.PlexToken);
        Assert.Equal("linked-token", Assert.Single(_oauth.SignOuts).Token);
        await AssertError(await Send(HttpMethod.Get, "/pxar/auth/plex/poll?pinId=99", "admin"), HttpStatusCode.Conflict, "unknown_pin");
    }

    // G-X1: the unlink stands when plex.tv cannot sign the token out, and the answer says so.
    [Theory]
    [InlineData("linked-token", true, 1)]
    [InlineData("", false, 0)]
    public async Task AnUnlinkSaysWhenTheTokenWasNotSignedOutAtPlex(string stored, bool plexFails, int plexCalls)
    {
        _config.PlexToken = stored;
        _config.PlexUrl = "http://plex:32400";
        _oauth.SignOutFail = plexFails;

        var response = await Send(HttpMethod.Post, "/pxar/auth/plex/unlink", "admin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.GetProperty("linked").GetBoolean());
        Assert.False(json.RootElement.GetProperty("signedOut").GetBoolean());
        Assert.Equal(2, json.RootElement.EnumerateObject().Count());
        Assert.DoesNotContain("linked-token", body);
        Assert.DoesNotContain(FakePlexOAuth.SecretInFailures, body);
        Assert.Equal(("", ""), (_config.PlexToken, _config.PlexUrl));
        Assert.Equal(plexCalls, _oauth.SignOuts.Count);
    }

    [Fact]
    public async Task UpstreamPlexFailuresAre502WithoutLeakingDetails()
    {
        _config.PlexToken = "linked-token";
        _oauth.Fail = true;
        var start = await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");
        _oauth.Fail = false;
        await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin");
        _oauth.Fail = true;
        var poll = await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");

        foreach (var response in new[] { start, poll })
        {
            Assert.DoesNotContain("secret-token", await response.Content.ReadAsStringAsync(Ct));
            await AssertError(response, HttpStatusCode.BadGateway, "plex_unavailable");
        }
    }

    // ---- Plex Pass webhook ----

    [Fact]
    public async Task ScrobbleWebhookEnqueuesAScopedApplyRun()
    {
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "555", 4)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await Json(response);
        Assert.True(body.GetProperty("queued").GetBoolean());
        Assert.False(body.GetProperty("coalesced").GetBoolean());
        var queued = Dequeued();
        Assert.NotNull(queued);
        Assert.Equal(["555"], queued.RatingKeys);
        Assert.True(queued.Apply);
        Assert.Equal("plex_webhook", queued.Source);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task WebhookAcceptsTheTokenAsAHeader()
    {
        var response = await Send(
            HttpMethod.Post, "/pxar/webhook/plex", null, Form(Scrobble("media.scrobble", "555", 4)), ("X-Pxar-Token", Token));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["555"], Dequeued()!.RatingKeys);
    }

    [Fact]
    public async Task ARepeatedScrobbleIsAcceptedAsCoalesced()
    {
        await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "555", 4)));
        var again = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "555", 4)));

        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        var body = await Json(again);
        Assert.False(body.GetProperty("queued").GetBoolean());
        Assert.True(body.GetProperty("coalesced").GetBoolean());
        Assert.Equal(["555"], Dequeued()!.RatingKeys);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task WebhookAnswers429WhenTheQueueIsFull()
    {
        FillTheQueue();

        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "555", 4)));

        await AssertError(response, HttpStatusCode.TooManyRequests, "queue_full");
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal(ReconcileWorker.MaxQueuedScopedRequests, _worker.Status.QueuedRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(new int[0])]
    public async Task AScrobbleWhileNoLibraryIsSelectedIsIgnoredNotQueued(int[]? libraries)
    {
        // The worker would skip the run as not configured, so "queued" would be untrue.
        _rules.PlexSections = libraries?.ToList()!;

        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "555", 4)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await Json(response);
        Assert.False(body.GetProperty("queued").GetBoolean());
        Assert.True(body.GetProperty("ignored").GetBoolean());
        Assert.Equal("not_configured", body.GetProperty("reason").GetString());
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task AWhitespaceOnlyWebhookTokenIsNoToken()
    {
        _config.WebhookToken = "  ";

        var hook = await Send(HttpMethod.Post, "/pxar/webhook/plex?token=%20%20", content: Form(Scrobble("media.scrobble", "555", 4)));
        var trigger = await Send(HttpMethod.Post, "/pxar/trigger?token=%20%20");

        await AssertError(hook, HttpStatusCode.Unauthorized, "unauthorized");
        await AssertError(trigger, HttpStatusCode.Unauthorized, "unauthorized");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task NonScrobbleEventsAreAcceptedButIgnored()
    {
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.play", "555", 4)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("not_a_scrobble", (await Json(response)).GetProperty("reason").GetString());
        Assert.True((await Json(response)).GetProperty("ignored").GetBoolean());
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task ScrobblesOutsideTheConfiguredSectionsAreIgnored()
    {
        _rules.PlexSections = [4];

        var other = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "1", 9)));
        Assert.Equal(HttpStatusCode.Accepted, other.StatusCode);
        Assert.Equal("other_library", (await Json(other)).GetProperty("reason").GetString());
        Assert.Null(Dequeued());

        var mine = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(Scrobble("media.scrobble", "2", 4)));
        Assert.Equal(HttpStatusCode.Accepted, mine.StatusCode);
        Assert.Equal(["2"], Dequeued()!.RatingKeys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("wrong")]
    public async Task WebhookRejectsAMissingOrWrongToken(string token)
    {
        var url = token.Length == 0 ? "/pxar/webhook/plex" : $"/pxar/webhook/plex?token={token}";
        var response = await Send(HttpMethod.Post, url, content: Form(Scrobble("media.scrobble", "555", 4)));

        await AssertError(response, HttpStatusCode.Unauthorized, "unauthorized");
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData("/pxar/webhook/plex")]
    [InlineData("/pxar/webhook/plex?token=")]
    [InlineData("/pxar/webhook/plex?token=anything")]
    public async Task WebhookWithNoConfiguredTokenIsDisabled(string url)
    {
        _config.WebhookToken = "";

        var response = await Send(HttpMethod.Post, url, content: Form(Scrobble("media.scrobble", "7", 4)));

        await AssertError(response, HttpStatusCode.Unauthorized, "unauthorized");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task RepeatedOrConflictingWebhookTokensAreNotAuthorized()
    {
        var repeatedQuery = await Send(
            HttpMethod.Post, $"/pxar/webhook/plex?token=wrong&token={Token}", content: Form(Scrobble("media.scrobble", "555", 4)));
        var conflicting = await Send(
            HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", null, Form(Scrobble("media.scrobble", "555", 4)), ("X-Pxar-Token", "wrong"));

        Assert.Equal(HttpStatusCode.Unauthorized, repeatedQuery.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, conflicting.StatusCode);
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData("not json", "payload_invalid")]
    [InlineData("[1,2]", "payload_invalid")]
    [InlineData("{\"event\":\"media.scrobble\"}", "metadata_missing")]
    [InlineData("{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"abc\"}}", "rating_key_missing")]
    public async Task MalformedPayloadsAreRejected(string payload, string code)
    {
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload));

        await AssertError(response, HttpStatusCode.BadRequest, code);
        Assert.Null(Dequeued());
    }

    // \uD800 alone is half a character: valid JSON syntax, but not text. A name that holds one is only read when the
    // search for another name reaches it.
    [Theory]
    [InlineData("""{"event":"\uD800"}""")]
    [InlineData("""{"event":"media.scrobble","Metadata":{"ratingKey":"\uD800","librarySectionID":4}}""")]
    [InlineData("""{"event":"media.scrobble","Metadata":{"ratingKey":"555","librarySectionID":"\uD800"}}""")]
    [InlineData("""{"\uD800 a long name":1}""")]
    [InlineData("""{"event":"media.scrobble","Metadata":{"ratingKey":"555","librarySectionID":4},"\uD800 a long name":1}""")]
    [InlineData("""{"\uD800 a long name":1,"event":"media.scrobble"}""")]
    [InlineData("""{"event":"media.scrobble","Metadata":{"ratingKey":"555","librarySectionID":4,"\uD800 a long name":1}}""")]
    [InlineData("""{"event":"media.scrobble","Metadata":{"\uD800 a long name":1,"ratingKey":"555"}}""")]
    public async Task APayloadWithTextThatIsNotValidIsRejected(string payload)
    {
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload));

        await AssertError(response, HttpStatusCode.BadRequest, "payload_invalid");
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData("""{"\uD800 a long name":1,"event":"media.scrobble","Metadata":{"ratingKey":"555","librarySectionID":4}}""")]
    [InlineData("""{"event":"media.scrobble","Metadata":{"\uD800 a long name":1,"ratingKey":"555","librarySectionID":4}}""")]
    public async Task AScrobbleWhoseWantedNamesAreFoundBeforeTheBadOneCounts(string payload)
    {
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["555"], Dequeued()!.RatingKeys);
    }

    [Fact]
    public async Task MissingPayloadFieldAndNonFormBodiesAreRejected()
    {
        var empty = new MultipartFormDataContent { { new StringContent("x"), "other" } };
        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: empty), HttpStatusCode.BadRequest, "payload_missing");

        var json = new StringContent("{}", Encoding.UTF8, "application/json");
        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: json), HttpStatusCode.BadRequest, "multipart_required");
    }

    [Fact]
    public async Task ATruncatedMultipartBodyIsABadRequest()
    {
        var content = new StringContent("--b\r\nContent-Disposition: form-data; name=\"payload\"\r\n\r\n{\"event\":", Encoding.UTF8);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=b");

        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: content);

        await AssertError(response, HttpStatusCode.BadRequest, "malformed_form");
    }

    // ---- pause and stop (specs/resume-position.md, T-2 and B) ----

    private void SyncPositions()
    {
        (_config.SyncResumePositions, _config.PlexUrl, _config.PlexToken) = (true, "http://plex:32400", "plex-token");
        PairPartner();
    }

    private Task<HttpResponseMessage> SendStop(
        string ev = "media.stop", long? account = null, string? viewOffset = null, string section = "4", string ratingKey = "555") => Send(
        HttpMethod.Post, $"/pxar/webhook/plex?token={Token}",
        content: Form(
            "{\"event\":\"" + ev + "\"," + (account is null ? "" : "\"Account\":{\"id\":" + account + ",\"title\":\"partner\"},")
            + "\"Metadata\":{\"ratingKey\":\"" + ratingKey + "\",\"librarySectionID\":" + section
            + (viewOffset is null ? "" : ",\"viewOffset\":" + viewOffset) + "}}"));

    private async Task AssertIgnored(HttpResponseMessage response, string reason)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await Json(response);
        Assert.False(body.GetProperty("queued").GetBoolean());
        Assert.True(body.GetProperty("ignored").GetBoolean());
        Assert.Equal(reason, body.GetProperty("reason").GetString());
        Assert.Null(_positions.NextDueAt);
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData("media.pause", 1L)]
    [InlineData("media.stop", null)]
    [InlineData("media.stop", 99L)] // not paired
    public async Task AnOwnersPauseIsDueTenSecondsLater(string ev, long? account)
    {
        SyncPositions();

        var response = await SendStop(ev, account, "600000");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("""{"queued":true}""", await response.Content.ReadAsStringAsync(Ct));
        var now = _h.Clock.Now;
        Assert.Equal(new PositionRequest("555", null, null, null, now, now.AddSeconds(10), _config.PlexUrl), await _positions.NextAsync(Ct));
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData("media.pause", "600000")]
    [InlineData("media.stop", "\"600000\"")]
    public async Task APairedUsersPauseCarriesTheirPosition(string ev, string viewOffset)
    {
        SyncPositions();

        var response = await SendStop(ev, 20, viewOffset);

        Assert.True((await Json(response)).GetProperty("queued").GetBoolean());
        var now = _h.Clock.Now;
        Assert.Equal(new PositionRequest("555", null, new SyncUser(20, "partner", 2), 600_000, now, now, _config.PlexUrl), await _positions.NextAsync(Ct));
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("99999999999999999999999")]
    [InlineData("\"-1\"")]
    [InlineData("600000.5")]
    [InlineData("\"\\uD800\"")]
    [InlineData("[600000]")]
    [InlineData("null")]
    public async Task ANegativeOrHugeOffsetIsNoPosition(string? viewOffset)
    {
        SyncPositions();

        await AssertIgnored(await SendStop(account: 20, viewOffset: viewOffset), "no_position");
        // The owner's position is read from Plex, so nothing is wrong with theirs.
        Assert.True((await Json(await SendStop(account: 1, viewOffset: viewOffset))).GetProperty("queued").GetBoolean());
    }

    [Theory]
    [InlineData("media.pause")]
    [InlineData("media.stop")]
    public async Task APauseWithTheSettingOffIsNoScrobble(string ev)
    {
        SyncPositions();
        _config.SyncResumePositions = false;

        await AssertIgnored(await SendStop(ev, 20, "600000"), "not_a_scrobble");
        await AssertIgnored(
            await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form("{\"event\":\"" + ev + "\"}")), "not_a_scrobble");
    }

    [Theory]
    [InlineData("libraries")]
    [InlineData("address")]
    [InlineData("token")]
    public async Task APauseBeforePlexIsSetUpIsNotQueued(string missing)
    {
        SyncPositions();
        switch (missing)
        {
            case "libraries": _rules.PlexSections = null!; break;
            case "address": _config.PlexUrl = ""; break;
            default: _config.PlexToken = ""; break;
        }

        await AssertIgnored(await SendStop(account: 20, viewOffset: "600000"), "not_configured");
    }

    [Theory]
    [InlineData("9")]
    [InlineData("null")]
    public async Task APauseInAnotherLibraryIsIgnored(string section)
    {
        SyncPositions();

        await AssertIgnored(await SendStop(account: 20, viewOffset: "600000", section: section), "other_library");
    }

    [Fact]
    public async Task APauseWithoutARatingKeyIsRejected()
    {
        SyncPositions();

        await AssertError(await SendStop(ratingKey: "/secret/path"), HttpStatusCode.BadRequest, "rating_key_missing");
        Assert.Null(_positions.NextDueAt);
    }

    [Fact]
    public async Task APauseAnswers429WhenTooManyWait()
    {
        SyncPositions();
        for (var i = 0; i < PositionQueue.MaxPendingItems; i++)
            Assert.Equal(HttpStatusCode.Accepted, (await SendStop(ratingKey: $"{1000 + i}")).StatusCode);

        var refused = await SendStop(account: 20, viewOffset: "600000");

        await AssertError(refused, HttpStatusCode.TooManyRequests, "queue_full");
        // It is not the runs that wait.
        Assert.Equal("too many requests are waiting; try again later", (await Json(refused)).GetProperty("error").GetString());
        Assert.NotNull(refused.Headers.RetryAfter);
        Assert.Equal([(LogLevel.Debug, "The resume position of Plex item 555 was not queued: too many others wait")], _loopLog.Entries);
        Assert.Equal(HttpStatusCode.Accepted, (await SendStop(ratingKey: "1000")).StatusCode);
    }

    [Fact]
    public async Task AScrobbleIsHandledAsBefore()
    {
        SyncPositions();

        var response = await SendStop("media.scrobble", 20, "600000");

        Assert.Equal("""{"queued":true,"coalesced":false}""", await response.Content.ReadAsStringAsync(Ct));
        var queued = Dequeued()!;
        Assert.Equal((RunSources.PlexWebhook, 20L), (queued.Source, queued.PlexAccountId));
        Assert.Equal(["555"], queued.RatingKeys);
        Assert.Null(_positions.NextDueAt);
    }

    [Fact]
    public async Task APauseNeedsTheToken()
    {
        SyncPositions();
        _config.WebhookToken = "another";

        await AssertError(await SendStop(account: 20, viewOffset: "600000"), HttpStatusCode.Unauthorized, "unauthorized");
        Assert.Null(_positions.NextDueAt);
    }

    // ---- Tautulli trigger ----

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    // ---- the Plex account a webhook or trigger names (T-1, T-2) ----

    private void PairPartner() => _rules.UserMappings = [null!, new UserMapping(20, "partner", 2)];

    private Task<HttpResponseMessage> SendScrobbleBy(string? accountJson) => Send(
        HttpMethod.Post, $"/pxar/webhook/plex?token={Token}",
        content: Form(
            "{\"event\":\"media.scrobble\"," + (accountJson is null ? "" : "\"Account\":" + accountJson + ",")
            + "\"Metadata\":{\"ratingKey\":\"555\",\"librarySectionID\":4}}"));

    [Theory]
    [InlineData("""{"id":20,"title":"partner"}""", 20L)]
    [InlineData("""{"id":"20"}""", 20L)]
    [InlineData("""{"id":1}""", null)]
    [InlineData("""{"id":99}""", null)]
    [InlineData("""{"id":0}""", null)]
    [InlineData(null, null)]
    [InlineData("""{"id":"abc"}""", null)]
    [InlineData("""{"id":"\uD800"}""", null)]
    [InlineData("""{"id":20,"\uD800 a long name":1}""", null)]
    [InlineData("""{"\uD800 a long name":1,"id":20}""", 20L)] // the id is found before the bad name is read
    [InlineData("""{"\uD800 a long name":1}""", null)]
    [InlineData("""{"id":-20}""", null)]
    [InlineData("""{"id":20.5}""", null)]
    [InlineData("""{"id":123456789012345678901234567890}""", null)]
    [InlineData("""{"id":"99999999999999999999"}""", null)]
    [InlineData("""{"id":true}""", null)]
    [InlineData("""{"id":[20]}""", null)]
    [InlineData("""{"id":null}""", null)]
    [InlineData("{}", null)]
    [InlineData("\"20\"", null)]
    [InlineData("[20]", null)]
    [InlineData("20", null)]
    [InlineData("null", null)]
    public async Task AScrobbleSelectsItsAccountOnlyWhenThatAccountIsPaired(string? accountJson, long? expected)
    {
        PairPartner();

        var response = await SendScrobbleBy(accountJson);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True((await Json(response)).GetProperty("queued").GetBoolean());
        var queued = Dequeued()!;
        Assert.Equal(["555"], queued.RatingKeys);
        Assert.Equal(expected, queued.PlexAccountId);
    }

    [Fact]
    public async Task AScrobbleWhileThePairListIsMissingNamesNoAccount()
    {
        _rules.UserMappings = null!;

        var response = await SendScrobbleBy("""{"id":20}""");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Null(Dequeued()!.PlexAccountId);
    }

    [Theory]
    [InlineData("account_id=20", null, 20L)]
    [InlineData("account_id=%2020%20", null, 20L)]
    [InlineData("account_id=20&account_id=20", null, 20L)]
    [InlineData("account_id=20&account_id=", null, 20L)]
    [InlineData("", """{"account_id":20}""", 20L)]
    [InlineData("", """{"account_id":"20"}""", 20L)]
    [InlineData("account_id=20", """{"account_id":"20"}""", 20L)]
    [InlineData("account_id=99", null, null)]
    [InlineData("account_id=1", null, null)]
    [InlineData("account_id=0", null, null)]
    [InlineData("account_id=", null, null)]
    [InlineData("account_id=%20", null, null)]
    [InlineData("", """{"account_id":""}""", null)]
    [InlineData("", """{"account_id":null}""", null)]
    [InlineData("account_id=", """{"account_id":20}""", 20L)]
    public async Task ATriggerSelectsAnAccountOnlyWhenItIsPaired(string query, string? body, long? expected)
    {
        PairPartner();

        var response = await Send(
            HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=5&{query}",
            content: body is null ? null : JsonBody(body));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = Dequeued()!;
        Assert.Equal(["5"], queued.RatingKeys);
        Assert.Equal(expected, queued.PlexAccountId);
    }

    [Theory]
    [InlineData("account_id=abc", null)]
    [InlineData("account_id=-1", null)]
    [InlineData("account_id=1.5", null)]
    [InlineData("account_id=99999999999999999999", null)]
    [InlineData("account_id=20&account_id=30", null)]
    [InlineData("account_id=20", """{"account_id":30}""")]
    [InlineData("", """{"account_id":"abc"}""")]
    [InlineData("", """{"account_id":-1}""")]
    [InlineData("", """{"account_id":1.5}""")]
    [InlineData("", """{"account_id":true}""")]
    [InlineData("", """{"account_id":[20]}""")]
    [InlineData("", """{"account_id":{"id":20}}""")]
    [InlineData("", """{"account_id":"\uD800"}""")]
    public async Task ATriggerAccountThatIsNotOneNumberIsRefusedAndNothingIsQueued(string query, string? body)
    {
        PairPartner();

        var response = await Send(
            HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=5&{query}",
            content: body is null ? null : JsonBody(body));

        await AssertError(response, HttpStatusCode.BadRequest, "invalid_account_id");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task ATriggerWithAnAccountAndNoRatingKeyQueuesAnOrdinaryFullRun()
    {
        PairPartner();

        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=&account_id=20");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("full", (await Json(response)).GetProperty("scope").GetString());
        var queued = Dequeued()!;
        Assert.Null(queued.RatingKeys);
        Assert.Null(queued.PlexAccountId);
    }

    [Theory]
    [InlineData("rating_key=5", 1)]
    [InlineData("rating_key=5&account_id=", 1)]
    [InlineData("rating_key=5&account_id=20", 2)]
    public async Task ATriggerReadsTheSettingsAgainOnlyWhenItNamesAnAccount(string query, int expected)
    {
        var reads = 0;
        _settings.OnRead = () => reads++;

        await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&{query}");

        Assert.Equal(expected, reads);
    }

    [Fact]
    public async Task ATriggerThatNamesAnAccountAnswers503WhenTheRulesCannotBeLoaded()
    {
        var reads = 0;
        _settings.OnRead = () =>
        {
            if (++reads > 1)
                _settings.Throw = new InvalidOperationException("stored configuration is invalid");
        };

        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=5&account_id=20");

        await AssertError(response, HttpStatusCode.ServiceUnavailable, "settings_unavailable");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerWithRepeatedQueryKeysIsScoped()
    {
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=10&rating_key=11&rating_key=10");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await Json(response);
        Assert.True(body.GetProperty("queued").GetBoolean());
        Assert.False(body.GetProperty("coalesced").GetBoolean());
        Assert.Equal("scoped", body.GetProperty("scope").GetString());
        Assert.True(body.GetProperty("apply").GetBoolean());
        Assert.Equal(["10", "11"], body.GetProperty("ratingKeys").EnumerateArray().Select(k => k.GetString()));
        var queued = Dequeued()!;
        Assert.Equal(["10", "11"], queued.RatingKeys);
        Assert.True(queued.Apply);
        Assert.Equal("trigger_token", queued.Source);
    }

    [Fact]
    public async Task TriggerAcceptsTheTokenAsAHeader()
    {
        var response = await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5", null, null, ("X-Pxar-Token", Token));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("trigger_token", Dequeued()!.Source);
    }

    [Fact]
    public async Task TriggerAcceptsJsonRatingKeyStringOrNumberAndRatingKeys()
    {
        await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=1", content: JsonBody("""{"rating_key":"2","rating_keys":[3,"4"]}"""));
        Assert.Equal(["1", "2", "3", "4"], Dequeued()!.RatingKeys);

        await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: JsonBody("""{"rating_key":42}"""));
        Assert.Equal(["42"], Dequeued()!.RatingKeys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"rating_key":""}""")]
    [InlineData("""{"rating_key":null}""")]
    [InlineData("""{"title":"something else"}""")]
    public async Task NoBodyOrNoRatingKeyTriggersAFullRun(string? body)
    {
        var content = body is null ? null : JsonBody(body);
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=", content: content);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("full", (await Json(response)).GetProperty("scope").GetString());
        var queued = Dequeued()!;
        Assert.Null(queued.RatingKeys);
        Assert.True(queued.Apply);
    }

    [Theory]
    [InlineData("not json", "invalid_json")]
    [InlineData("{\"rating_key\":", "invalid_json")]
    [InlineData("""{"rating_key":"\uD800"}""", "invalid_json")]
    [InlineData("""{"rating_keys":["5","\uD800"]}""", "invalid_json")]
    [InlineData("""{"rating_key":"5","\uD800 a long name":1}""", "invalid_json")]
    [InlineData("""{"\uD800 a long name":1,"rating_key":"5"}""", "invalid_json")]
    [InlineData("""{"\uD800 a long name":1,"rating_key":"5","rating_keys":["6"]}""", "invalid_json")]
    [InlineData("""{"rating_key":"5","rating_keys":["6"],"account_id":20,"\uD800 a long name":1}""", "invalid_json")]
    [InlineData("[1]", "invalid_body")]
    [InlineData("\"5\"", "invalid_body")]
    [InlineData("""{"rating_key":"12abc"}""", "invalid_rating_key")]
    [InlineData("""{"rating_key":-5}""", "invalid_rating_key")]
    [InlineData("""{"rating_key":1.5}""", "invalid_rating_key")]
    [InlineData("""{"rating_key":true}""", "invalid_rating_key")]
    [InlineData("""{"rating_key":{"id":5}}""", "invalid_rating_key")]
    [InlineData("""{"rating_key":"123456789012345678901"}""", "invalid_rating_key")]
    [InlineData("""{"rating_keys":"5"}""", "invalid_rating_key")]
    [InlineData("""{"rating_keys":["5","x"]}""", "invalid_rating_key")]
    [InlineData("""{"rating_key":"5","rating_keys":[7,-1]}""", "invalid_rating_key")]
    public async Task AMalformedBodyIsRejectedInsteadOfBecomingAFullRun(string body, string code)
    {
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: JsonBody(body));

        await AssertError(response, HttpStatusCode.BadRequest, code);
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData("rating_key=abc")]
    [InlineData("rating_key=5&rating_key=abc")]
    [InlineData("rating_key=-5")]
    [InlineData("rating_key=123456789012345678901")]
    public async Task AnInvalidQueryRatingKeyIsRejected(string query)
    {
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&{query}");

        await AssertError(response, HttpStatusCode.BadRequest, "invalid_rating_key");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerMergesDuplicateKeysAcrossQueryAndBody()
    {
        var response = await Send(
            HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=5&rating_key=5",
            content: JsonBody("""{"rating_key":"6","rating_keys":["5",7,"7"," 8 "]}"""));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["5", "6", "7", "8"], Dequeued()!.RatingKeys);
    }

    [Theory]
    [InlineData("apply=false", false)]
    [InlineData("apply=False", false)]
    [InlineData("apply=true", true)]
    [InlineData("rating_key=5&apply=false", false)]
    public async Task TriggerApplyFalseQueuesADryRun(string query, bool apply)
    {
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&{query}");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(apply, (await Json(response)).GetProperty("apply").GetBoolean());
        Assert.Equal(apply, Dequeued()!.Apply);
    }

    [Theory]
    [InlineData("apply=maybe")]
    [InlineData("apply=")]
    [InlineData("apply=0")]
    [InlineData("apply=true&apply=false")]
    public async Task TriggerRejectsAnApplyValueThatIsNotABoolean(string query)
    {
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&{query}");

        await AssertError(response, HttpStatusCode.BadRequest, "invalid_apply");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerReportsACoalescedFullRunTruthfully()
    {
        var first = await Json(await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}"));
        var again = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}");

        Assert.True(first.GetProperty("queued").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        var body = await Json(again);
        Assert.False(body.GetProperty("queued").GetBoolean());
        Assert.True(body.GetProperty("coalesced").GetBoolean());
        Assert.Equal("full", body.GetProperty("scope").GetString());
        Assert.NotNull(Dequeued());
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerAnswers429WhenTheQueueIsFull()
    {
        FillTheQueue();

        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=5");

        await AssertError(response, HttpStatusCode.TooManyRequests, "queue_full");
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal(ReconcileWorker.MaxQueuedScopedRequests, _worker.Status.QueuedRequests);
    }

    [Fact]
    public async Task TriggerRejectsMoreRatingKeysThanARequestMayName()
    {
        var keys = Enumerable.Range(1, ReconcileWorker.MaxRatingKeysPerRequest + 1);
        var atLimit = JsonBody("{\"rating_keys\":[" + string.Join(',', keys.Take(ReconcileWorker.MaxRatingKeysPerRequest)) + "]}");
        var over = JsonBody("{\"rating_keys\":[" + string.Join(',', keys) + "]}");

        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: atLimit)).StatusCode);
        Assert.NotNull(Dequeued());
        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: over), HttpStatusCode.BadRequest, "too_many_rating_keys");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerAcceptsAnAdminApiKeyWithoutAToken()
    {
        var response = await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5", "admin");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = Dequeued()!;
        Assert.Equal(["5"], queued.RatingKeys);
        Assert.Equal("trigger_api_key", queued.Source);
    }

    // The admin identity may be a credential the browser sends by itself, so another site must not be able to use it.
    [Theory]
    [InlineData("Origin", "http://evil.example")]
    [InlineData("Referer", "http://evil.example/page")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    public async Task TriggerRefusesAnAdminIdentityFromAnotherSite(string header, string value)
    {
        var response = await Send(HttpMethod.Post, "/pxar/trigger", "admin", null, (header, value));

        await AssertError(response, HttpStatusCode.Forbidden, "cross_origin");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerAcceptsAnAdminIdentityFromItsOwnOrigin()
    {
        var response = await Send(
            HttpMethod.Post, "/pxar/trigger", "admin", null,
            ("Origin", "http://localhost"), ("Referer", "http://localhost/pxar"), ("Sec-Fetch-Site", "same-origin"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("trigger_api_key", Dequeued()!.Source);
    }

    [Fact]
    public async Task TheTokenBranchOfTheTriggerIsNotOriginChecked()
    {
        // Plex and Tautulli send no Origin; a caller that knows the secret is authorised whatever it sends.
        var response = await Send(
            HttpMethod.Post, $"/pxar/trigger?token={Token}", "admin", null,
            ("Origin", "http://evil.example"), ("Sec-Fetch-Site", "cross-site"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("trigger_token", Dequeued()!.Source);
    }

    [Fact]
    public async Task ANonAdminFromAnotherSiteIsStillToldItIsNotAnAdmin()
    {
        var response = await Send(HttpMethod.Post, "/pxar/trigger", "apikey", null, ("Origin", "http://evil.example"));

        await AssertError(response, HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task TriggerStopsReadingKeysOnceThereAreTooMany()
    {
        // The key after the limit is not a valid id. Reading stops before it, so the answer is about the count.
        var keys = Enumerable.Range(1, ReconcileWorker.MaxRatingKeysPerRequest + 1).Select(k => k.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var body = JsonBody("{\"rating_keys\":[" + string.Join(',', keys) + ",\"not-a-key\"]}");
        var query = string.Concat(keys.Select(k => "&rating_key=" + k)) + "&rating_key=not-a-key";

        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: body), HttpStatusCode.BadRequest, "too_many_rating_keys");
        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}{query}"), HttpStatusCode.BadRequest, "too_many_rating_keys");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task RepeatedKeysDoNotCountTowardsTheLimitAndKeepTheirFirstPlace()
    {
        var keys = Enumerable.Range(1, ReconcileWorker.MaxRatingKeysPerRequest).Select(k => k.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var body = JsonBody("{\"rating_keys\":[" + string.Join(',', keys.Concat(keys).Reverse()) + "]}");

        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&rating_key=7", content: body);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = Dequeued()!.RatingKeys!;
        Assert.Equal(ReconcileWorker.MaxRatingKeysPerRequest, queued.Count);
        Assert.Equal(["7", "200", "199"], queued.Take(3));
    }

    [Fact]
    public async Task TriggerRefusesAnAuthenticatedNonAdmin()
    {
        var response = await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5", "apikey");

        await AssertError(response, HttpStatusCode.Forbidden, "forbidden");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task ANonAdminWithTheTokenIsStillATokenCaller()
    {
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", "apikey");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("trigger_token", Dequeued()!.Source);
    }

    [Fact]
    public async Task TriggerWithNeitherApiKeyNorValidTokenIsUnauthorized()
    {
        await AssertError(await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5"), HttpStatusCode.Unauthorized, "unauthorized");
        await AssertError(await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5&token=nope"), HttpStatusCode.Unauthorized, "unauthorized");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task TriggerWithNoConfiguredTokenOnlyAcceptsAnAdminApiKey()
    {
        _config.WebhookToken = "";

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5&token=")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5", "apikey")).StatusCode);
        Assert.Null(Dequeued());
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, "/pxar/trigger?rating_key=5", "admin")).StatusCode);
    }

    // ---- QA hardening ----

    private sealed class ChunkedContent(byte[] bytes) : HttpContent
    {
        public ChunkedContent(string text)
            : this(Encoding.UTF8.GetBytes(text))
        {
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var chunk in bytes.Chunk(4096))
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
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: content);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["77"], Dequeued()!.RatingKeys);
    }

    [Fact]
    public async Task OversizedTriggerBodyIs413ByLengthAndWhenChunked()
    {
        var big = "{\"rating_key\":\"1\",\"pad\":\"" + new string('x', 1024 * 1024 + 10) + "\"}";
        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: JsonBody(big)),
            HttpStatusCode.RequestEntityTooLarge, "body_too_large");
        await AssertError(
            await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}", content: Chunked(big)),
            HttpStatusCode.RequestEntityTooLarge, "body_too_large");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task RepeatedTokenQueryValuesAreNotAuthorized()
    {
        var response = await Send(HttpMethod.Post, $"/pxar/trigger?token=wrong&token={Token}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(Dequeued());
        var none = await Send(HttpMethod.Post, "/pxar/trigger?token=wrong&token=also-wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        var both = await Send(HttpMethod.Post, $"/pxar/trigger?token={Token}&token={Token}");
        Assert.Equal(HttpStatusCode.Unauthorized, both.StatusCode);
    }

    [Theory]
    [InlineData("\"4\"", true)]
    [InlineData("\"abc\"", false)]
    [InlineData("-4", false)]
    [InlineData("4", true)]
    public async Task WebhookSectionIdIsParsedStrictly(string sectionJson, bool queued)
    {
        _rules.PlexSections = [4];
        var payload = "{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"9\",\"librarySectionID\":" + sectionJson + "}}";
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(queued, Dequeued() is not null);
    }

    [Fact]
    public async Task WebhookWithSectionsSetAndNoSectionIdIsIgnored()
    {
        _rules.PlexSections = [4];
        var payload = "{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"9\"}}";
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Null(Dequeued());
    }

    private static MultipartFormDataContent FormWithThumb(int thumbBytes)
    {
        var form = Form(Scrobble("media.scrobble", "555", 4));
        var jpeg = new ByteArrayContent(Enumerable.Range(0, thumbBytes).Select(i => (byte)(i * 31)).ToArray());
        jpeg.Headers.ContentType = new("image/jpeg");
        form.Add(jpeg, "thumb", "poster.jpg");
        return form;
    }

    [Fact]
    public async Task WebhookAcceptsABinaryThumbPartAndRejectsOversizedBodies()
    {
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: FormWithThumb(300 * 1024));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(["555"], Dequeued()!.RatingKeys);

        var rejected = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: FormWithThumb(3 * 1024 * 1024));
        await AssertError(rejected, HttpStatusCode.RequestEntityTooLarge, "body_too_large");
        Assert.Null(Dequeued());
    }

    [Theory]
    [InlineData(300 * 1024, HttpStatusCode.Accepted)]
    [InlineData(3 * 1024 * 1024, HttpStatusCode.RequestEntityTooLarge)]
    public async Task AChunkedWebhookBodyIsMeasuredWhileItIsRead(int thumbBytes, HttpStatusCode expected)
    {
        var form = FormWithThumb(thumbBytes);
        var chunked = new ChunkedContent(await form.ReadAsByteArrayAsync(Ct));
        chunked.Headers.ContentType = form.Headers.ContentType;
        Assert.Null(chunked.Headers.ContentLength);

        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: chunked);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.Accepted, Dequeued() is not null);
    }

    [Fact]
    public async Task AnOversizedPayloadFieldIs413()
    {
        var payload = "{\"event\":\"media.scrobble\",\"pad\":\"" + new string('x', 300 * 1024) + "\",\"Metadata\":{\"ratingKey\":\"9\"}}";

        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: Form(payload));

        await AssertError(response, HttpStatusCode.RequestEntityTooLarge, "body_too_large");
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task WebhookRejectsUrlEncodedBodies()
    {
        var content = new FormUrlEncodedContent([new("payload", Scrobble("media.scrobble", "555", 4))]);
        var response = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={Token}", content: content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(Dequeued());
    }

    // ---- read-only run API ----

    [Theory]
    [InlineData("/pxar/api/runs")]
    [InlineData("/pxar/api/runs/20260301T120000Z-abcdef")]
    public async Task RunApiRequiresAnAdmin(string url)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, url, "apikey")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, url + "?token=" + Token)).StatusCode);
    }

    [Fact]
    public async Task RunApiListsNothingBeforeTheFirstRun()
    {
        var response = await Send(HttpMethod.Get, "/pxar/api/runs", "admin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await Json(response)).GetProperty("runs").GetArrayLength());
    }

    [Fact]
    public async Task RunApiListsRunsAndReturnsOneWithItsRows()
    {
        _rules.PlexSections = [4];
        _h.NewWatch();
        var dry = await _runner.RunAsync(false, ct: Ct);
        var scoped = await _runner.RunAsync(false, scope: new RunScope(RatingKeys: new HashSet<string> { "rk1" }), ct: Ct);

        var list = await Send(HttpMethod.Get, "/pxar/api/runs", "admin");

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal("no-store", list.Headers.CacheControl?.ToString());
        var runs = (await Json(list)).GetProperty("runs").EnumerateArray().ToDictionary(r => r.GetProperty("runId").GetString()!);
        Assert.Equal(new[] { dry.RunId, scoped.RunId }.Order(), runs.Keys.Order());
        var listed = runs[dry.RunId];
        Assert.Equal("plan", listed.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("source").ValueKind);
        Assert.True(listed.GetProperty("full").GetBoolean());
        Assert.False(runs[scoped.RunId].GetProperty("full").GetBoolean());
        Assert.Equal("ok", listed.GetProperty("snapshot").GetString());
        Assert.Equal(1, listed.GetProperty("rows").GetInt32());
        Assert.Equal(1, listed.GetProperty("counts").GetProperty("dry_run").GetInt32());

        var detail = await Send(HttpMethod.Get, "/pxar/api/runs/" + dry.RunId, "admin");

        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal("no-store", detail.Headers.CacheControl?.ToString());
        var body = await Json(detail);
        Assert.Equal(dry.RunId, body.GetProperty("run").GetProperty("runId").GetString());
        var row = Assert.Single(body.GetProperty("rows").EnumerateArray());
        Assert.Equal("R2", row.GetProperty("rule").GetString());
        Assert.Equal("dry_run", row.GetProperty("status").GetString());
        Assert.Equal("rk1", row.GetProperty("ratingKey").GetString());
        Assert.Equal("1", row.GetProperty("fileId").GetString());
        Assert.True(row.TryGetProperty("releaseGroup", out _));
        Assert.True(row.TryGetProperty("anidbViewdate", out _));
        Assert.False(row.TryGetProperty("rating_key", out _));
    }

    [Fact]
    public async Task RunApiSaysWhatStartedARun()
    {
        _h.NewWatch();
        var run = await _runner.RunAsync(false, ct: Ct, source: RunSources.TriggerToken);

        var list = await Json(await Send(HttpMethod.Get, "/pxar/api/runs", "admin"));
        var detail = await Json(await Send(HttpMethod.Get, "/pxar/api/runs/" + run.RunId, "admin"));

        Assert.Equal("trigger_token", list.GetProperty("runs")[0].GetProperty("source").GetString());
        Assert.Equal("trigger_token", detail.GetProperty("run").GetProperty("source").GetString());
    }

    [Fact]
    public void TheRunSourcesAreTheRecordedWireValues()
    {
        Assert.Equal(
            ["poll", "shoko_event", "plex_webhook", "trigger_token", "trigger_api_key", "web_ui", "scheduled_action", "recheck", "quick_action"],
            new[]
            {
                RunSources.Poll, RunSources.ShokoEvent, RunSources.PlexWebhook, RunSources.TriggerToken,
                RunSources.TriggerApiKey, RunSources.WebUi, RunSources.ScheduledAction, RunSources.Recheck,
                RunSources.QuickAction,
            });
        foreach (var source in typeof(RunSources).GetFields().Select(f => (string)f.GetRawConstantValue()!))
            Assert.NotEqual(source, PxarLabels.ForSource(source)); // each has words on the pages
    }

    [Theory]
    [InlineData("20260301T120000Z-abcdef")]
    [InlineData("not-a-run-id")]
    [InlineData("..%2F..%2Fledger")]
    public async Task RunApiAnswers404ForAnUnknownOrMalformedId(string id) =>
        await AssertError(await Send(HttpMethod.Get, "/pxar/api/runs/" + id, "admin"), HttpStatusCode.NotFound, "run_not_found");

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
    public async Task HealthzIsOkWhileTheWorkerWaitsForShoko()
    {
        _worker.Update(s => s with { LoopRunning = true, Heartbeat = DateTimeOffset.UtcNow, LastStatus = WorkerStatus.Waiting });

        var response = await _client.GetAsync("/pxar/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("waiting", body.GetProperty("status").GetString());
        Assert.Equal(0, body.GetProperty("failedRuns").GetInt32());
    }

    [Fact]
    public async Task HealthzIsUnavailableOnceShokoFailedToStart()
    {
        _worker.Update(s => s with
        {
            LoopRunning = true,
            Heartbeat = DateTimeOffset.UtcNow,
            ConsecutiveFailures = 1,
            LastStatus = "error:StartupFailedException",
            StartupFailed = true,
        });

        var response = await _client.GetAsync("/pxar/healthz", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("Shoko failed to start; the plugin does not run", body.GetProperty("unhealthy").GetString());
        Assert.Equal("ok", body.GetProperty("loop").GetString());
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
            LastError = "Plex answered 503 for http://plex.internal:32400",
        });

        var response = await _client.GetAsync("/pxar/healthz", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("plex.internal", text); // the anonymous route does not carry the error detail
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal("ok", body.GetProperty("loop").GetString());
        Assert.Equal(3, body.GetProperty("failedRuns").GetInt32());
        Assert.Contains("3 consecutive failed runs", body.GetProperty("unhealthy").GetString());
    }

    [Theory]
    [InlineData(600, 0, 10, HttpStatusCode.ServiceUnavailable)] // the setting was raised after start: the loop still allows 5 minutes
    [InlineData(0, 15, 20, HttpStatusCode.OK)] // the setting was turned off after start: the loop still polls every 15
    public async Task HealthzUsesThePollIntervalTheLoopRunsWith(int configured, int effective, int beatAgeMinutes, HttpStatusCode expected)
    {
        _config.PollMinutes = configured;
        _worker.Update(s => s with
        {
            LoopRunning = true,
            EffectivePollMinutes = effective,
            Heartbeat = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(beatAgeMinutes),
        });

        Assert.Equal(expected, (await _client.GetAsync("/pxar/healthz", Ct)).StatusCode);
    }

    [Fact]
    public async Task HealthzAnswersWhileTheSettingsCannotBeLoaded()
    {
        _settings.Throw = new InvalidOperationException("stored configuration is invalid");
        _worker.Update(s => s with { LoopRunning = true, EffectivePollMinutes = 0, Heartbeat = DateTimeOffset.UtcNow });

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/pxar/healthz", Ct)).StatusCode);
    }

    [Theory]
    [InlineData("/pxar/webhook/plex?token=hook-secret", null)]
    [InlineData("/pxar/webhook/plex", null)]
    [InlineData("/pxar/trigger?token=hook-secret", null)]
    [InlineData("/pxar/trigger", null)]
    [InlineData("/pxar/trigger", "admin")]
    public async Task TheWebhookAndTheTriggerAnswer503WhileTheSettingsCannotBeLoaded(string url, string? auth)
    {
        _settings.Throw = new InvalidOperationException("stored configuration is invalid: private detail");

        var r = await Send(HttpMethod.Post, url, auth, Form(Scrobble("media.scrobble", "5", 4)));

        await AssertError(r, HttpStatusCode.ServiceUnavailable, "settings_unavailable");
        var body = await r.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("private detail", body);
        Assert.DoesNotContain("InvalidOperationException", body);
        Assert.DoesNotContain(Token, body);
        Assert.Null(Dequeued());
    }

    [Fact]
    public async Task AnUnlinkThatCannotBeSavedIsAJsonErrorAndKeepsTheToken()
    {
        _config.PlexToken = "linked-token";
        _settings.UpdateThrow = new InvalidOperationException("disk is read-only");

        var r = await Send(HttpMethod.Post, "/pxar/auth/plex/unlink", "admin");

        await AssertError(r, HttpStatusCode.InternalServerError, "settings_not_saved");
        Assert.DoesNotContain("disk is read-only", await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal("linked-token", _config.PlexToken);
        // Nothing changed here, so plex.tv is not asked to sign the token out.
        Assert.Empty(_oauth.SignOuts);
    }

    [Fact]
    public async Task ALinkWhoseTokenCannotBeSavedIsAJsonErrorAndStaysPending()
    {
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/pxar/auth/plex/start", "admin")).StatusCode);
        _oauth.PollToken = "approved-token";
        _settings.UpdateThrow = new InvalidOperationException("disk is read-only");

        var r = await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");

        await AssertError(r, HttpStatusCode.InternalServerError, "settings_not_saved");
        var body = await r.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("disk is read-only", body);
        Assert.DoesNotContain("approved-token", body);
        Assert.Equal("", _config.PlexToken);

        _settings.UpdateThrow = null;
        var again = await Send(HttpMethod.Post, "/pxar/auth/plex/poll?pinId=99", "admin");
        Assert.True((await Json(again)).GetProperty("linked").GetBoolean());
        Assert.Equal("approved-token", _config.PlexToken);
    }

    [Fact]
    public async Task HealthzIsStaleWhenTheHeartbeatIsOld()
    {
        _worker.Update(s => s with
        {
            LoopRunning = true,
            EffectivePollMinutes = 15,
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

    [Theory]
    [InlineData(SnapshotState.Ok, "ok")]
    [InlineData(SnapshotState.Stale, "stale")]
    [InlineData(SnapshotState.Unavailable, "unavailable")]
    public void TheSnapshotIsReportedByItsWireValue(SnapshotState state, string expected)
    {
        var run = new RunResult("20260101T120000Z-abcdef", new Dictionary<string, int>(), "/tmp/r.csv", state);
        Assert.Equal(state.Value(), expected);
        Assert.Equal(expected, PxarHealth.Evaluate(Beating(TimeSpan.Zero) with { LastRun = run }, 15, Now).Snapshot);
    }

    [Fact]
    public void ANotConfiguredWorkerIsHealthyAndSaysSo()
    {
        var report = PxarHealth.Evaluate(
            Beating(TimeSpan.Zero) with { LastStatus = WorkerStatus.NotConfigured, LastRunAt = Now }, 15, Now);
        Assert.True(report.Ok);
        Assert.Equal("not_configured", report.Status);
        Assert.Null(report.Snapshot);
    }
}
