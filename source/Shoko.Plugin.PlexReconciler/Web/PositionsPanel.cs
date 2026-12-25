using System.Globalization;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>What the Resume positions panel shows.</summary>
/// <param name="Latest">The newest copies and conflicts of the chosen Plex server and the owner's Shoko user.</param>
/// <param name="Conflicts">How many of their conflicts are open.</param>
/// <param name="Error">Why the rows could not be read; <c>null</c> when they could.</param>
public sealed record PositionsView(bool Enabled, IReadOnlyList<PositionRow> Latest, int Conflicts, string? Error)
{
    public static readonly PositionsView Off = new(false, [], 0, null);

    /// <summary>How many Plex accounts are paired with a Shoko user.</summary>
    public int PairedUsers { get; init; }

    /// <summary>Whether a webhook token is set. Without one no position of a paired user arrives.</summary>
    public bool WebhookTokenSet { get; init; }

    /// <summary>The latest copies for paired users since the start, newest first, each with the account's name (untrusted).</summary>
    public IReadOnlyList<(PairedCopy Copy, string User)> Paired { get; init; } = [];
}

/// <summary>
/// The Resume positions panel of the status page. It shows no titles or paths: items by rating key,
/// and paired users by account name.
/// </summary>
public static class PositionsPanel
{
    /// <summary>How many results the panel lists.</summary>
    public const int Rows = 10;

    public static string Html(PositionsView view)
    {
        if (!view.Enabled)
            return "<p class=\"note\">Off. Turn on Sync resume positions in the plugin's settings in Shoko.</p>";
        return Owner(view) + PairedUsers(view);
    }

    private static string Owner(PositionsView view)
    {
        if (view.Error is { } error)
            return $"<p class=\"problem\">{PxarHtmlRenderer.E(error)}</p>";
        var settles = view.Conflicts > 0 ? " Playing the item again on either side settles it." : "";
        return $"<p>Open conflicts: {view.Conflicts.ToString(CultureInfo.InvariantCulture)}.{settles}</p>"
            + "<p class=\"note\">A copy shows the position copied and the one it replaced.</p>"
            + PxarHtmlRenderer.Table(
                ["Plex item", "Direction", "Plex", "Shoko", "Time", "Result"],
                view.Latest.Select(Row),
                "Nothing copied yet.",
                "Resume positions");
    }

    /// <summary>What was copied for paired users, whose positions come with a webhook only (U-4). Empty when there are none.</summary>
    private static string PairedUsers(PositionsView view)
    {
        if (view.PairedUsers == 0 && view.Paired.Count == 0)
            return "";
        var warning = view.PairedUsers > 0 && !view.WebhookTokenSet
            ? "<p class=\"warn\">No webhook token is set, so the positions of paired users are not copied. "
                + "Generate one in the Webhook token panel and enter the webhook URL in Plex.</p>"
            : "";
        return "<h3>Paired users</h3>"
            + warning
            + $"<p class=\"note\">The last {PairedCopies.Kept.ToString(CultureInfo.InvariantCulture)} copies from Plex to Shoko since Shoko started, "
            + "with the position copied and the one it replaced. A restart clears this list.</p>"
            + PxarHtmlRenderer.Table(
                ["Plex item", "User", "Plex", "Shoko", "Time", "Result"],
                view.Paired.Select(paired => PairedRow(paired.Copy, paired.User)),
                "Nothing copied since Shoko started.",
                "Resume positions of paired users");
    }

    private static Markup[] PairedRow(PairedCopy copy, string user) =>
    [
        copy.RatingKey,
        user,
        PositionRows.Time(copy.PlexMs),
        PositionRows.Time(copy.ShokoMs),
        PxarHtmlRenderer.Time(copy.At),
        Result(copy.Applied ? PositionRow.Applied : PositionRow.Failed),
    ];

    private static Markup Result(string result) =>
        PxarHtmlRenderer.Labelled(PxarLabels.ForStatus(result) ?? PxarLabels.ForReason(result), result);

    private static Markup[] Row(PositionRow row)
    {
        // A copy shows what was copied and what it replaced: what each side holds can move on afterwards.
        var (direction, plexMs, shokoMs) = row.Direction switch
        {
            PositionRow.ToShoko => ("Plex to Shoko", row.ToMs ?? 0, row.FromMs ?? 0),
            PositionRow.ToPlex => ("Shoko to Plex", row.FromMs ?? 0, row.ToMs ?? 0),
            _ => ("", row.PlexMs, row.ShokoMs),
        };
        return
        [
            row.RatingKey,
            direction,
            PositionRows.Time(plexMs),
            PositionRows.Time(shokoMs),
            row.ResultAt is { } at ? PxarHtmlRenderer.Time(at) : "",
            Result(row.Result ?? ""),
        ];
    }
}
