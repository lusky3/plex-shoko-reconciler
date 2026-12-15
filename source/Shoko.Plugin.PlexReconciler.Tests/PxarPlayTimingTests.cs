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

    private static string Page(PlayTimingCounts timing) => PxarHtmlRenderer.Status(new StatusView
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
        Assert.Equal(new PlayTimingCounts(3, 2, 1), PxarViews.PlayTiming(runs, Now));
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
        Assert.Equal(new PlayTimingCounts(1, 0, 0), PxarViews.PlayTiming(runs, Now));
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
        Assert.Equal(PlayTimingCounts.None, PxarViews.PlayTiming(runs, Now));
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
        var html = Page(new PlayTimingCounts(0, 2, 1));
        Assert.DoesNotContain("had no play for yet", html);
        Assert.DoesNotContain("Watched Percent", html);
    }

    [Fact]
    public void NoticeShowsTheThreeCountsAndTheHint()
    {
        var html = Page(new PlayTimingCounts(7, 5, 2));
        Assert.Contains(
            "Webhooks named 7 items that Plex had no play for yet (5 were picked up by a re-check, 2 gave up). "
            + "If these were watched episodes, the webhook reached the plugin before Plex recorded the play: "
            + "in Tautulli, raise Watched Percent for TV Episodes to 90 or higher. "
            + "A trigger that fires for an unwatched item, such as Playback Stop, is counted here too.",
            html);
        // the notice must not send the admin to add a trigger that fires for unwatched items
        Assert.DoesNotContain("add a Playback Stop",
            html);
    }

    [Fact]
    public void NoticeUsesTheSingularForOnePlay()
    {
        var html = Page(new PlayTimingCounts(1, 1, 1));
        Assert.Contains("Webhooks named 1 item that Plex had no play for yet (1 was picked up by a re-check, 1 gave up).", html);
    }

    [Fact]
    public void NoticeHasNoEmDash()
    {
        Assert.DoesNotContain((char)0x2014, PxarHtmlRenderer.PlayTimingNotice(new PlayTimingCounts(3, 0, 3)));
    }
}
