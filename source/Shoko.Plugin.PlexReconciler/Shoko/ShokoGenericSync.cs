using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Models;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// <see cref="IMylistService"/> adapter: plans Shoko's episode MyList sync for a manually linked video, keeps only the
/// generic-entry steps of its own episodes, and applies those. Shoko's sync is the only supported way to queue a
/// generic entry; the plan is filtered so nothing else it would do (imports, removals, file entries, other episodes)
/// is applied.
/// </summary>
public sealed class ShokoGenericSync(
    IVideoService videos,
    IMylistService mylist,
    IUserService users,
    IReconcileSettings settings,
    TimeProvider time,
    ILogger<ShokoGenericSync> logger) : IShokoGenericSync
{
    private const int Attempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private static readonly MylistSyncOptions PlanOptions = new()
    {
        PlanOnly = true,
        Targets = MylistSyncTargets.Episodes,
        ReadWatched = false,
        ReadUnwatched = false,
        SetWatched = true,
        SetUnwatched = false,
        WatchedSyncMode = MylistWatchedSyncMode.TrustLocal,
        UpdateStates = false,
        DeleteType = MylistDeleteType.DeleteLocalOnly,
    };

    public async Task<string> SyncAsync(int videoId, CancellationToken cancellationToken, bool retryWhenBusy = true)
    {
        try
        {
            var (video, user) = ShokoWatchWriter.Resolve(videos, users, settings, videoId);
            if (!user.IsAnidbUser)
                return Reasons.AnidbNotAnidbUser;

            var episodes = video.Episodes;
            var anidbEpisodeIds = video.CrossReferences
                .Select(x => x.AnidbEpisodeID)
                .Where(id => id != 0)
                .ToHashSet();
            if (episodes.Count == 0 || anidbEpisodeIds.Count == 0)
                return Reasons.AnidbNothingPlanned;

            var attempts = retryWhenBusy ? Attempts : 1;
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                if (attempt > 1)
                    await Task.Delay(RetryDelay, time, cancellationToken).ConfigureAwait(false);

                var planned = await mylist.SyncAsync(episodes, PlanOptions, cancellationToken).ConfigureAwait(false);
                if (planned is null)
                    continue;

                var kept = Keep(planned.Plan.Actions, anidbEpisodeIds);
                if (kept.Count == 0)
                    return Reasons.AnidbNothingPlanned;

                var applied = await mylist.ApplySyncPlanAsync(planned.Plan with { Actions = kept }, cancellationToken).ConfigureAwait(false);
                if (applied is not null)
                    return Reasons.AnidbGenericQueued;
            }

            return Reasons.AnidbSyncBusy;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "AniDB generic-entry sync of video {VideoId} failed ({Type})", videoId, ex.GetType().Name);
            return Reasons.AnidbSyncFailed;
        }
    }

    /// <summary>
    /// The steps that add a generic entry for, or export a watch date to, one of <paramref name="anidbEpisodeIds"/>:
    /// no file entries, no imports, no removals, no steps without a watch date.
    /// </summary>
    internal static IReadOnlyList<MylistSyncAction> Keep(IReadOnlyList<MylistSyncAction> actions, IReadOnlySet<int> anidbEpisodeIds) =>
        actions
            .Where(a => a.Kind is MylistSyncActionKind.ExportEntryAddition or MylistSyncActionKind.ExportWatchedState
                && a.Video is null
                && a.WatchedAt is not null
                && a.AnidbEpisode is { } episode
                && anidbEpisodeIds.Contains(episode.AnidbID))
            .ToList();
}
