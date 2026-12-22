using Shoko.Abstractions.User.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// <see cref="IUserService"/> + <see cref="IUserDataService"/> adapter: Shoko's users, and what one of them has
/// watched.
/// </summary>
public sealed class ShokoUserReader(
    IUserService users,
    IUserDataService userData,
    IReconcileSettings settings,
    TimeZoneInfo? serverZone = null) : IShokoUserReader
{
    /// <summary>The zone a last-played date without a kind is in: the server's own, unless a test names one.</summary>
    private readonly TimeZoneInfo _serverZone = serverZone ?? TimeZoneInfo.Local;

    public ShokoUserList ListUsers()
    {
        try
        {
            var all = users.GetUsers()
                .OrderBy(u => u.LocalID)
                .Select(u => new ShokoUserInfo(u.LocalID, u.Username, u.IsAnidbUser))
                .ToList();
            return new ShokoUserList(all, ShokoWatchWriter.OwnerId(users, settings));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ShokoException($"Shoko's users could not be listed ({ex.GetType().Name})", ex);
        }
    }

    public ShokoUserWatches ReadWatches(int shokoUserId)
    {
        try
        {
            var user = users.GetUserByID(shokoUserId) ?? throw new ShokoException($"Shoko user {shokoUserId} not found");
            // Both of Shoko's sequences are lazy, so they are read to the end here, inside the try.
            var byVideo = userData.GetVideoUserDataForUser(user).ToDictionary(
                d => d.VideoID,
                d => new ShokoUserStats(d.PlaybackCount, Utc(d.LastPlayedAt)));
            var episodes = userData.GetEpisodeUserDataForUser(user)
                // Shoko can hold a date with a play count of 0, and does not call that watched.
                .Where(d => (d.IsWatched || d.LastPlayedAt is not null) && d.Episode is not null)
                .Select(d => new EpisodeWatch(d.Episode!.AnidbEpisodeID, Utc(d.LastPlayedAt)))
                .ToList();
            return new ShokoUserWatches(byVideo, episodes);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ShokoException))
        {
            throw new ShokoException($"Shoko's watch data could not be read ({ex.GetType().Name})", ex);
        }
    }

    private DateTimeOffset? Utc(DateTime? value) =>
        value is { } at ? ShokoTime.FromServerLocal(at, _serverZone) : null;
}
