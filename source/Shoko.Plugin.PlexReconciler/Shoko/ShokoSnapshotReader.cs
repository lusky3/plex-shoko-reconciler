using System.Globalization;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Models;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// <see cref="IVideoService"/> + <see cref="IMylistService"/> adapter (SPEC 5.1): Shoko's files as
/// <see cref="ShokoVideoEntry"/>s and its AniDB MyList as a <see cref="MyListIndex"/>.
/// <para>
/// <c>IMylistService</c> exposes no "last fetched" time. <c>GetEntriesAsync(Auto)</c> serves Shoko's cache while Shoko
/// considers it fresh and refetches from AniDB otherwise, so the time of a successful, non-empty read is the freshness
/// reference; an empty MyList counts as never fetched (stale). The age is still checked against
/// <c>SnapshotMaxAgeHours</c> through <see cref="SnapshotFreshness"/>, so a source that reports an older time gates
/// R2/R2b without further changes here.
/// </para>
/// </summary>
public sealed class ShokoSnapshotReader(
    IVideoService videos,
    IMylistService mylist,
    IReconcileSettings settings,
    TimeProvider time) : IShokoSnapshotReader
{
    public async Task<ShokoSnapshot> ReadAsync(CancellationToken ct)
    {
        IReadOnlyList<MylistEntry> entries;
        try
        {
            entries = await mylist.GetEntriesAsync(MylistFetchMode.Auto, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ShokoException($"MyList unavailable ({ex.GetType().Name})", ex);
        }

        var now = time.GetUtcNow();
        DateTimeOffset? fetchedAt = entries.Count == 0 ? null : now;
        var maxAge = TimeSpan.FromHours(settings.Current.SnapshotMaxAgeHours);
        var fresh = fetchedAt is { } at && SnapshotFreshness.IsFresh(now - at, maxAge);
        var files = videos.GetAllVideos().Select(ToEntry).ToList();
        return new ShokoSnapshot(files, new MyListIndex(entries.Select(ToSnapshotEntry)), fetchedAt, fresh);
    }

    public ShokoVideoEntry? GetVideo(int videoId) => videos.GetVideoByID(videoId) is { } video ? ToEntry(video) : null;

    internal static MyListSnapshotEntry ToSnapshotEntry(MylistEntry entry) => new(
        entry.FileID == 0 ? null : entry.FileID,
        entry.EpisodeID == 0 ? null : entry.EpisodeID,
        entry.AnimeID == 0 ? null : entry.AnimeID,
        entry.ViewedAt is { } viewed ? ToOffset(viewed) : null,
        entry.State.ToString(),
        entry.IsViewed);

    internal static ShokoVideoEntry ToEntry(IVideo video)
    {
        var crossReferences = video.CrossReferences;
        var episodeIds = crossReferences.Select(x => x.AnidbEpisodeID).Where(id => id != 0).Distinct().Order();
        var animeId = crossReferences.Select(x => x.AnidbAnimeID).FirstOrDefault(id => id != 0);
        var release = video.ReleaseInfo;
        return new ShokoVideoEntry(
            video.LocalID,
            AniDbFileId(release),
            new EquatableArray<int>(episodeIds),
            video.IsManuallyLinked,
            new EquatableArray<string>(video.Files.Select(file => file.Path)),
            video.ImportedAt is { } imported ? ToOffset(imported) : null,
            animeId == 0 ? null : animeId,
            release?.Group is { } group ? (string.IsNullOrEmpty(group.ShortName) ? group.Name : group.ShortName) : null);
    }

    /// <summary>The AniDB file id of a release, or <c>null</c> when AniDB did not identify the file.</summary>
    internal static int? AniDbFileId(global::Shoko.Abstractions.Video.Release.IReleaseInfo? release)
    {
        if (release is null || !string.Equals(release.ProviderName, "AniDB", StringComparison.OrdinalIgnoreCase))
            return null;
        if (int.TryParse(release.ID, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            return id;
        var tail = release.ReleaseURI?.TrimEnd('/').Split('/', '?', '=')[^1];
        return int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 ? id : null;
    }

    private static DateTimeOffset ToOffset(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());
}
