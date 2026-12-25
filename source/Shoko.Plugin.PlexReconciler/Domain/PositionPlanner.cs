namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>The resume position of an item in Plex.</summary>
public sealed record PlexSide(long PositionMs, long DurationMs, DateTimeOffset? LastViewedAt);

/// <summary>The resume position of a file in Shoko.</summary>
/// <param name="LastUpdatedAt">Shoko's own time. A new audio or subtitle choice moves it too.</param>
/// <param name="PositionChangedAt">When the plugin itself saw the position change; null when it did not.</param>
public sealed record ShokoSide(long PositionMs, DateTimeOffset? LastUpdatedAt, DateTimeOffset? PositionChangedAt);

/// <summary>The position last seen on each side.</summary>
/// <param name="InConflict">Stored for a conflict, which stays until a side differs from these values (W-3).</param>
public sealed record StoredPosition(long PlexMs, long ShokoMs, bool InConflict = false);

public enum PositionVerdict
{
    Nothing,

    /// <summary>Only what is stored changes.</summary>
    Store,
    ToShoko,
    ToPlex,
    Conflict,

    /// <summary>
    /// Plex's position wins but is not copied because of the played threshold. The caller stores Shoko's (W-5).
    /// </summary>
    PlexPastThreshold,

    /// <summary>
    /// Shoko's position wins but is not copied because of the played threshold, or because the threshold is unknown.
    /// The caller stores Plex's (W-5).
    /// </summary>
    ShokoPastThreshold,
}

/// <summary>
/// Which way a resume position goes, for the owner (<c>specs/resume-position.md</c>, I-4, I-5, W-1 to W-3 and W-5).
/// Pure: the caller reads both sides and acts on the verdict.
/// </summary>
public static class PositionPlanner
{
    /// <summary>A position below this counts as none.</summary>
    public const long NoneBelowMs = 60_000;

    public const long SameWithinMs = 5_000;

    /// <summary>How much later a time has to be to say which of two changes is the newer one.</summary>
    public static readonly TimeSpan CertainlyNewer = TimeSpan.FromMinutes(2);

    /// <summary>Plex's played threshold in percent, used towards Shoko when the server's can't be read.</summary>
    public const int FallbackThreshold = 90;

    /// <param name="stored">What is stored for this item, or null when nothing is.</param>
    /// <param name="thresholdPercent">The server's played threshold, or null when it can't be read.</param>
    public static PositionVerdict Decide(PlexSide plex, ShokoSide shoko, StoredPosition? stored, int? thresholdPercent)
    {
        var plexMs = OrNone(plex.PositionMs);
        var shokoMs = OrNone(shoko.PositionMs);
        // With nothing stored, a side that has a position is one that changed.
        var lastPlexMs = OrNone(stored?.PlexMs ?? 0);
        var lastShokoMs = OrNone(stored?.ShokoMs ?? 0);
        var plexChanged = !Same(plexMs, lastPlexMs);
        var shokoChanged = !Same(shokoMs, lastShokoMs);

        var inConflict = stored is { InConflict: true };

        // Sides that agree end a conflict, so its mark has to be cleared even when neither moved far enough to count.
        if (Same(plexMs, shokoMs))
            return inConflict || plexChanged || shokoChanged ? PositionVerdict.Store : PositionVerdict.Nothing;
        if (!plexChanged && !shokoChanged)
            return inConflict ? PositionVerdict.Conflict : PositionVerdict.Nothing;

        var fromPlex = plexChanged;
        if (plexChanged && shokoChanged)
        {
            // A missing time makes its side not newer. Shoko's "last updated" can be later than the position's change,
            // which only makes Plex lose more often. Another tool can save a position with an older date of its own, so
            // Plex also has to be later than a change the plugin saw. Shoko needs both: "last updated" moves without a
            // change of the position, and an import can save an old position now, with its own old date.
            var plexNewer = plex.LastViewedAt - shoko.LastUpdatedAt >= CertainlyNewer
                && (shoko.PositionChangedAt is null || plex.LastViewedAt - shoko.PositionChangedAt >= CertainlyNewer);
            var shokoNewer = shoko.PositionChangedAt - plex.LastViewedAt >= CertainlyNewer
                && shoko.LastUpdatedAt - plex.LastViewedAt >= CertainlyNewer;
            if (!plexNewer && !shokoNewer)
                return PositionVerdict.Conflict;
            fromPlex = plexNewer;
        }

        var winnerMs = fromPlex ? plexMs : shokoMs;
        // The other side's old position does not come back (W-1).
        if (winnerMs == 0)
            return PositionVerdict.Store;
        if (IsPastThreshold(winnerMs, plex.DurationMs, thresholdPercent))
            return fromPlex ? PositionVerdict.PlexPastThreshold : PositionVerdict.ShokoPastThreshold;
        if (fromPlex)
            return PositionVerdict.ToShoko;
        // Nothing is written to Plex by a guessed threshold (I-5).
        return thresholdPercent is null ? PositionVerdict.ShokoPastThreshold : PositionVerdict.ToPlex;
    }

    /// <summary>Whether two positions count as the same. One that counts as none is the same only as another such.</summary>
    public static bool Same(long a, long b) => Math.Abs(OrNone(a) - OrNone(b)) < SameWithinMs;

    /// <summary>
    /// Whether Plex would count an item stopped there as played (I-5). Without a duration the percentage is unknown, and it
    /// counts as reached.
    /// </summary>
    /// <param name="thresholdPercent">The server's played threshold, or null when it can't be read.</param>
    public static bool IsPastThreshold(long positionMs, long durationMs, int? thresholdPercent) =>
        durationMs <= 0 || (Int128)positionMs * 100 >= (Int128)durationMs * (thresholdPercent ?? FallbackThreshold);

    /// <summary>The position, or 0 when it counts as none.</summary>
    public static long OrNone(long positionMs) => positionMs < NoneBelowMs ? 0 : positionMs;
}
