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
}

/// <summary>The Resume positions panel of the status page. It shows rating keys and positions only.</summary>
public static class PositionsPanel
{
    /// <summary>How many results the panel lists.</summary>
    public const int Rows = 10;

    public static string Html(PositionsView view)
    {
        if (!view.Enabled)
            return "<p class=\"note\">Off. Turn on Sync resume positions in the plugin's settings in Shoko.</p>";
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

    private static Markup[] Row(PositionRow row)
    {
        // A copy shows what was copied and what it replaced: what each side holds can move on afterwards.
        var (direction, plexMs, shokoMs) = row.Direction switch
        {
            PositionRow.ToShoko => ("Plex to Shoko", row.ToMs ?? 0, row.FromMs ?? 0),
            PositionRow.ToPlex => ("Shoko to Plex", row.FromMs ?? 0, row.ToMs ?? 0),
            _ => ("", row.PlexMs, row.ShokoMs),
        };
        var result = row.Result ?? "";
        return
        [
            row.RatingKey,
            direction,
            PositionRows.Time(plexMs),
            PositionRows.Time(shokoMs),
            row.ResultAt is { } at ? PxarHtmlRenderer.Time(at) : "",
            PxarHtmlRenderer.Labelled(PxarLabels.ForStatus(result) ?? PxarLabels.ForReason(result), result),
        ];
    }
}
