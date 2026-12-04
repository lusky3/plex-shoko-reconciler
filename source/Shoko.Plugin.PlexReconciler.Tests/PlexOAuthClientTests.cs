using System.Net;
using System.Text;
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

        var pin = await client.StartPinAsync("cid 1", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://plex.tv/api/v2/pins?strong=true", request.RequestUri!.ToString());
        Assert.Equal("application/json", request.Headers.Accept.ToString());
        Assert.Equal("Shoko Plex Reconciler", request.Headers.GetValues("X-Plex-Product").Single());
        Assert.Equal("cid 1", request.Headers.GetValues("X-Plex-Client-Identifier").Single());
        Assert.False(request.Headers.Contains("X-Plex-Token"));
        Assert.Equal(4242, pin.PinId);
        Assert.Equal("AB12", pin.Code);
        Assert.Equal(
            "https://app.plex.tv/auth#?clientID=cid%201&code=AB12&context%5Bdevice%5D%5Bproduct%5D=Shoko%20Plex%20Reconciler",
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
    public async Task ResourcesSendTokenAndKeepOnlyServers()
    {
        var (client, handler) = Make("""
            [
              {"name":"Home","provides":"server","connections":[
                {"uri":"http://10.0.0.2:32400","local":true},
                {"uri":"https://relay.plex.direct:443","local":false}]},
              {"name":"Phone","provides":"player,client","connections":[{"uri":"http://10.0.0.9","local":true}]},
              {"name":"Both","provides":"client, server","connections":[]}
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
    public async Task HttpErrorsThrowWithoutLeakingTheToken()
    {
        var (client, _) = Make("nope", HttpStatusCode.Unauthorized);
        var ex = await Assert.ThrowsAsync<PlexException>(
            () => client.GetResourcesAsync("secret-token", "cid", TestContext.Current.CancellationToken));
        Assert.DoesNotContain("secret-token", ex.Message);
        Assert.Contains("401", ex.Message);
    }
}
