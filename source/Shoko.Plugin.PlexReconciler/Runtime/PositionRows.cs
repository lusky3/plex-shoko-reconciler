using System.Globalization;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>The report rows of resume positions (rule R5).</summary>
internal static class PositionRows
{
    public static ReconcileAction Row(PositionPair pair, ActionKind kind, string reason) => new(
        kind,
        Rule.R5,
        pair.Key,
        pair.FileId,
        pair.File.AniDBFileId,
        pair.File.EpisodeIds,
        When: null,
        reason,
        AnimeId: pair.File.AnimeId,
        ReleaseGroup: pair.File.ReleaseGroup,
        Title: pair.Item.Title,
        Path: pair.Path);

    public static Outcome Listed(ReconcileAction action, PositionPair pair, Status status, string detail)
    {
        var positions = $"Plex {Time(pair.PlexMs)}, Shoko {Time(pair.ShokoMs)}";
        return new Outcome(action, status, detail.Length == 0 ? positions : $"{detail}; {positions}");
    }

    /// <summary>A position as <c>h:mm:ss</c>, or <c>none</c>.</summary>
    public static string Time(long positionMs)
    {
        if (PositionPlanner.OrNone(positionMs) == 0)
            return "none";
        var time = TimeSpan.FromMilliseconds(positionMs);
        return string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}");
    }

    /// <summary>The one row of a run that could not read Shoko's positions.</summary>
    public static Outcome Unreadable(string error) => new(
        new ReconcileAction(
            ActionKind.Report,
            Rule.R5,
            RatingKey: null,
            FileId: null,
            Fid: null,
            EquatableArray<int>.Empty,
            When: null,
            Reasons.PositionsUnreadable),
        Status.Reported,
        error);
}

/// <summary>What a failed request for a position is called in rows and logs, and what is no failure.</summary>
internal static class PositionErrors
{
    /// <summary>The message of the ports' own errors, else the type: any other message can hold a path.</summary>
    public static string TextOf(Exception ex) => ex is PlexException or ShokoException ? ex.Message : ex.GetType().Name;

    /// <summary>Whether the exception is the run being stopped.</summary>
    public static bool IsStop(Exception ex, CancellationToken stop) =>
        ex is OperationCanceledException && stop.IsCancellationRequested;
}
