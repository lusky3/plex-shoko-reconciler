using Microsoft.AspNetCore.Http;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class SameOriginTests
{
    private static HttpRequest Request(string host = "shoko.lan:8111", string? origin = null, string? referer = null, string? fetchSite = null)
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = "http";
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
