using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PlexOAuthClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var (status, body) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static (PlexOAuthClient Client, StubHandler Handler) Make(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new StubHandler(_ => (status, body));
        return (new PlexOAuthClient(new HttpClient(handler)), handler);
    }

    [Fact]
    public async Task StartPinPostsStrongPinWithHeadersAndBuildsAuthUrl()
    {
        var (client, handler) = Make("""{"id":4242,"code":"AB12"}""");

        // A character that must be escaped in the address. A space would do too, but it is refused as a header value.
        var pin = await client.StartPinAsync("cid+1", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://plex.tv/api/v2/pins?strong=true", request.RequestUri!.ToString());
        Assert.Equal("application/json", request.Headers.Accept.ToString());
        Assert.Equal("Shoko Plex Reconciler", request.Headers.GetValues("X-Plex-Product").Single());
        Assert.Equal("cid+1", request.Headers.GetValues("X-Plex-Client-Identifier").Single());
        Assert.False(request.Headers.Contains("X-Plex-Token"));
        Assert.Equal(4242, pin.PinId);
        Assert.Equal("AB12", pin.Code);
        Assert.Equal(
            "https://app.plex.tv/auth#?clientID=cid%2B1&code=AB12&context%5Bdevice%5D%5Bproduct%5D=Shoko%20Plex%20Reconciler",
            pin.AuthUrl);
    }

    [Fact]
    public void AuthUrlMatchesTheSpecShapeForPlainIds() =>
        Assert.Equal(
            "https://app.plex.tv/auth#?clientID=abc&code=XYZ&context%5Bdevice%5D%5Bproduct%5D=Shoko%20Plex%20Reconciler",
            PlexOAuthClient.BuildAuthUrl("abc", "XYZ"));

    [Fact]
    public async Task PollReturnsNullWhilePendingAndTokenOnceLinked()
    {
        var (pending, _) = Make("""{"id":7,"code":"C","authToken":null}""");
        Assert.Null(await pending.PollPinAsync(7, "cid", TestContext.Current.CancellationToken));

        var (linked, handler) = Make("""{"id":7,"code":"C","authToken":"tok-123"}""");
        Assert.Equal("tok-123", await linked.PollPinAsync(7, "cid", TestContext.Current.CancellationToken));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://plex.tv/api/v2/pins/7", request.RequestUri!.ToString());
        Assert.Equal("cid", request.Headers.GetValues("X-Plex-Client-Identifier").Single());
    }

    [Fact]
    public async Task PollOfAPinPlexNoLongerKnowsThrowsPinExpired()
    {
        var (client, _) = Make("""{"errors":[{"code":1020,"message":"Code not found or expired"}]}""", HttpStatusCode.NotFound);

        var ex = await Assert.ThrowsAsync<PlexPinExpiredException>(
            () => client.PollPinAsync(7, "cid", TestContext.Current.CancellationToken));

        Assert.IsAssignableFrom<PlexException>(ex);
        Assert.Equal("plex.tv GET api/v2/pins/7 failed with HTTP 404", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task PollFailuresOtherThan404AreNotPinExpired(HttpStatusCode status)
    {
        var (client, _) = Make("{}", status);

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.PollPinAsync(7, "cid", TestContext.Current.CancellationToken));

        Assert.IsNotType<PlexPinExpiredException>(ex);
    }

    [Fact]
    public async Task A404OutsideThePinPollIsAPlainFailure()
    {
        var (client, _) = Make("{}", HttpStatusCode.NotFound);

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync("tok", "cid", TestContext.Current.CancellationToken));

        Assert.IsNotType<PlexPinExpiredException>(ex);
    }

    [Fact]
    public async Task StartPinReturnsTheExpiryPlexSupplies()
    {
        var (client, _) = Make("""{"id":1,"code":"C","expiresIn":1800,"expiresAt":"2026-03-01T12:30:00Z"}""");

        var pin = await client.StartPinAsync("cid", TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.FromMinutes(30), pin.ExpiresIn);
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 12, 30, 0, TimeSpan.Zero), pin.ExpiresAt);
    }

    [Theory]
    [InlineData("""{"id":1,"code":"C"}""")]
    [InlineData("""{"id":1,"code":"C","expiresIn":"soon","expiresAt":42}""")]
    [InlineData("""{"id":1,"code":"C","expiresIn":-5,"expiresAt":"not a date"}""")]
    [InlineData("""{"id":1,"code":"C","expiresIn":null,"expiresAt":null}""")]
    public async Task StartPinWithoutAUsableExpiryStillStarts(string body)
    {
        var (client, _) = Make(body);

        var pin = await client.StartPinAsync("cid", TestContext.Current.CancellationToken);

        Assert.Equal(1, pin.PinId);
        Assert.Null(pin.ExpiresIn);
        Assert.Null(pin.ExpiresAt);
    }

    [Fact]
    public async Task ResourcesSendTokenAndKeepOnlyServers()
    {
        var (client, handler) = Make("""
            [
              {"name":"Home","provides":"server","owned":true,"connections":[
                {"uri":"http://10.0.0.2:32400","local":true},
                {"uri":"https://relay.plex.direct:443","local":false}]},
              {"name":"Phone","provides":"player,client","owned":true,"connections":[{"uri":"http://10.0.0.9","local":true}]},
              {"name":"Both","provides":"client, server","owned":true,"connections":[]}
            ]
            """);

        var servers = await client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://plex.tv/api/v2/resources?includeHttps=1&includeRelay=1", request.RequestUri!.ToString());
        Assert.Equal("secret-token", request.Headers.GetValues("X-Plex-Token").Single());
        Assert.Equal(["Home", "Both"], servers.Select(s => s.Name));
        Assert.Equal(
            [new PlexServerConnection("http://10.0.0.2:32400", true), new PlexServerConnection("https://relay.plex.direct:443", false)],
            servers[0].Connections);
    }

    [Fact]
    public async Task AConnectionSaysWhetherItsAddressIsPlainHttp()
    {
        var (client, _) = Make("""
            [
              {"name":"Home","provides":"server","owned":true,"connections":[
                {"uri":"http://10.0.0.2:32400","local":true},
                {"uri":"HTTP://203.0.113.7:32400","local":false},
                {"uri":"https://10-0-0-2.abc.plex.direct:32400","local":true},
                {"uri":"https://relay.plex.direct:443","local":false}]}
            ]
            """);

        var servers = await client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken);

        Assert.Equal(
            [(true, true), (true, false), (false, true), (false, false)],
            Assert.Single(servers).Connections.Select(c => (c.PlainHttp, c.Local)));
    }

    [Fact]
    public async Task ResourcesLeaveOutServersTheAccountDoesNotOwn()
    {
        // The account token goes to whichever server is picked, so a server shared by someone else must not be offered.
        var (client, _) = Make("""
            [
              {"name":"Mine","provides":"server","owned":true,"connections":[{"uri":"http://10.0.0.2:32400","local":true}]},
              {"name":"Shared","provides":"server","owned":false,"connections":[{"uri":"https://friend.example:32400","local":false}]},
              {"name":"NoOwnedField","provides":"server","connections":[{"uri":"https://unknown.example:32400","local":false}]},
              {"name":"OwnedAsText","provides":"server","owned":"true","connections":[]},
              {"name":"OwnedAsNumber","provides":"server","owned":1,"connections":[]},
              {"name":"OwnedNull","provides":"server","owned":null,"connections":[]}
            ]
            """);

        var servers = await client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken);

        Assert.Equal(["Mine"], servers.Select(s => s.Name));
    }

    [Theory]
    [InlineData("""{"id":"123","code":"AB12"}""")]
    [InlineData("""{"id":null,"code":"AB12"}""")]
    [InlineData("""{"id":1.5,"code":"AB12"}""")]
    [InlineData("""{"id":true,"code":"AB12"}""")]
    [InlineData("""{"code":"AB12"}""")]
    [InlineData("""{"id":7}""")]
    [InlineData("""{"id":7,"code":""}""")]
    [InlineData("""[1]""")]
    public async Task StartPinRejectsAnUnexpectedPayloadWithAPlexException(string body)
    {
        var (client, _) = Make(body);
        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.StartPinAsync("cid", TestContext.Current.CancellationToken));
        Assert.Contains("unexpected payload", ex.Message);
    }

    [Fact]
    public async Task HttpErrorsThrowWithoutLeakingTheToken()
    {
        var (client, _) = Make("nope", HttpStatusCode.Unauthorized);
        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken));
        Assert.DoesNotContain("secret-token", ex.Message);
        Assert.Contains("401", ex.Message);
        Assert.Equal((PlexFailureKind.TokenRejected, 401), (ex.Kind, ex.StatusCode));
    }

    // ---- sign-out (G-X1) -----------------------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.OK, "not json {")]
    public async Task SignOutSendsADeleteWithTheTokenInAHeaderAndNothingInTheAddress(HttpStatusCode status, string body)
    {
        var (client, handler) = Make(body, status);

        // A stored token may carry a space or a line break around it.
        await client.SignOutAsync(" secret-token\n", "cid", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("https://plex.tv/api/v2/users/signout", request.RequestUri!.ToString());
        Assert.Equal("", request.RequestUri.Query);
        Assert.Null(request.Content);
        Assert.Equal("secret-token", request.Headers.GetValues("X-Plex-Token").Single());
        Assert.Equal("cid", request.Headers.GetValues("X-Plex-Client-Identifier").Single());
        Assert.Equal("Shoko Plex Reconciler", request.Headers.GetValues("X-Plex-Product").Single());
        Assert.Equal("application/json", request.Headers.Accept.ToString());
    }

    // plex.tv answers 401 for a token it does not accept: there is nothing left to sign out.
    [Fact]
    public async Task SignOutOfATokenPlexNoLongerAcceptsIsDone()
    {
        var (client, handler) = Make(
            """{"errors":[{"code":1001,"message":"User could not be authenticated"}]}""", HttpStatusCode.Unauthorized);

        await client.SignOutAsync("secret-token", "cid", TestContext.Current.CancellationToken);

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, 500)]
    [InlineData(HttpStatusCode.TooManyRequests, 429)]
    [InlineData(HttpStatusCode.Forbidden, 403)]
    [InlineData(HttpStatusCode.NotFound, 404)]
    [InlineData(HttpStatusCode.Found, 302)]
    public async Task ASignOutPlexRefusesThrowsWithTheStatusAndWithoutTheToken(HttpStatusCode status, int code)
    {
        var (client, _) = Make("secret-token", status);

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.SignOutAsync("secret-token", "cid", TestContext.Current.CancellationToken));

        Assert.Equal($"plex.tv DELETE api/v2/users/signout failed with HTTP {code}", ex.Message);
        Assert.Equal(code, ex.StatusCode);
        Assert.IsNotType<PlexPinExpiredException>(ex);
    }

    [Fact]
    public async Task ASignOutThatTimesOutIsAPlexExceptionWithoutTheToken()
    {
        var client = new PlexOAuthClient(new HttpClient(new ThrowingHandler(new TaskCanceledException("gave up on secret-token"))));

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.SignOutAsync("secret-token", "cid", TestContext.Current.CancellationToken));

        Assert.Equal("plex.tv DELETE api/v2/users/signout timed out", ex.Message);
        Assert.Equal(PlexFailureKind.NoAnswer, ex.Kind);
    }

    [Fact]
    public async Task ASignOutThatGetsNoAnswerIsAPlexExceptionWithoutTheToken()
    {
        var client = new PlexOAuthClient(new HttpClient(new ThrowingHandler(new HttpRequestException("reset secret-token"))));

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.SignOutAsync("secret-token", "cid", TestContext.Current.CancellationToken));

        Assert.Equal("plex.tv DELETE api/v2/users/signout failed (HttpRequestException)", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("tok\nX-Evil: 1")]
    public async Task ASignOutWithoutAUsableTokenSendsNothing(string token)
    {
        var (client, handler) = Make("", HttpStatusCode.NoContent);

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.SignOutAsync(token, "cid", TestContext.Current.CancellationToken));

        Assert.DoesNotContain("X-Evil", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AHandBuiltHttpClientIsLeftUnchangedAndStillReachesPlexTv()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, """{"id":1,"code":"C"}"""));
        using var http = new HttpClient(handler);

        await new PlexOAuthClient(http).StartPinAsync("cid", TestContext.Current.CancellationToken);

        Assert.Null(http.BaseAddress);
        Assert.Equal("plex.tv", Assert.Single(handler.Requests).RequestUri!.Host);
    }

    [Fact]
    public async Task RedirectResponsesThrowWithTheStatus()
    {
        var (client, handler) = Make("", HttpStatusCode.Found);
        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken));
        Assert.Equal("plex.tv GET api/v2/resources failed with HTTP 302", ex.Message);
        Assert.Equal((PlexFailureKind.Redirect, 302), (ex.Kind, ex.StatusCode));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RegisteredClientDoesNotFollowRedirectsSoTheTokenStaysWithPlexTv()
    {
        await using var server = new RedirectingServer();
        var services = new ServiceCollection();
        services.AddPlexOAuthClient().ConfigureHttpClient(http => http.BaseAddress = new Uri(server.BaseUrl + "/"));
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IPlexOAuthClient>();

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken));

        Assert.Equal("plex.tv GET api/v2/resources failed with HTTP 302", ex.Message);
        var head = Assert.Single(server.RequestHeads);
        Assert.StartsWith("GET /api/v2/resources?", head);
    }

    private sealed class OversizedHandler(long length, bool declaredLength) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ZeroContent(length, declaredLength) });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARegisteredClientRefusesAResponseBodyOver4MiBAsAPlexException(bool declaredLength)
    {
        Assert.Equal(4L * 1024 * 1024, PlexOAuthClient.MaxResponseBytes);
        var handler = new OversizedHandler(PlexOAuthClient.MaxResponseBytes + 1, declaredLength);
        var services = new ServiceCollection();
        services.AddPlexOAuthClient().ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IPlexOAuthClient>();

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken));

        Assert.Equal("plex.tv GET api/v2/resources failed (HttpRequestException)", ex.Message);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class ThrowingHandler(Exception error) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw error;
        }
    }

    [Fact]
    public async Task IoFailuresBecomePlexExceptionsWithoutTheToken()
    {
        var client = new PlexOAuthClient(new HttpClient(new ThrowingHandler(new IOException("reset secret-token"))));
        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken));
        Assert.DoesNotContain("secret-token", ex.Message);
    }

    [Fact]
    public async Task InvalidJsonBecomesAPlexException()
    {
        var (client, _) = Make("not json {");
        await Assert.ThrowsAsync<PlexException>(
            () => client.StartPinAsync("cid", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("cid\r\nX-Evil: 1", "tok")]
    [InlineData("cid", "tok\nX-Evil: 1")]
    public async Task HeaderNewlinesAreRejectedBeforeAnyRequest(string clientId, string token)
    {
        var handler = new ThrowingHandler(new IOException());
        var client = new PlexOAuthClient(new HttpClient(handler));
        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync(token, clientId, TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.Calls);
        Assert.DoesNotContain("tok", ex.Message.Replace("token", ""));
    }

    [Theory]
    [InlineData("cid 1", "tok")]
    [InlineData("cïd", "tok")]
    [InlineData("cid\u007f", "tok")]
    [InlineData("cid", "tok en")]
    [InlineData("cid", "tök")]
    [InlineData("cid", "tok\u0000")]
    [InlineData("cid", "tok\ten")]
    public async Task ACharacterOutsidePrintableAsciiInTheClientIdentifierOrTokenIsRejectedBeforeAnyRequest(string clientId, string token)
    {
        var handler = new ThrowingHandler(new IOException());
        var client = new PlexOAuthClient(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync(token, clientId, TestContext.Current.CancellationToken));

        Assert.Equal("plex.tv GET api/v2/resources failed: invalid client identifier or token", ex.Message);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task AClientIdentifierOutsidePrintableAsciiIsRejectedWhenStartingAPin()
    {
        var handler = new ThrowingHandler(new IOException());
        var client = new PlexOAuthClient(new HttpClient(handler));

        await Assert.ThrowsAsync<PlexException>(() => client.StartPinAsync("cid 1", TestContext.Current.CancellationToken));

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task WhitespaceAroundTheClientIdentifierAndTokenIsTrimmedNotRefused()
    {
        var (client, handler) = Make("[]");

        await client.GetResourcesAsync(" secret-token\n", " cid ", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("secret-token", request.Headers.GetValues("X-Plex-Token").Single());
        Assert.Equal("cid", request.Headers.GetValues("X-Plex-Client-Identifier").Single());
    }
}
