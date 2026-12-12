using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>D-7: the Status page notice about webhooks that arrive before Plex records the play.</summary>
public sealed class PxarPlayTimingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static RunSummary Run(
        string stamp, string? source, int deferred = 0, int gaveUp = 0, int applied = 0, bool full = false)
    {
        var reasons = new Dictionary<(string Rule, string Reason), int>();
        if (deferred > 0)
            reasons[("R4", Reasons.DeferredNotPlayedYet)] = deferred;
        if (gaveUp > 0)
            reasons[("R4", Reasons.RecheckGaveUp)] = gaveUp;
        var counts = new Dictionary<string, int> { [Status.Reported.Value()] = deferred + gaveUp };
        if (applied > 0)
            counts[Status.Applied.Value()] = applied;
        return new RunSummary(
            new RunMeta($"{stamp}-abcdef", "apply", full, "ok", Source: source), deferred + gaveUp + applied, counts, reasons);
    }

    private static string Page((int Deferred, int Applied, int GaveUp) timing) => PxarHtmlRenderer.Status(new StatusView
    {
        PlexTokenStored = true,
        PlexUrl = "http://plex:32400",
        PlexLibraries = [1],
        WebhookTokenSet = true,
        PathMapEntries = 0,
        Rules = new RulesView("Record", []),
        ShokoUserId = null,
        BaseUrl = "http://shoko",
        LoopRunning = true,
        ConfiguredPollMinutes = 30,
        Last = LastRunView.Never,
        Problem = RunProblem.None,
        MissingSettings = [],
        PlayTiming = timing,
    });

    [Fact]
    public void PlayTimingCountsDeferredAppliedAndGaveUp()
    {
        var runs = new[]
        {
            Run("20261211T110000Z", RunSources.PlexWebhook, deferred: 1),
            Run("20261211T110100Z", RunSources.TriggerToken, deferred: 2),
            Run("20261211T110200Z", RunSources.Recheck, applied: 1),
            Run("20261211T110300Z", RunSources.Recheck, applied: 3),
            Run("20261211T110400Z", RunSources.Recheck, gaveUp: 1),
        };
        Assert.Equal((3, 2, 1), PxarViews.PlayTiming(runs, Now));
    }

    [Fact]
    public void PlayTimingIgnoresRunsOlderThanSevenDays()
    {
        var runs = new[]
        {
            Run("20261204T115959Z", RunSources.PlexWebhook, deferred: 5),
            Run("20261204T115959Z", RunSources.Recheck, applied: 1, gaveUp: 2),
            Run("20261204T120000Z", RunSources.PlexWebhook, deferred: 1),
        };
        Assert.Equal((1, 0, 0), PxarViews.PlayTiming(runs, Now));
    }

    [Fact]
    public void PlayTimingCountsDeferredOnlyForWebhookAndTokenRuns()
    {
        var runs = new[]
        {
            Run("20261211T110000Z", RunSources.Poll, deferred: 4),
            Run("20261211T110100Z", null, deferred: 4),
            Run("20261211T110200Z", RunSources.WebUi, deferred: 4),
            Run("20261211T110300Z", RunSources.Recheck, deferred: 4),
        };
        Assert.Equal((0, 0, 0), PxarViews.PlayTiming(runs, Now));
    }

    [Fact]
    public void PlayTimingCountsScopedAndFullRunsAlike()
    {
        var runs = new[]
        {
            Run("20261211T110000Z", RunSources.PlexWebhook, deferred: 1, full: false),
            Run("20261211T110100Z", RunSources.TriggerToken, deferred: 1, full: true),
        };
        Assert.Equal(2, PxarViews.PlayTiming(runs, Now).Deferred);
    }

    [Fact]
    public void NoNoticeWhenNothingWasDeferred()
    {
        var html = Page((0, 2, 1));
        Assert.DoesNotContain("before Plex recorded", html);
        Assert.DoesNotContain("Watched Percent", html);
    }

    [Fact]
    public void NoticeShowsTheThreeCountsAndTheHint()
    {
        var html = Page((7, 5, 2));
        Assert.Contains(
            "Webhooks reached the plugin before Plex recorded 7 plays (5 were picked up by a re-check, 2 gave up). "
            + "In Tautulli, raise Watched Percent for TV Episodes to 90 or higher, or add a Playback Stop trigger.",
            html);
    }

    [Fact]
    public void NoticeUsesTheSingularForOnePlay()
    {
        var html = Page((1, 1, 1));
        Assert.Contains("before Plex recorded 1 play (1 was picked up by a re-check, 1 gave up).", html);
    }

    [Fact]
    public void NoticeHasNoEmDash()
    {
        Assert.DoesNotContain((char)0x2014, PxarHtmlRenderer.PlayTimingNotice((3, 0, 3)));
    }
}
