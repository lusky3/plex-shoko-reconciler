using Microsoft.AspNetCore.Http;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class SameOriginTests
{
    private static HttpRequest Request(
        string host = "shoko.lan:8111", string? origin = null, string? referer = null, string? fetchSite = null, string scheme = "http")
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = scheme;
        request.Host = new HostString(host);
        if (origin is not null)
            request.Headers.Origin = origin;
        if (referer is not null)
            request.Headers.Referer = referer;
        if (fetchSite is not null)
            request.Headers["Sec-Fetch-Site"] = fetchSite;
        return request;
    }

    [Fact]
    public void ARequestWithoutOriginHeadersPasses() => Assert.True(SameOrigin.IsSameOrigin(Request()));

    [Theory]
    [InlineData("http://shoko.lan:8111", null)]
    [InlineData("HTTP://SHOKO.LAN:8111", null)]
    [InlineData(null, "http://shoko.lan:8111/pxar")]
    [InlineData("http://shoko.lan:8111", "http://shoko.lan:8111/pxar")]
    public void TheRequestsOwnOriginPasses(string? origin, string? referer) =>
        Assert.True(SameOrigin.IsSameOrigin(Request(origin: origin, referer: referer)));

    [Theory]
    [InlineData("http://evil.example", null)]
    [InlineData("null", null)]
    [InlineData("", null)]
    [InlineData("ftp://shoko.lan:8111", null)]
    [InlineData("http://shoko.lan:9999", null)]
    [InlineData("http://shoko.lan", null)]
    [InlineData(null, "http://evil.example/page")]
    [InlineData("http://shoko.lan:8111", "http://evil.example/page")]
    public void AnotherOriginIsRefused(string? origin, string? referer) =>
        Assert.False(SameOrigin.IsSameOrigin(Request(origin: origin, referer: referer)));

    [Fact]
    public void AHostWithoutAPortMatchesTheSchemeDefaultPort()
    {
        Assert.True(SameOrigin.IsSameOrigin(Request(host: "shoko.lan", origin: "http://shoko.lan")));
        Assert.True(SameOrigin.IsSameOrigin(Request(host: "shoko.lan", origin: "https://shoko.lan")));
        Assert.False(SameOrigin.IsSameOrigin(Request(host: "shoko.lan", origin: "http://shoko.lan:8111")));
    }

    // A page served over plain http on the same host and port is another origin, and anyone on the network can forge it.
    [Theory]
    [InlineData("shoko.lan", "http://shoko.lan", null)]
    [InlineData("shoko.lan", "HTTP://SHOKO.LAN", null)]
    [InlineData("shoko.lan", null, "http://shoko.lan/pxar")]
    [InlineData("shoko.lan", "https://shoko.lan", "http://shoko.lan/pxar")]
    [InlineData("shoko.lan", "http://shoko.lan", "https://shoko.lan/pxar")]
    [InlineData("shoko.lan:8111", "http://shoko.lan:8111", null)]
    [InlineData("shoko.lan:8111", null, "http://shoko.lan:8111/pxar")]
    public void AnHttpOriginIsRefusedWhenTheRequestArrivedOverHttps(string host, string? origin, string? referer) =>
        Assert.False(SameOrigin.IsSameOrigin(Request(host, origin, referer, scheme: "https")));

    [Theory]
    [InlineData("shoko.lan", "https://shoko.lan", null)]
    [InlineData("shoko.lan", "https://shoko.lan:443", "https://shoko.lan/pxar")]
    [InlineData("shoko.lan:8111", "https://shoko.lan:8111", "https://shoko.lan:8111/pxar")]
    [InlineData("shoko.lan:8111", null, null)]
    public void AnHttpsRequestFromItsOwnOriginPasses(string host, string? origin, string? referer) =>
        Assert.True(SameOrigin.IsSameOrigin(Request(host, origin, referer, scheme: "https")));

    // Behind a proxy that ends TLS the request arrives over http while the browser's origin says https.
    [Theory]
    [InlineData("https://shoko.lan:8111", null)]
    [InlineData(null, "https://shoko.lan:8111/pxar")]
    [InlineData("https://shoko.lan:8111", "https://shoko.lan:8111/pxar")]
    public void AnHttpRequestIsStillCheckedOnHostAndPortOnly(string? origin, string? referer) =>
        Assert.True(SameOrigin.IsSameOrigin(Request(origin: origin, referer: referer)));

    [Theory]
    [InlineData("cross-site", false)]
    [InlineData("CROSS-SITE", false)]
    [InlineData("same-origin", true)]
    [InlineData("same-site", true)]
    [InlineData("none", true)]
    public void SecFetchSiteCrossSiteIsRefused(string fetchSite, bool allowed) =>
        Assert.Equal(allowed, SameOrigin.IsSameOrigin(Request(fetchSite: fetchSite)));

    [Fact]
    public void CrossSiteIsRefusedEvenWithAMatchingOrigin() =>
        Assert.False(SameOrigin.IsSameOrigin(Request(origin: "http://shoko.lan:8111", fetchSite: "cross-site")));
}
