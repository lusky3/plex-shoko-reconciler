using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PositionsPanelTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);

    private static PositionRow Copy(string key, string direction, long fromMs, long toMs, string result = PositionRow.Applied) =>
        new(key, 7, 0, 0, result, direction, fromMs, toMs, At);

    private static string Panel(int conflicts = 0, string? error = null, params PositionRow[] latest) =>
        PositionsPanel.Html(new PositionsView(Enabled: true, latest, conflicts, error));

    [Fact]
    public void OffShowsHowToTurnItOn() =>
        Assert.Equal(
            "<p class=\"note\">Off. Turn on Sync resume positions in the plugin's settings in Shoko.</p>",
            PositionsPanel.Html(PositionsView.Off));

    // What a row holds for each side can move on after a copy, so a copy shows what was copied and what it replaced.
    [Fact]
    public void TheLatestCopiesAreShownWithTimes()
    {
        var html = Panel(latest:
        [
            Copy("101", PositionRow.ToShoko, fromMs: 300_000, toMs: 3_723_000),
            Copy("102", PositionRow.ToPlex, fromMs: 0, toMs: 600_000, PositionRow.Failed),
        ]);

        var time = "<td><time datetime=\"2026-03-01T12:30:00+00:00\">2026-03-01 12:30 UTC</time></td>";
        Assert.Contains("<tr><td>101</td><td>Plex to Shoko</td><td>1:02:03</td><td>0:05:00</td>" + time + "<td>Applied <small>applied</small></td></tr>", html);
        Assert.Contains("<p class=\"note\">A copy shows the position copied and the one it replaced.</p>", html);
        Assert.Contains("<tr><td>102</td><td>Shoko to Plex</td><td>none</td><td>0:10:00</td>" + time + "<td>Failed <small>failed</small></td></tr>", html);
    }

    [Fact]
    public void OpenConflictsAreCounted()
    {
        var html = Panel(conflicts: 2, latest: new PositionRow("103", 7, 600_000, 480_000, PositionRow.Conflict, null, null, null, At));

        Assert.Contains("<p>Open conflicts: 2.", html);
        Assert.Contains("Playing the item again on either side settles it.", html);
        Assert.Contains("<tr><td>103</td><td></td><td>0:10:00</td><td>0:08:00</td>", html);
        Assert.Contains("<td>Positions differ <small>position_conflict</small></td>", html);
    }

    [Fact]
    public void WithNothingCopiedYetTheTableSaysSo()
    {
        var html = Panel();

        Assert.Contains("<p>Open conflicts: 0.</p>", html);
        Assert.Contains("Nothing copied yet.", html);
    }

    [Fact]
    public void ARatingKeyAndAnErrorAreEncoded()
    {
        Assert.DoesNotContain("<b>", Panel(latest: Copy("<b>", PositionRow.ToShoko, 0, 60_000)));
        Assert.Equal("<p class=\"problem\">&lt;b&gt;</p>", Panel(error: "<b>"));
    }

    // ---- paired users --------------------------------------------------------------------------------------

    private static PositionsView Pairs(params (PairedCopy, string)[] copies) =>
        new(Enabled: true, [], 0, null) { PairedUsers = 1, WebhookTokenSet = true, Paired = copies };

    private static PairedCopy PairedCopy(string key, bool applied = true) =>
        new("http://plex:32400", key, 20, 600_000, 3_723_000, At, applied);

    [Fact]
    public void PairedUsersCopiesSinceTheStartAreShown()
    {
        var html = PositionsPanel.Html(Pairs((PairedCopy("202", applied: false), "sam"), (PairedCopy("201"), "<b>x</b>")));

        var time = "<td><time datetime=\"2026-03-01T12:30:00+00:00\">2026-03-01 12:30 UTC</time></td>";
        Assert.Contains("<h3>Paired users</h3>", html);
        Assert.Contains("since Shoko started", html);
        Assert.Contains("role=\"region\" aria-label=\"Resume positions of paired users\" tabindex=\"0\"", html);
        Assert.Contains(
            "<tbody><tr><td>202</td><td>sam</td><td>0:10:00</td><td>1:02:03</td>" + time + "<td>Failed <small>failed</small></td></tr>"
            + "<tr><td>201</td><td>&lt;b&gt;x&lt;/b&gt;</td><td>0:10:00</td><td>1:02:03</td>" + time + "<td>Applied <small>applied</small></td></tr></tbody>",
            html);
        Assert.DoesNotContain("webhook token", html);
    }

    [Fact]
    public void PairedUsersWithoutAWebhookTokenGetAWarning()
    {
        const string warning = "<p class=\"warn\">No webhook token is set, so the positions of paired users are not copied.";

        Assert.Contains(warning, PositionsPanel.Html(Pairs() with { WebhookTokenSet = false }));
        Assert.DoesNotContain(warning, PositionsPanel.Html(Pairs()));
        Assert.DoesNotContain(warning, PositionsPanel.Html(Pairs() with { WebhookTokenSet = false, PairedUsers = 0 }));
        Assert.DoesNotContain(warning, PositionsPanel.Html(Pairs() with { WebhookTokenSet = false, Enabled = false }));
    }

    [Fact]
    public void WithoutPairsAndCopiesPairedUsersAreNotMentioned()
    {
        Assert.DoesNotContain("Paired users", PositionsPanel.Html(Pairs() with { PairedUsers = 0 }));
        // A pair can be removed after a copy.
        Assert.Contains("<td>201</td>", PositionsPanel.Html(Pairs((PairedCopy("201"), "Plex account 20")) with { PairedUsers = 0 }));
    }

    // They come from memory, so they don't depend on the owner's rows.
    [Fact]
    public void AnUnreadableLedgerDoesNotHideThePairedUsers()
    {
        var html = PositionsPanel.Html(Pairs((PairedCopy("201"), "sam")) with { Error = "broken" });

        Assert.Contains("<p class=\"problem\">broken</p>", html);
        Assert.Contains("<td>201</td>", html);
    }
}
