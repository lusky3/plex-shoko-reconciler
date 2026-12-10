using Microsoft.Extensions.Time.Testing;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PlexLinkServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeOAuth : IPlexOAuthClient
    {
        private long _nextPin = 100;

        public Dictionary<long, string> Approved { get; } = [];
        public List<string> StartedWith { get; } = [];
        public List<(long PinId, string ClientId)> Polls { get; } = [];
        public bool Fail { get; set; }

        /// <summary>PINs plex.tv answers 404 for.</summary>
        public HashSet<long> Gone { get; } = [];

        /// <summary>The expiry plex.tv reports for the next PIN.</summary>
        public TimeSpan? ExpiresIn { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }

        /// <summary>When set, a poll waits here before answering, so a test can change the link state mid-poll.</summary>
        public Task? HoldPoll { get; set; }

        public Task<PlexPin> StartPinAsync(string clientId, CancellationToken ct = default)
        {
            if (Fail)
                throw new PlexException("plex.tv POST failed");
            StartedWith.Add(clientId);
            var id = _nextPin++;
            return Task.FromResult(new PlexPin(id, "CODE" + id, PlexOAuthClient.BuildAuthUrl(clientId, "CODE" + id))
            {
                ExpiresIn = ExpiresIn,
                ExpiresAt = ExpiresAt,
            });
        }

        public async Task<string?> PollPinAsync(long pinId, string clientId, CancellationToken ct = default)
        {
            Polls.Add((pinId, clientId));
            if (HoldPoll is { } hold)
                await hold.WaitAsync(ct);
            if (Fail)
                throw new PlexException("plex.tv GET failed");
            if (Gone.Contains(pinId))
                throw new PlexPinExpiredException("plex.tv GET failed with HTTP 404");
            return Approved.GetValueOrDefault(pinId);
        }

        public Task<IReadOnlyList<PlexServer>> GetResourcesAsync(string token, string clientId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PlexServer>>([]);
    }

    private readonly PlexReconcilerConfig _config = new() { PlexClientIdentifier = "client-1" };
    private readonly ReconcileRules _rules = new() { PlexSections = [4, 7] };
    private readonly FakeOAuth _oauth = new();
    private readonly FakeTimeProvider _time = new(Start);
    private readonly PlexLinkService _link;

    public PlexLinkServiceTests() => _link = new PlexLinkService(new FakeSettings(_config, _rules), _oauth, _time);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void EnsureClientIdentifierKeepsAnExistingOne()
    {
        Assert.Equal("client-1", _link.EnsureClientIdentifier());
        Assert.Equal("client-1", _config.PlexClientIdentifier);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void EnsureClientIdentifierCreatesAndStoresAMissingOne(string stored)
    {
        _config.PlexClientIdentifier = stored;

        var id = _link.EnsureClientIdentifier();

        Assert.True(Guid.TryParse(id, out _));
        Assert.Equal(id, _config.PlexClientIdentifier);
        Assert.Equal(id, _link.EnsureClientIdentifier());
    }

    [Fact]
    public async Task StartRemembersThePendingPin()
    {
        Assert.Null(_link.Pending);

        var pending = await _link.StartAsync(Ct);

        Assert.Equal(100, pending.PinId);
        Assert.Equal("CODE100", pending.Code);
        Assert.Contains("clientID=client-1", pending.AuthUrl);
        Assert.Equal(Start, pending.CreatedAt);
        Assert.Equal(pending, _link.Pending);
        Assert.Equal(["client-1"], _oauth.StartedWith);
        Assert.False(_link.IsLinked);
    }

    [Fact]
    public async Task PeekReportsEveryStateWithoutAskingPlexOrStoringAnything()
    {
        Assert.Equal(PlexLinkState.UnknownPin, _link.Peek(100));
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";

        Assert.Equal(PlexLinkState.Pending, _link.Peek(pending.PinId));
        Assert.Equal(PlexLinkState.UnknownPin, _link.Peek(pending.PinId + 1));
        Assert.Empty(_oauth.Polls);
        Assert.False(_link.IsLinked);

        await _link.CompleteAsync(pending.PinId, Ct);
        Assert.Equal(PlexLinkState.Linked, _link.Peek(pending.PinId));

        var next = await _link.StartAsync(Ct);
        _oauth.Gone.Add(next.PinId);
        await _link.CompleteAsync(next.PinId, Ct);
        Assert.Equal(PlexLinkState.Expired, _link.Peek(next.PinId));
    }

    [Fact]
    public async Task AFailedStartLeavesThePreviousPendingPin()
    {
        var first = await _link.StartAsync(Ct);
        _oauth.Fail = true;

        await Assert.ThrowsAsync<PlexException>(() => _link.StartAsync(Ct));

        Assert.Equal(first, _link.Pending);
    }

    [Fact]
    public async Task CompleteReportsPendingUntilPlexHasAToken()
    {
        var pending = await _link.StartAsync(Ct);

        Assert.Equal(PlexLinkState.Pending, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal("", _config.PlexToken);
        Assert.Equal(pending, _link.Pending);
        Assert.Equal([(pending.PinId, "client-1")], _oauth.Polls);
    }

    // plex.tv ties a PIN to the client identifier that started it.
    [Fact]
    public async Task APinIsPolledWithTheClientIdentifierItWasStartedWith()
    {
        var first = await _link.StartAsync(Ct);
        _config.PlexClientIdentifier = "client-2";

        await _link.CompleteAsync(first.PinId, Ct);

        Assert.Equal([(first.PinId, "client-1")], _oauth.Polls);

        var second = await _link.StartAsync(Ct);
        _config.PlexClientIdentifier = "";
        await _link.CompleteAsync(second.PinId, Ct);

        Assert.Equal((second.PinId, "client-2"), _oauth.Polls[^1]);
    }

    [Fact]
    public async Task CompleteStoresTheTokenAndClearsThePendingPin()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal("plex-auth-token", _config.PlexToken);
        Assert.True(_link.IsLinked);
        Assert.Null(_link.Pending);
    }

    [Fact]
    public async Task ARepeatForThePinJustLinkedIsLinkedWithoutAnotherPlexCall()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";
        await _link.CompleteAsync(pending.PinId, Ct);

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Single(_oauth.Polls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APinThatIsNotThePendingOneIsRefusedWithoutAskingPlex(bool started)
    {
        if (started)
            await _link.StartAsync(Ct);
        _oauth.Approved[555] = "attacker-token";

        Assert.Equal(PlexLinkState.UnknownPin, await _link.CompleteAsync(555, Ct));

        Assert.Equal("", _config.PlexToken);
        Assert.Empty(_oauth.Polls);
    }

    [Fact]
    public async Task ANewStartReplacesThePendingPin()
    {
        var first = await _link.StartAsync(Ct);
        var second = await _link.StartAsync(Ct);
        _oauth.Approved[first.PinId] = "old-token";

        Assert.Equal(PlexLinkState.UnknownPin, await _link.CompleteAsync(first.PinId, Ct));
        Assert.Equal(second, _link.Pending);
        Assert.Equal("", _config.PlexToken);
    }

    [Fact]
    public async Task APendingPinExpires()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "late-token";

        _time.Advance(PlexLinkService.PinLifetime);
        Assert.Equal(pending, _link.Pending);
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Null(_link.Pending);
        Assert.Equal(PlexLinkState.Expired, await _link.CompleteAsync(pending.PinId, Ct));
        Assert.Equal("", _config.PlexToken);
        Assert.Empty(_oauth.Polls);
    }

    [Fact]
    public async Task APinPlexNoLongerKnowsIsExpiredAndForgotten()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Gone.Add(pending.PinId);

        Assert.Equal(PlexLinkState.Expired, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Null(_link.Pending);
        Assert.Equal("", _config.PlexToken);
        Assert.Equal(PlexLinkState.Expired, await _link.CompleteAsync(pending.PinId, Ct));
        Assert.Single(_oauth.Polls);
    }

    [Fact]
    public async Task ANewStartForgetsTheExpiredPin()
    {
        var first = await _link.StartAsync(Ct);
        _oauth.Gone.Add(first.PinId);
        await _link.CompleteAsync(first.PinId, Ct);

        var second = await _link.StartAsync(Ct);

        Assert.Equal(PlexLinkState.UnknownPin, await _link.CompleteAsync(first.PinId, Ct));
        Assert.Equal(PlexLinkState.Pending, await _link.CompleteAsync(second.PinId, Ct));
    }

    [Fact]
    public async Task ThePendingPinExpiresWhenPlexSaysItDoesIfThatIsSooner()
    {
        _oauth.ExpiresIn = TimeSpan.FromMinutes(10);
        var byDuration = await _link.StartAsync(Ct);
        Assert.Equal(Start.AddMinutes(10), byDuration.ExpiresAt);

        _oauth.ExpiresIn = null;
        _oauth.ExpiresAt = Start.AddMinutes(5);
        var byTime = await _link.StartAsync(Ct);
        Assert.Equal(Start.AddMinutes(5), byTime.ExpiresAt);

        _time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        Assert.Null(_link.Pending);
    }

    // plex.tv's absolute time is read against this machine's clock, which may be wrong; the duration is not.
    [Theory]
    [InlineData(-60)]
    [InlineData(2)]
    [InlineData(25)]
    public async Task TheDurationFromPlexWinsOverItsAbsoluteExpiry(int expiresAtMinutesFromNow)
    {
        _oauth.ExpiresIn = TimeSpan.FromMinutes(10);
        _oauth.ExpiresAt = Start.AddMinutes(expiresAtMinutesFromNow);

        var pending = await _link.StartAsync(Ct);

        Assert.Equal(Start.AddMinutes(10), pending.ExpiresAt);
        Assert.Equal(pending, _link.Pending);
    }

    [Fact]
    public async Task AnAbsoluteExpiryLaterThanThePinLifetimeIsCapped()
    {
        _oauth.ExpiresAt = Start.AddHours(6);

        var pending = await _link.StartAsync(Ct);

        Assert.Equal(Start + PlexLinkService.PinLifetime, pending.ExpiresAt);
    }

    [Fact]
    public async Task AnExpiryFromPlexLaterThanThePinLifetimeIsCapped()
    {
        _oauth.ExpiresIn = TimeSpan.FromHours(6);

        var pending = await _link.StartAsync(Ct);

        Assert.Equal(Start + PlexLinkService.PinLifetime, pending.ExpiresAt);
    }

    [Fact]
    public async Task UnlinkClearsTheTokenAndThePendingPin()
    {
        _config.PlexToken = "linked-token";
        var pending = await _link.StartAsync(Ct);

        _link.Unlink();

        Assert.Equal("", _config.PlexToken);
        Assert.False(_link.IsLinked);
        Assert.Null(_link.Pending);
        Assert.Equal(PlexLinkState.UnknownPin, await _link.CompleteAsync(pending.PinId, Ct));
    }

    // The saved address belongs to the linked account: the next account's token must not be sent to it.
    [Fact]
    public void UnlinkClearsTheServerAddressAndKeepsTheLibraries()
    {
        _config.PlexToken = "linked-token";
        _config.PlexUrl = "http://plex:32400";

        _link.Unlink();

        Assert.Equal("", _config.PlexToken);
        Assert.Equal("", _config.PlexUrl);
        Assert.Equal([4, 7], _rules.PlexSections);
    }

    [Fact]
    public async Task LinkingOverADifferentStoredTokenClearsTheServerAddressAndKeepsTheLibraries()
    {
        _config.PlexToken = "first-account-token";
        _config.PlexUrl = "http://plex:32400";
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "second-account-token";

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal("second-account-token", _config.PlexToken);
        Assert.Equal("", _config.PlexUrl);
        Assert.Equal([4, 7], _rules.PlexSections);
    }

    [Fact]
    public async Task AFirstLinkKeepsAServerAddressTypedInTheSettings()
    {
        _config.PlexUrl = "http://typed:32400";
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal("plex-auth-token", _config.PlexToken);
        Assert.Equal("http://typed:32400", _config.PlexUrl);
        Assert.Equal([4, 7], _rules.PlexSections);
    }

    [Fact]
    public async Task LinkingAgainWithTheTokenAlreadyStoredKeepsTheServerAddress()
    {
        _config.PlexToken = "plex-auth-token";
        _config.PlexUrl = "http://plex:32400";
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal("http://plex:32400", _config.PlexUrl);
    }

    [Fact]
    public async Task UnlinkForgetsThePinJustLinked()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";
        await _link.CompleteAsync(pending.PinId, Ct);

        _link.Unlink();

        Assert.Equal(PlexLinkState.UnknownPin, await _link.CompleteAsync(pending.PinId, Ct));
        Assert.Equal("", _config.PlexToken);
    }

    [Fact]
    public async Task ATokenThatArrivesAfterAnUnlinkIsDiscarded()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _oauth.HoldPoll = release.Task;

        var completing = _link.CompleteAsync(pending.PinId, Ct);
        _link.Unlink();
        release.SetResult();

        Assert.Equal(PlexLinkState.UnknownPin, await completing);
        Assert.Equal("", _config.PlexToken);
    }

    [Fact]
    public async Task TwoCompletionsOfTheSamePinBothReportLinkedAndStoreOnce()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _oauth.HoldPoll = release.Task;

        var first = _link.CompleteAsync(pending.PinId, Ct);
        var second = _link.CompleteAsync(pending.PinId, Ct);
        release.SetResult();

        Assert.Equal([PlexLinkState.Linked, PlexLinkState.Linked], await Task.WhenAll(first, second));
        Assert.Equal("plex-auth-token", _config.PlexToken);
        Assert.Null(_link.Pending);
    }

    [Fact]
    public async Task APlexFailureWhileCompletingKeepsThePendingPin()
    {
        var pending = await _link.StartAsync(Ct);
        _oauth.Fail = true;

        await Assert.ThrowsAsync<PlexException>(() => _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal(pending, _link.Pending);
    }

    [Fact]
    public async Task AnUnlinkThatCannotBeSavedKeepsThePendingPin()
    {
        var settings = new FakeSettings(_config, _rules);
        var link = new PlexLinkService(settings, _oauth, _time);
        var pending = await link.StartAsync(Ct);
        settings.UpdateThrow = new IOException("disk is read-only");

        Assert.Throws<IOException>(link.Unlink);

        Assert.Equal(pending, link.Pending);
        Assert.Equal(PlexLinkState.Pending, link.Peek(pending.PinId));
    }
}
