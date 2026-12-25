using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>Asks <see cref="PositionPlanner"/> about the pairs of one run, with the server's played threshold.</summary>
/// <param name="shokoChangedAt">
/// When the plugin saw the position of the owner's file change to the given one; null when it did not.
/// </param>
internal sealed class PositionDecider(
    IPlexPositions plex, ILogger logger, Func<int, long, DateTimeOffset?> shokoChangedAt, CancellationToken stop)
{
    private bool _thresholdAsked;
    private int? _threshold;

    /// <summary>The threshold is asked for only when one side wins: no other verdict depends on it.</summary>
    public async Task<PositionVerdict> DecideAsync(PositionPair pair)
    {
        var verdict = Decide(null);
        return verdict is PositionVerdict.Nothing or PositionVerdict.Store or PositionVerdict.Conflict
            ? verdict
            : Decide(await ThresholdAsync().ConfigureAwait(false));

        PositionVerdict Decide(int? threshold) => PositionPlanner.Decide(
            new PlexSide(pair.PlexMs, pair.Item.DurationMs, pair.Item.LastViewedAt),
            new ShokoSide(pair.ShokoMs, pair.Shoko.LastUpdatedAt, shokoChangedAt(pair.FileId, pair.ShokoMs)),
            pair.Stored,
            threshold);
    }

    private async Task<int?> ThresholdAsync()
    {
        if (_thresholdAsked || stop.IsCancellationRequested)
            return _threshold;
        _thresholdAsked = true;
        var error = "the server gives none";
        try
        {
            _threshold = await plex.GetPlayedThresholdAsync(stop).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (PositionErrors.IsStop(ex, stop))
                return null;
            error = PositionErrors.TextOf(ex);
        }
        if (_threshold is null)
            logger.LogWarning("Plex's played threshold is not known ({Error}); no resume position is written to Plex in this run", error);
        return _threshold;
    }

    /// <summary>
    /// Plex is asked nothing more. No write follows then, so the usual threshold will do to list what would have been
    /// copied, if the server's was not asked for yet.
    /// </summary>
    public void StopAsking()
    {
        if (_thresholdAsked)
            return;
        _thresholdAsked = true;
        _threshold = PositionPlanner.FallbackThreshold;
    }
}
