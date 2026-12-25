using System.Collections.Concurrent;
using System.Reflection;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// <see cref="IUserDataService"/> adapter for resume positions. A save carries the position alone, with the reason
/// <see cref="VideoUserDataSaveReason.PlaybackProgress"/>, so Shoko neither marks the video watched nor tells AniDB.
/// </summary>
public sealed class ShokoPositions(
    IVideoService videos,
    IUserDataService userData,
    IUserService users,
    IReconcileSettings settings,
    TimeZoneInfo? serverZone = null) : IShokoPositions
{
    /// <summary>The zone a last-updated date without a kind is in: the server's own, unless a test names one.</summary>
    private readonly TimeZoneInfo _serverZone = serverZone ?? TimeZoneInfo.Local;

    private readonly ConcurrentDictionary<(int VideoId, int UserId), int> _writing = new();

    /// <summary>The <c>ProgressDuration</c> property by the type of the watch data, null where there is none.</summary>
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> OwnDuration = new();

    /// <summary>
    /// True while this adapter is saving the user's position in the video: the <c>VideoUserDataSaved</c> event that
    /// save raises is the reconciler's own.
    /// </summary>
    public bool IsWriting(int videoId, int shokoUserId) => _writing.ContainsKey((videoId, shokoUserId));

    public IReadOnlyDictionary<int, ShokoPosition> ReadAll() => Guard("reading the positions", () =>
    {
        var user = ShokoWatchWriter.ResolveUser(users, settings);
        // Shoko's sequence is lazy, so it is read to the end here, inside the guard.
        return userData.GetVideoUserDataForUser(user).ToDictionary(data => data.VideoID, ToPosition);
    });

    public ShokoPosition Read(int videoId, int? shokoUserId = null) => Guard("reading the position", () =>
    {
        var (video, user) = Resolve(videoId, shokoUserId);
        return ToPosition(userData.GetVideoUserData(video, user));
    });

    public async Task<ShokoPosition> SaveAsync(int videoId, long positionMs, int? shokoUserId = null)
    {
        var (video, user) = Guard("saving the position", () => Resolve(videoId, shokoUserId));
        var update = new VideoUserDataUpdate { ProgressPosition = TimeSpan.FromMilliseconds(positionMs) };
        var key = (videoId, user.LocalID);
        _writing.AddOrUpdate(key, 1, (_, n) => n + 1);
        try
        {
            var saved = await userData.SaveVideoUserData(video, user, update, VideoUserDataSaveReason.PlaybackProgress, updateStatsNow: true).ConfigureAwait(false);
            return ToPosition(saved);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Failed("saving the position", ex);
        }
        finally
        {
            if (_writing.AddOrUpdate(key, 0, (_, n) => n - 1) <= 0)
                _writing.TryRemove(new KeyValuePair<(int, int), int>(key, 0));
        }
    }

    public int? FileAtPath(string shokoPath) => Guard("looking up the file", () =>
    {
        var ids = videos.GetVideoFilesByAbsolutePath(shokoPath).Select(file => file.VideoID).Distinct().ToList();
        return ids.Count == 1 ? ids[0] : (int?)null;
    });

    private (IVideo Video, IUser User) Resolve(int videoId, int? shokoUserId) =>
        ShokoWatchWriter.Resolve(videos, users, settings, videoId, shokoUserId);

    private ShokoPosition ToPosition(IVideoUserData? data) => data is null
        ? new ShokoPosition(0, null, false, false)
        : new ShokoPosition(
            (long)Math.Round(data.ProgressPosition.TotalMilliseconds),
            data.LastUpdatedAt == default ? null : ShokoTime.FromServerLocal(data.LastUpdatedAt, _serverZone),
            data.IsWatched,
            HasOwnTimeline(data));

    /// <summary>
    /// Shoko 6.0.1 has <c>ProgressDuration</c>; the 6.0.0 interfaces the plugin builds against do not, so it is looked
    /// up at run time: on the interface, which Shoko implements explicitly, else on the object itself.
    /// </summary>
    private static bool HasOwnTimeline(IVideoUserData data) =>
        OwnDuration.GetOrAdd(
            data.GetType(),
            type => typeof(IVideoUserData).GetProperty("ProgressDuration") ?? type.GetProperty("ProgressDuration"))
            ?.GetValue(data) is not null;

    private static T Guard<T>(string what, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ShokoException))
        {
            throw Failed(what, ex);
        }
    }

    // Only the type is named: Shoko's own message may hold a path.
    private static ShokoException Failed(string what, Exception ex) => new($"{what} failed ({ex.GetType().Name})", ex);
}
