using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// <see cref="IUserDataService"/> adapter: reads and writes one video's watch data for the configured user
/// (<c>ShokoUserId</c>, else the first admin), or for a mapped user named by the caller. Never overwrites: the runner
/// reads <see cref="ReadStats"/> first and skips a watched video, this class only writes what it is told.
/// </summary>
public sealed class ShokoWatchWriter(
    IVideoService videos,
    IUserDataService userData,
    IUserService users,
    IReconcileSettings settings,
    TimeZoneInfo? serverZone = null) : IShokoWatchWriter
{
    /// <summary>The zone a last-played date without a kind is in: the server's own, unless a test names one.</summary>
    private readonly TimeZoneInfo _serverZone = serverZone ?? TimeZoneInfo.Local;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _writing = new();

    /// <summary>
    /// True while this writer is saving the video: the <c>VideoUserDataSaved</c> event that save raises is the
    /// reconciler's own and must not queue another run. (The event's reason cannot tell: Shoko only keeps
    /// <c>Import</c> when an import source is given, which <c>SaveVideoUserData</c> has no parameter for.)
    /// </summary>
    public bool IsWriting(int videoId) => _writing.ContainsKey(videoId);

    public ShokoUserStats ReadStats(int videoId, int? shokoUserId = null)
    {
        var (video, user) = Resolve(videos, users, settings, videoId, shokoUserId);
        var data = userData.GetVideoUserData(video, user);
        return data is null ? new ShokoUserStats(0, null) : new ShokoUserStats(data.PlaybackCount, data.LastPlayedAt is { } at ? ShokoTime.FromServerLocal(at, _serverZone) : null);
    }

    public async Task WriteWatchedAsync(int videoId, DateTimeOffset when, CancellationToken ct, int? shokoUserId = null)
    {
        var (video, user) = Resolve(videos, users, settings, videoId, shokoUserId);
        var update = new VideoUserDataUpdate
        {
            PlaybackCount = 1,
            LastPlayedAt = TruncateToSeconds(when).UtcDateTime,
        };
        _writing.AddOrUpdate(videoId, 1, (_, n) => n + 1);
        try
        {
            await userData.SaveVideoUserData(video, user, update, VideoUserDataSaveReason.None, updateStatsNow: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ShokoException($"saving watch data failed ({ex.GetType().Name})", ex);
        }
        finally
        {
            if (_writing.AddOrUpdate(videoId, 0, (_, n) => n - 1) <= 0)
                _writing.TryRemove(new KeyValuePair<int, int>(videoId, 0));
        }
    }

    /// <summary>Shoko stores whole seconds; the audit trail records exactly what was written.</summary>
    public static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new DateTimeOffset(utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerSecond)), TimeSpan.Zero);
    }

    /// <summary>
    /// The last guard before a mapped user's data is touched, in case Shoko's users changed during a run: it is never
    /// the owner's user, and never Shoko's AniDB user, whose watches Shoko sends on to AniDB.
    /// </summary>
    private static IUser ResolveMappedUser(IUserService users, IReconcileSettings settings, int id)
    {
        try
        {
            if (id == OwnerId(users, settings))
                throw new ShokoException($"Shoko user {id} is the one the Plex owner syncs with");
            var user = users.GetUserByID(id) ?? throw new ShokoException($"Shoko user {id} not found");
            return user.IsAnidbUser ? throw new ShokoException($"Shoko user {id} is Shoko's AniDB user") : user;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ShokoException))
        {
            throw new ShokoException($"Shoko user {id} could not be looked up ({ex.GetType().Name})", ex);
        }
    }

    /// <summary>
    /// The video and the user a caller means, shared by the Shoko adapters: for a <paramref name="shokoUserId"/> of
    /// <c>null</c> the configured user (<c>ShokoUserId</c>, else the first admin), else that mapped user.
    /// </summary>
    /// <exception cref="ShokoException">No such video or user, or the mapped user is refused or could not be looked up.</exception>
    internal static (global::Shoko.Abstractions.Video.IVideo Video, IUser User) Resolve(
        IVideoService videos, IUserService users, IReconcileSettings settings, int videoId, int? shokoUserId = null)
    {
        var video = videos.GetVideoByID(videoId) ?? throw new ShokoException($"video {videoId} not found");
        return (video, shokoUserId is { } id ? ResolveMappedUser(users, settings, id) : ResolveUser(users, settings));
    }

    /// <summary>The user the Plex owner syncs with.</summary>
    /// <exception cref="ShokoException">No such user.</exception>
    internal static IUser ResolveUser(IUserService users, IReconcileSettings settings)
    {
        if (settings.Current.ShokoUserId is { } id)
            return users.GetUserByID(id) ?? throw new ShokoException($"Shoko user {id} not found");
        return DefaultUser(users) ?? throw new ShokoException("no Shoko user");
    }

    /// <summary>
    /// The id of the user the Plex owner syncs with: <c>ShokoUserId</c>, whether or not such a user exists, else the
    /// first admin, else the first user; <c>null</c> when Shoko has none.
    /// </summary>
    internal static int? OwnerId(IUserService users, IReconcileSettings settings) =>
        settings.Current.ShokoUserId ?? DefaultUser(users)?.LocalID;

    private static IUser? DefaultUser(IUserService users)
    {
        var all = users.GetUsers().OrderBy(u => u.LocalID).ToList();
        return all.FirstOrDefault(u => u.IsAdmin) ?? all.FirstOrDefault();
    }
}
