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
    [InlineData(null, "x", false)]
    [InlineData("tökén", "tökén", true)]
    public void ComparesExactlyAndNeverMatchesAnEmptySecret(string? expected, string? provided, bool match) =>
        Assert.Equal(match, TokenGuard.Matches(expected, provided));
}
