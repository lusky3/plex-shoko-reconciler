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

    private readonly OwnWrites<(int VideoId, int UserId, long PositionMs)> _writing = new();

    /// <summary>The <c>ProgressDuration</c> property by the type of the watch data, null where there is none.</summary>
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> OwnDuration = new();

    /// <summary>
    /// True while this adapter is saving this very position of the user in the video: the <c>VideoUserDataSaved</c> event
    /// that save raises is the reconciler's own. One with another position is of someone else's save at the same time.
    /// </summary>
    public bool IsWriting(int videoId, int shokoUserId, long positionMs) => _writing.Contains((videoId, shokoUserId, positionMs));

    /// <summary>Whether this is the user the Plex owner syncs with now.</summary>
    public bool IsOwner(int shokoUserId) => shokoUserId == ShokoWatchWriter.OwnerId(users, settings);

    public IOwnerPositions ForOwner() =>
        new Owner(this, Guard("looking up the Shoko user", () => ShokoWatchWriter.ResolveUser(users, settings).LocalID));

    public ShokoPosition Read(int videoId, int shokoUserId) => ReadFor(() => Resolve(videoId, shokoUserId));

    public Task<ShokoPosition> SaveAsync(int videoId, long positionMs, int shokoUserId) =>
        SaveForAsync(() => Resolve(videoId, shokoUserId), positionMs);

    /// <summary>
    /// The owner's way in: the user <see cref="ForOwner"/> found, whatever the settings say later. The check of a mapped
    /// user's id stays with the methods that take one.
    /// </summary>
    private sealed class Owner(ShokoPositions positions, int userId) : IOwnerPositions
    {
        public int UserId => userId;

        public IReadOnlyDictionary<int, ShokoPosition> ReadAll() => positions.ReadAllFor(userId);

        public ShokoPosition Read(int videoId) => positions.ReadFor(() => positions.ResolveOwner(videoId, userId));

        public Task<ShokoPosition> SaveAsync(int videoId, long positionMs) =>
            positions.SaveForAsync(() => positions.ResolveOwner(videoId, userId), positionMs);
    }

    private Dictionary<int, ShokoPosition> ReadAllFor(int ownerId) => Guard("reading the positions", () =>
        // Shoko's sequence is lazy, so it is read to the end here, inside the guard.
        userData.GetVideoUserDataForUser(OwnerUser(ownerId)).ToDictionary(data => data.VideoID, ToPosition));

    private ShokoPosition ReadFor(Func<(IVideo Video, IUser User)> resolve) => Guard("reading the position", () =>
    {
        var (video, user) = resolve();
        return ToPosition(userData.GetVideoUserData(video, user));
    });

    private async Task<ShokoPosition> SaveForAsync(Func<(IVideo Video, IUser User)> resolve, long positionMs)
    {
        var (video, user, keptMs) = Guard("saving the position", () =>
        {
            var (video, user) = resolve();
            // Shoko shortens a position that is longer than the file, and raises its event with the shorter one.
            var kept = video.MediaInfo is { } media ? Math.Min(positionMs, (long)Math.Round(media.Duration.TotalMilliseconds)) : positionMs;
            return (video, user, kept);
        });
        var update = new VideoUserDataUpdate { ProgressPosition = TimeSpan.FromMilliseconds(positionMs) };
        using var mark = _writing.Mark((video.LocalID, user.LocalID, keptMs));
        try
        {
            var saved = ToPosition(
                await userData.SaveVideoUserData(video, user, update, VideoUserDataSaveReason.PlaybackProgress, updateStatsNow: true).ConfigureAwait(false));
            // Shoko can hand out its cached object, which another player's save right after this one changes. The time in
            // it is then that save's too.
            return saved.PositionMs == keptMs ? saved : saved with { PositionMs = keptMs, LastUpdatedAt = null };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Failed("saving the position", ex);
        }
    }

    public ShokoVideoEntry? GetFile(int videoId) => Guard("looking up the file", () =>
        videos.GetVideoByID(videoId) is { } video
            ? new ShokoVideoEntry(video.LocalID, null, EquatableArray<int>.Empty, false, ShokoSnapshotReader.PathsOf(video))
            : null);

    public int? FileAtPath(string shokoPath) => Guard("looking up the file", () =>
    {
        // Shoko's own search wants the path exactly as Shoko writes it, and this one can come from Plex.
        var path = PathMatcher.Normalize(shokoPath);
        var ids = videos.GetAllVideoFiles()
            .Where(file => ShokoSnapshotReader.TryGetPath(file) is { } at && PathMatcher.Normalize(at) == path)
            .Select(file => file.VideoID).Distinct().ToList();
        return ids.Count == 1 ? ids[0] : (int?)null;
    });

    private (IVideo Video, IUser User) Resolve(int videoId, int shokoUserId) =>
        ShokoWatchWriter.Resolve(videos, users, settings, videoId, shokoUserId);

    private (IVideo Video, IUser User) ResolveOwner(int videoId, int ownerId) =>
        (videos.GetVideoByID(videoId) ?? throw new ShokoException($"video {videoId} not found"), OwnerUser(ownerId));

    private IUser OwnerUser(int id) => users.GetUserByID(id) ?? throw new ShokoException($"Shoko user {id} not found");

    internal ShokoPosition ToPosition(IVideoUserData? data) => data is null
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
