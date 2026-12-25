using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Saves the positions of paired users from Plex's webhooks to their Shoko user (<c>specs/resume-position.md</c>, B). It has
/// no <see cref="Storage.PositionStore"/> on purpose: nothing is stored for them (B-1). Used by one request at a time.
/// </summary>
/// <param name="logger">Of <see cref="PositionSync"/>, which this is a part of, so that all copies are logged under one name.</param>
public sealed class PairedPositions(
    IPlexPositions plex,
    IShokoPositions shoko,
    PairedCopies copies,
    TimeProvider time,
    ILogger<PositionSync> logger)
{
    /// <summary>
    /// Shoko's time of the plugin's last save for each paired user and file, so that it is not taken for a player's (B-3).
    /// The owner's saves don't need it. Those older than <see cref="OwnSavesKept"/> are removed at the next save.
    /// </summary>
    private readonly Dictionary<(int FileId, int ShokoUserId), DateTimeOffset> _ownSaves = [];

    /// <summary>Far longer than a request waits behind a run.</summary>
    private static readonly TimeSpan OwnSavesKept = TimeSpan.FromDays(1);

    /// <summary>
    /// Copies the position of the webhook, to their Shoko user only and whatever Shoko's is (B-1, B-2). The caller has
    /// checked the user's pair and history.
    /// </summary>
    /// <param name="found">The item and the file of the request. What the item says about a view is the owner's.</param>
    /// <param name="server">The Plex URL the item was read from.</param>
    /// <param name="budget">How many writes may be made; with 0 the copy is listed as capped.</param>
    /// <param name="settingsChanged">Whether the settings changed so that nothing may be written any more.</param>
    /// <returns>What a run would list for it; <c>null</c> when there is nothing to copy.</returns>
    internal async Task<Outcome?> CopyAsync(
        PositionRequest request,
        (PlexItem Item, ShokoVideoEntry File, string Path) found,
        string server,
        int budget,
        Func<bool> settingsChanged,
        CancellationToken stop)
    {
        if (request is not { User: { } user, PositionMs: { } positionMs })
            return null;
        var (item, file, path) = found;
        if (PositionPlanner.IsPastThreshold(positionMs, item.DurationMs, await ThresholdAsync(stop).ConfigureAwait(false)))
            return null;
        if (settingsChanged() || stop.IsCancellationRequested)
            return null;
        // Read only now, right before the save (A-1).
        var held = shoko.Read(file.VideoId, user.ShokoUserId);
        if (held.Watched || held.OwnTimeline || PositionPlanner.Same(held.PositionMs, positionMs) || IsNewer(held, file.VideoId, user, request.ArrivedAt))
            return null;
        // Asked again: nothing comes between this and the save.
        if (settingsChanged() || stop.IsCancellationRequested)
            return null;
        var pair = new PositionPair(item with { ViewOffsetMs = positionMs }, file, path, held, null);
        var action = PositionRows.Row(pair, ActionKind.CopyPosition, Reasons.PositionPlexNewer) with { User = user };
        var result = budget > 0 ? await SaveAsync(pair, user).ConfigureAwait(false) : new CopyResult(Status.Capped);
        if (result.Status is Status.Applied or Status.Failed)
        {
            copies.Add(new PairedCopy(
                server, pair.Key, user.PlexAccountId, positionMs, held.PositionMs, time.GetUtcNow(), result.Status == Status.Applied));
        }
        return PositionRows.Listed(action, pair, result.Status, result.Detail);
    }

    /// <summary>
    /// Whether someone else saved the user's data for the file later than 2 minutes before the webhook arrived (B-3). A
    /// position without a time counts as saved then.
    /// </summary>
    private bool IsNewer(ShokoPosition held, int fileId, SyncUser user, DateTimeOffset arrivedAt) =>
        held.LastUpdatedAt is { } savedAt
            ? arrivedAt - savedAt < PositionPlanner.CertainlyNewer
                && !(_ownSaves.TryGetValue((fileId, user.ShokoUserId), out var own) && own == savedAt)
            : held.PositionMs > 0;

    /// <summary>Plex's played threshold; <c>null</c>, and with it the usual one, when it can't be read (I-5).</summary>
    private async Task<int?> ThresholdAsync(CancellationToken stop)
    {
        try
        {
            return await plex.GetPlayedThresholdAsync(stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (!PositionErrors.IsStop(ex, stop))
        {
            logger.LogWarning("Plex's played threshold could not be read ({Error}); {Percent}% is used", PositionErrors.TextOf(ex), PositionPlanner.FallbackThreshold);
            return null;
        }
    }

    /// <summary>
    /// Saves the pair's Plex position for a paired user. A save that throws counts when Shoko has the position all the
    /// same (A-6).
    /// </summary>
    private async Task<CopyResult> SaveAsync(PositionPair pair, SyncUser user)
    {
        try
        {
            var saved = await shoko.SaveAsync(pair.FileId, pair.PlexMs, user.ShokoUserId).ConfigureAwait(false);
            Remember((pair.FileId, user.ShokoUserId), saved.LastUpdatedAt);
            return new CopyResult(Status.Applied);
        }
        catch (Exception ex)
        {
            // Not remembered as ours, on purpose: the time Shoko shows now can be of another save. A stop within 2 minutes
            // is dropped then, which is the safe side.
            if (ShokoHolds())
                return new CopyResult(Status.Applied);
            var error = PositionErrors.TextOf(ex);
            logger.LogWarning("The resume position of Plex item {RatingKey} and Shoko file {FileId} was not copied ({Error})", pair.Key, pair.FileId, error);
            return new CopyResult(Status.Failed, error);
        }

        bool ShokoHolds()
        {
            try
            {
                return PositionPlanner.Same(shoko.Read(pair.FileId, user.ShokoUserId).PositionMs, pair.PlexMs);
            }
            catch (Exception)
            {
                return false; // the failure of the save is the one to report
            }
        }
    }

    /// <summary>Keeps the time of an own save, or forgets the one before when Shoko's answer has none that is ours.</summary>
    private void Remember((int FileId, int ShokoUserId) key, DateTimeOffset? savedAt)
    {
        var now = time.GetUtcNow();
        foreach (var (old, _) in _ownSaves.Where(save => now - save.Value > OwnSavesKept).ToList())
            _ownSaves.Remove(old);
        if (savedAt is { } at)
            _ownSaves[key] = at;
        else
            _ownSaves.Remove(key);
    }
}
