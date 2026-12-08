using Microsoft.Extensions.Time.Testing;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PxarSessionStoreTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void TokensAreDistinctAndLongEnoughToBeUnguessable()
    {
        var sessions = new PxarSessions(_time);

        var tokens = Enumerable.Range(0, 20).Select(_ => sessions.Create()).ToList();

        Assert.Equal(20, tokens.Distinct().Count());
        Assert.All(tokens, token => Assert.True(token.Length >= 43, token));
        Assert.All(tokens, token => Assert.Matches("^[A-Za-z0-9_-]+$", token));
    }

    [Fact]
    public void ASessionEndsAfterTheIdleTimeout()
    {
        var sessions = new PxarSessions(_time);
        var token = sessions.Create();

        _time.Advance(PxarSessions.IdleTimeout - TimeSpan.FromSeconds(1));
        Assert.True(sessions.IsValid(token));

        // the check above counted as use, so the clock starts again from there
        _time.Advance(PxarSessions.IdleTimeout);
        Assert.False(sessions.IsValid(token));
    }

    [Fact]
    public void UseKeepsASessionAliveButNeverPastTheMaximumAge()
    {
        var sessions = new PxarSessions(_time);
        var token = sessions.Create();

        for (var elapsed = TimeSpan.Zero; elapsed + PxarSessions.IdleTimeout / 2 < PxarSessions.MaxAge; elapsed += PxarSessions.IdleTimeout / 2)
        {
            _time.Advance(PxarSessions.IdleTimeout / 2);
            Assert.True(sessions.IsValid(token));
        }

        _time.Advance(PxarSessions.MaxAge);
        Assert.False(sessions.IsValid(token));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-session")]
    public void UnknownOrEmptyTokensAreNotValid(string? token) =>
        Assert.False(new PxarSessions(_time).IsValid(token));

    [Fact]
    public void ThePastCapEvictsTheOldestSessionsFirst()
    {
        var sessions = new PxarSessions(_time);
        var first = sessions.Create();
        var others = Enumerable.Range(0, PxarSessions.MaxSessions).Select(_ =>
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            return sessions.Create();
        }).ToList();

        Assert.False(sessions.IsValid(first));
        Assert.All(others, token => Assert.True(sessions.IsValid(token)));
    }

    [Fact]
    public void ExpiredSessionsDoNotCountAgainstTheCap()
    {
        var sessions = new PxarSessions(_time);
        var old = Enumerable.Range(0, PxarSessions.MaxSessions).Select(_ => sessions.Create()).ToList();
        _time.Advance(PxarSessions.IdleTimeout + TimeSpan.FromSeconds(1));

        var fresh = sessions.Create();

        Assert.True(sessions.IsValid(fresh));
        Assert.All(old, token => Assert.False(sessions.IsValid(token)));
    }
}
