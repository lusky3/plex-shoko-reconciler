using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>Shoko could not give or take what the reconciler asked for (the Shoko-side twin of PlexException).</summary>
public sealed class ShokoException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Everything one run reads from Shoko: its files and the AniDB MyList index.</summary>
/// <param name="FetchedAt">
/// When this run read a non-empty MyList from Shoko; <c>null</c> for an empty one. Not the time Shoko fetched it from
/// AniDB, which Shoko does not expose.
/// </param>
/// <param name="Fresh">Whether the MyList may drive R2/R3 writes.</param>
public sealed record ShokoSnapshot(
    IReadOnlyList<ShokoVideoEntry> Files,
    MyListIndex Index,
    DateTimeOffset? FetchedAt,
    bool Fresh)
{
    /// <summary>How many MyList rows were read.</summary>
    public int MylistRows => Index.RowCount;

    /// <summary>How many distinct MyList ids those rows had.</summary>
    public int MylistIds => Index.MylistIdCount;
}

/// <summary>Read side of Shoko, behind a seam so the runner is testable without Shoko.</summary>
public interface IShokoSnapshotReader
{
    /// <exception cref="ShokoException">The MyList could not be read.</exception>
    Task<ShokoSnapshot> ReadAsync(CancellationToken ct);

    /// <summary>Re-reads one video right now, for the pre-write check; <c>null</c> when Shoko no longer has it.</summary>
    ShokoVideoEntry? GetVideo(int videoId);
}

/// <summary>Shoko's MyList as it is in Shoko's own cache, read without ever asking AniDB.</summary>
public interface IMyListCache
{
    /// <summary>The cached MyList; empty when Shoko has none yet. Never starts an HTTP or UDP request.</summary>
    Task<MyListIndex> ReadCachedAsync(CancellationToken ct);
}

/// <summary>Shoko's users and their watch data, for the pairs of Plex accounts and Shoko users.</summary>
public interface IShokoUserReader
{
    /// <exception cref="ShokoException">The users could not be listed.</exception>
    ShokoUserList ListUsers();

    /// <exception cref="ShokoException">No such user, or the watch data could not be read.</exception>
    ShokoUserWatches ReadWatches(int shokoUserId);
}

/// <summary>
/// Write side of Shoko: one user's watch data of one video. A <c>shokoUserId</c> of <c>null</c> is the owner; any
/// other names a mapped user, and is refused when it is the owner's or Shoko's AniDB user.
/// </summary>
public interface IShokoWatchWriter
{
    /// <exception cref="ShokoException">No such video or user, or the mapped user is refused or could not be looked up.</exception>
    ShokoUserStats ReadStats(int videoId, int? shokoUserId = null);

    /// <summary>Saves <paramref name="when"/> (whole seconds, UTC) as the video's last played time.</summary>
    /// <exception cref="ShokoException">
    /// No such video or user, the mapped user is refused or could not be looked up, or the save failed.
    /// </exception>
    Task WriteWatchedAsync(int videoId, DateTimeOffset when, CancellationToken ct, int? shokoUserId = null);
}

/// <summary>
/// Shoko's resume positions: the owner's through <see cref="ForOwner"/>, a mapped user's by id. An id is refused when it
/// is the owner's or Shoko's AniDB user. Every failure is a <see cref="ShokoException"/>.
/// </summary>
public interface IShokoPositions
{
    /// <summary>
    /// The positions of the user the Plex owner syncs with now. A run asks once, so that settings changed while it runs
    /// don't mix two users.
    /// </summary>
    IOwnerPositions ForOwner();

    ShokoPosition Read(int videoId, int shokoUserId);

    /// <inheritdoc cref="IOwnerPositions.SaveAsync"/>
    Task<ShokoPosition> SaveAsync(int videoId, long positionMs, int shokoUserId);

    /// <summary>The file's id and paths; the other fields are left empty. <c>null</c> when Shoko does not have it.</summary>
    ShokoVideoEntry? GetFile(int videoId);

    /// <summary>
    /// The id of the video at this path, compared as <see cref="PathMatcher"/> does; <c>null</c> when there is none or
    /// more than one.
    /// </summary>
    int? FileAtPath(string shokoPath);
}

/// <summary>
/// The resume positions of one Shoko user, the one the Plex owner synced with when this was asked for. Every failure is
/// a <see cref="ShokoException"/>, also when that user no longer exists.
/// </summary>
public interface IOwnerPositions
{
    int UserId { get; }

    /// <summary>The watch data of every file that has some, by Shoko file id.</summary>
    IReadOnlyDictionary<int, ShokoPosition> ReadAll();

    ShokoPosition Read(int videoId);

    /// <summary>
    /// Saves the position and nothing else, and returns what Shoko kept of it: it shortens a position that is longer
    /// than the file. The time is <c>null</c> when someone else has saved another position by then.
    /// </summary>
    Task<ShokoPosition> SaveAsync(int videoId, long positionMs);
}

/// <summary>
/// Queues a manually linked video's episodes on AniDB as generic entries (no file to add), through Shoko's own MyList
/// sync. Never throws: every failure is a detail value.
/// </summary>
public interface IShokoGenericSync
{
    /// <param name="retryWhenBusy">
    /// Whether to wait and ask again when another MyList sync holds Shoko's lock. False asks once: the caller already
    /// saw a busy answer in this run and must not make every further file wait in turn.
    /// </param>
    /// <returns>One of the <c>anidb_*</c> detail values of <see cref="Reasons"/>.</returns>
    Task<string> SyncAsync(int videoId, CancellationToken cancellationToken, bool retryWhenBusy = true);
}
