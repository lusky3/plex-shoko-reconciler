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

        /// <summary>Every token plex.tv was asked to sign out, with the client identifier that was sent.</summary>
        public List<(string Token, string ClientId)> SignOuts { get; } = [];

        /// <summary>When set, the sign-out fails with it.</summary>
        public Exception? SignOutThrow { get; set; }

        /// <summary>Runs when a sign-out arrives, so a test can see what was already saved by then.</summary>
        public Action? OnSignOut { get; set; }

        /// <summary>When set, a sign-out waits here before answering.</summary>
        public Task? HoldSignOut { get; set; }

        /// <summary>The cancellation each sign-out was given.</summary>
        public List<CancellationToken> SignOutCancellation { get; } = [];

        public async Task SignOutAsync(string token, string clientId, CancellationToken ct = default)
        {
            SignOuts.Add((token, clientId));
            SignOutCancellation.Add(ct);
            OnSignOut?.Invoke();
            if (HoldSignOut is { } hold)
                await hold.WaitAsync(ct);
            if (SignOutThrow is { } failure)
                throw failure;
        }
    }

    private readonly CapturingLogger<PlexLinkService> _log = new();
    private readonly PlexReconcilerConfig _config = new() { PlexClientIdentifier = "client-1" };
    private readonly ReconcileRules _rules = new() { PlexSections = [4, 7] };
    private readonly FakeOAuth _oauth = new();
    private readonly FakeTimeProvider _time = new(Start);
    private readonly PlexLinkService _link;

    public PlexLinkServiceTests() => _link = new PlexLinkService(new FakeSettings(_config, _rules), _oauth, _time, _log);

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

        await _link.UnlinkAsync();

        Assert.Equal("", _config.PlexToken);
        Assert.False(_link.IsLinked);
        Assert.Null(_link.Pending);
        Assert.Equal(PlexLinkState.UnknownPin, await _link.CompleteAsync(pending.PinId, Ct));
    }

    // The saved address belongs to the linked account: the next account's token must not be sent to it.
    [Fact]
    public async Task UnlinkClearsTheServerAddressAndKeepsTheLibraries()
    {
        _config.PlexToken = "linked-token";
        _config.PlexUrl = "http://plex:32400";

        await _link.UnlinkAsync();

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

        await _link.UnlinkAsync();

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
        await _link.UnlinkAsync();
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
        Assert.Empty(_oauth.SignOuts);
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

        await Assert.ThrowsAsync<IOException>(link.UnlinkAsync);

        Assert.Equal(pending, link.Pending);
        Assert.Equal(PlexLinkState.Pending, link.Peek(pending.PinId));
    }

    // ---- signing a removed token out at plex.tv (G-X1) ------------------------------------------------------

    [Fact]
    public async Task UnlinkSavesFirstAndThenSignsTheOldTokenOut()
    {
        _config.PlexToken = "linked-token";
        _config.PlexUrl = "http://plex:32400";
        (string Token, string Url)? savedWhenPlexWasAsked = null;
        _oauth.OnSignOut = () => savedWhenPlexWasAsked = (_config.PlexToken, _config.PlexUrl);

        Assert.Equal(PlexSignOut.SignedOut, await _link.UnlinkAsync());

        Assert.Equal([("linked-token", "client-1")], _oauth.SignOuts);
        Assert.Equal(("", ""), savedWhenPlexWasAsked);
        Assert.Empty(_log.Entries);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AnUnlinkWithNoTokenStoredAsksPlexNothing(string stored)
    {
        _config.PlexToken = stored;
        _config.PlexUrl = "http://typed:32400";

        Assert.Equal(PlexSignOut.NothingStored, await _link.UnlinkAsync());

        Assert.Empty(_oauth.SignOuts);
        Assert.Equal("", _config.PlexUrl);
    }

    public static TheoryData<Exception> SignOutFailures => new()
    {
        new PlexException("plex.tv DELETE api/v2/users/signout failed for linked-token"),
        new TaskCanceledException("gave up on linked-token"),
        new InvalidOperationException("linked-token"),
    };

    [Theory]
    [MemberData(nameof(SignOutFailures))]
    public async Task AnUnlinkWhoseSignOutFailsStillUnlinksAndLogsTheFailureByTypeOnly(Exception failure)
    {
        _config.PlexToken = "linked-token";
        _config.PlexUrl = "http://plex:32400";
        var pending = await _link.StartAsync(Ct);
        _oauth.SignOutThrow = failure;

        Assert.Equal(PlexSignOut.Failed, await _link.UnlinkAsync());

        Assert.Equal(("", ""), (_config.PlexToken, _config.PlexUrl));
        Assert.False(_link.IsLinked);
        Assert.Null(_link.Pending);
        Assert.Equal(PlexLinkState.UnknownPin, _link.Peek(pending.PinId));
        var (level, message) = Assert.Single(_log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, level);
        Assert.Contains(failure.GetType().Name, message);
        Assert.Contains("Shoko Plex Reconciler", message);
        Assert.DoesNotContain("linked-token", message);
        Assert.DoesNotContain("gave up", message);
    }

    [Fact]
    public async Task AnUnlinkThatCannotBeSavedMakesNoPlexCall()
    {
        _config.PlexToken = "linked-token";
        var settings = new FakeSettings(_config, _rules) { UpdateThrow = new IOException("disk is read-only") };
        var link = new PlexLinkService(settings, _oauth, _time, _log);

        await Assert.ThrowsAsync<IOException>(link.UnlinkAsync);

        Assert.Equal("linked-token", _config.PlexToken);
        Assert.Empty(_oauth.SignOuts);
        Assert.Empty(_log.Entries);
    }

    // The settings lock is not held while plex.tv is asked: everything else the service does keeps working.
    [Fact]
    public async Task TheLinkStaysUsableWhileASignOutWaitsForPlex()
    {
        _config.PlexToken = "linked-token";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _oauth.HoldSignOut = release.Task;

        var unlinking = _link.UnlinkAsync();
        Assert.False(unlinking.IsCompleted);
        Assert.Equal("", _config.PlexToken);
        var pending = await Task.Run(() => _link.StartAsync(Ct), Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(pending, await Task.Run(() => _link.Pending, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        release.SetResult();

        Assert.Equal(PlexSignOut.SignedOut, await unlinking);
        Assert.Equal(pending, _link.Pending);
    }

    // The local change is already saved: a caller that went away must not leave the token working at plex.tv.
    [Fact]
    public async Task ASignOutIsNotTiedToTheCallersCancellation()
    {
        _config.PlexToken = "linked-token";

        await _link.UnlinkAsync();

        Assert.False(Assert.Single(_oauth.SignOutCancellation).CanBeCanceled);
    }

    // Only an unlink signs a token out. A replaced token belongs to the same plex.tv device as the new one when
    // the same account is linked again, and it is not known whether signing it out would end the new one too.
    [Fact]
    public async Task ATokenReplacedByANewLinkIsNotSignedOut()
    {
        _config.PlexToken = "first-account-token";
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "second-account-token";

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Empty(_oauth.SignOuts);
        Assert.Equal("second-account-token", _config.PlexToken);
    }

    // A token typed in by hand may carry a line break; it is still the same token as the one a new link returns.
    [Fact]
    public async Task LinkingAgainWithTheSameTokenStoredWithWhitespaceAroundItKeepsTheServerAddress()
    {
        _config.PlexToken = " plex-auth-token\n";
        _config.PlexUrl = "http://plex:32400";
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal("http://plex:32400", _config.PlexUrl);
        Assert.Equal("plex-auth-token", _config.PlexToken);
        Assert.Empty(_oauth.SignOuts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plex-auth-token")]
    public async Task ALinkThatReplacesNoOtherTokenSignsNothingOut(string stored)
    {
        _config.PlexToken = stored;
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "plex-auth-token";

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));
        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Empty(_oauth.SignOuts);
    }

    [Theory]
    [MemberData(nameof(SignOutFailures))]
    public async Task ALinkNeverAsksPlexToSignATokenOutEvenWhenThatWouldFail(Exception failure)
    {
        _config.PlexToken = "linked-token";
        var pending = await _link.StartAsync(Ct);
        _oauth.Approved[pending.PinId] = "second-account-token";
        _oauth.SignOutThrow = failure;

        Assert.Equal(PlexLinkState.Linked, await _link.CompleteAsync(pending.PinId, Ct));

        Assert.Equal("second-account-token", _config.PlexToken);
        Assert.Equal(PlexLinkState.Linked, _link.Peek(pending.PinId));
        Assert.Empty(_oauth.SignOuts);
        Assert.Empty(_log.Entries);
    }

    // An approved token whose PIN was superseded is dropped, and not signed out: it belongs to the same plex.tv
    // device as a token that may be in use.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApprovedTokenWhosePinWasSupersededIsDroppedAndNotSignedOut(bool supersededByUnlink)
    {
        _config.PlexToken = "linked-token";
        var first = await _link.StartAsync(Ct);
        _oauth.Approved[first.PinId] = "superseded-token";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _oauth.HoldPoll = release.Task;

        var completing = _link.CompleteAsync(first.PinId, Ct);
        if (supersededByUnlink)
            await _link.UnlinkAsync();
        else
            await _link.StartAsync(Ct);
        _oauth.SignOuts.Clear();
        release.SetResult();

        Assert.Equal(PlexLinkState.UnknownPin, await completing);
        Assert.Empty(_oauth.SignOuts);
        Assert.Equal(supersededByUnlink ? "" : "linked-token", _config.PlexToken);
    }

    [Fact]
    public async Task ASupersededTokenIsRefusedWithoutAskingPlex()
    {
        var first = await _link.StartAsync(Ct);
        _oauth.Approved[first.PinId] = "superseded-token";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _oauth.HoldPoll = release.Task;
        _oauth.SignOutThrow = new PlexException("plex.tv DELETE failed for superseded-token");

        var completing = _link.CompleteAsync(first.PinId, Ct);
        var second = await _link.StartAsync(Ct);
        release.SetResult();

        Assert.Equal(PlexLinkState.UnknownPin, await completing);
        Assert.Equal("", _config.PlexToken);
        Assert.Equal(second, _link.Pending);
        Assert.Empty(_oauth.SignOuts);
        Assert.Empty(_log.Entries);
    }

    // A second completion of a PIN that was linked just before a new link was started carries the token in use.
    [Fact]
    public async Task ALateCompletionCarryingTheStoredTokenDoesNotSignItOut()
    {
        var first = await _link.StartAsync(Ct);
        _oauth.Approved[first.PinId] = "plex-auth-token";
        var releaseEarly = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _oauth.HoldPoll = releaseEarly.Task;
        var early = _link.CompleteAsync(first.PinId, Ct);
        _oauth.HoldPoll = releaseLate.Task;
        var late = _link.CompleteAsync(first.PinId, Ct);
        _oauth.HoldPoll = null;
        releaseEarly.SetResult();
        Assert.Equal(PlexLinkState.Linked, await early);
        await _link.StartAsync(Ct);
        releaseLate.SetResult();

        Assert.Equal(PlexLinkState.UnknownPin, await late);
        Assert.Empty(_oauth.SignOuts);
        Assert.Equal("plex-auth-token", _config.PlexToken);
    }
}
