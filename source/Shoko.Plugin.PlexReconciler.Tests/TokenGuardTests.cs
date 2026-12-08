using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class TokenGuardTests
{
    [Theory]
    [InlineData("s3cret", "s3cret", true)]
    [InlineData("s3cret", "S3cret", false)]
    [InlineData("s3cret", "s3cre", false)]
    [InlineData("s3cret", "s3cretX", false)]
    [InlineData("s3cret", "", false)]
    [InlineData("s3cret", null, false)]
    [InlineData("", "", false)]
    [InlineData(" ", " ", false)]
    [InlineData("\t \n", "\t \n", false)]
    [InlineData(null, "x", false)]
    [InlineData("tökén", "tökén", true)]
    public void ComparesExactlyAndNeverMatchesAnEmptySecret(string? expected, string? provided, bool match) =>
        Assert.Equal(match, TokenGuard.Matches(expected, provided));

    private static HttpRequest Request(string[]? query = null, string[]? header = null)
    {
        var request = new DefaultHttpContext().Request;
        if (query is not null)
            request.QueryString = QueryString.Create(query.Select(v => new KeyValuePair<string, string?>(TokenGuard.QueryName, v)));
        if (header is not null)
            request.Headers[TokenGuard.HeaderName] = new StringValues(header);
        return request;
    }

    [Fact]
    public void TheNamesAreTheDocumentedOnes()
    {
        Assert.Equal("token", TokenGuard.QueryName);
        Assert.Equal("X-Pxar-Token", TokenGuard.HeaderName);
    }

    [Fact]
    public void AcceptsTheSecretInTheQueryOrInTheHeader()
    {
        Assert.True(TokenGuard.Matches("s3cret", Request(query: ["s3cret"])));
        Assert.True(TokenGuard.Matches("s3cret", Request(header: ["s3cret"])));
        Assert.True(TokenGuard.Matches("s3cret", Request(query: ["s3cret"], header: ["s3cret"])));
    }

    [Fact]
    public void RejectsAMissingOrWrongSecret()
    {
        Assert.False(TokenGuard.Matches("s3cret", Request()));
        Assert.False(TokenGuard.Matches("s3cret", Request(query: ["nope"])));
        Assert.False(TokenGuard.Matches("s3cret", Request(header: ["nope"])));
        Assert.False(TokenGuard.Matches("s3cret", Request(query: [""])));
    }

    [Fact]
    public void RejectsRepeatedValuesEvenWhenOneIsRight()
    {
        Assert.False(TokenGuard.Matches("s3cret", Request(query: ["nope", "s3cret"])));
        Assert.False(TokenGuard.Matches("s3cret", Request(query: ["s3cret", "s3cret"])));
        Assert.False(TokenGuard.Matches("s3cret", Request(header: ["s3cret", "nope"])));
    }

    [Fact]
    public void RejectsARightSecretSentBesideAWrongOne()
    {
        Assert.False(TokenGuard.Matches("s3cret", Request(query: ["nope"], header: ["s3cret"])));
        Assert.False(TokenGuard.Matches("s3cret", Request(query: ["s3cret"], header: ["nope"])));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void AnEmptySecretNeverMatchesARequest(string? expected)
    {
        Assert.False(TokenGuard.Matches(expected, Request()));
        Assert.False(TokenGuard.Matches(expected, Request(query: [""])));
        Assert.False(TokenGuard.Matches(expected, Request(header: [""])));
    }
}
