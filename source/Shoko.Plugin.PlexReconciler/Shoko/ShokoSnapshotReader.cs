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
/// Freshness is coarser than SPEC 5.1 asks for: a non-empty MyList counts as fresh and an empty one as stale.
/// <c>IMylistService</c> exposes no "last fetched" time, so the age of Shoko's cache is unknown and is taken as zero
/// (<c>GetEntriesAsync(Auto)</c> refetches from AniDB when Shoko itself considers its cache old). Until Shoko exposes
/// a fetch time, no valid <c>SnapshotMaxAgeHours</c> (1 or more) changes the outcome.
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
        var fresh = fetchedAt is { } at && SnapshotFreshness.IsFresh(now - at, MaxAge(settings.Current.SnapshotMaxAgeHours));
        var files = videos.GetAllVideos().Select(ToEntry).ToList();
        return new ShokoSnapshot(files, new MyListIndex(entries.Select(ToSnapshotEntry)), fetchedAt, fresh);
    }

    /// <summary>Capped at a century: <see cref="TimeSpan.FromHours(double)"/> overflows on a very large setting.</summary>
    internal static TimeSpan MaxAge(int hours) => TimeSpan.FromHours(Math.Min(hours, MaxAgeCapHours));

    private const int MaxAgeCapHours = 24 * 365 * 100;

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
            new EquatableArray<string>(video.Files.Select(TryGetPath).OfType<string>()),
            video.ImportedAt is { } imported ? ToOffset(imported) : null,
            animeId == 0 ? null : animeId,
            ReleaseGroupName(release?.Group));
    }

    /// <summary>
    /// The AniDB file id of a release, or <c>null</c> when the release does not identify an AniDB file.
    /// Shoko 6's built-in <c>AnidbReleaseProvider</c> stores <c>anidb://&lt;ed2k&gt;+&lt;size&gt;</c> in
    /// <see cref="global::Shoko.Abstractions.Video.Release.IReleaseInfo.ID"/> and places the AniDB file id in
    /// <see cref="global::Shoko.Abstractions.Video.Release.IReleaseInfo.ReleaseURI"/>
    /// (<c>https://anidb.net/file/&lt;fid&gt;</c>).
    /// </summary>
    internal static int? AniDbFileId(global::Shoko.Abstractions.Video.Release.IReleaseInfo? release)
    {
        if (release is null)
            return null;
        if (TryParseAniDbFileUri(release.ReleaseURI, out var uriFileId))
            return uriFileId;
        if (!string.IsNullOrWhiteSpace(release.ReleaseURI))
            return null;
        if (HasProviderName(release.ProviderName, "AniDB")
            && int.TryParse(release.ID, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && id > 0)
            return id;
        return null;
    }

    private static bool TryParseAniDbFileUri(string? releaseUri, out int fileId)
    {
        fileId = 0;
        if (string.IsNullOrWhiteSpace(releaseUri))
            return false;
        if (!Uri.TryCreate(releaseUri.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!uri.Host.Equals("anidb.net", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("www.anidb.net", StringComparison.OrdinalIgnoreCase))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2 && segments[0].Equals("file", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out fileId) && fileId > 0;

        if (segments.Length == 2
            && segments[0].Equals("perl-bin", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("animedb.pl", StringComparison.OrdinalIgnoreCase))
        {
            var isFileShow = false;
            var parsedFid = 0;
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                var key = part[..eq];
                var value = part[(eq + 1)..];
                if (key.Equals("show", StringComparison.OrdinalIgnoreCase) && value.Equals("file", StringComparison.OrdinalIgnoreCase))
                    isFileShow = true;
                else if (key.Equals("fid", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var fid)
                    && fid > 0)
                    parsedFid = fid;
            }

            if (isFileShow && parsedFid > 0)
            {
                fileId = parsedFid;
                return true;
            }
        }

        return false;
    }

    private static bool HasProviderName(string? providerName, string target)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            return false;
        foreach (var token in providerName.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals(target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? TryGetPath(IVideoFile file)
    {
        try
        {
            var path = file.Path;
            return string.IsNullOrEmpty(path) ? null : path;
        }
        catch (NullReferenceException)
        {
            return null;
        }
    }

    private static string? ReleaseGroupName(global::Shoko.Abstractions.Video.Release.IReleaseGroup? group)
    {
        if (group is null)
            return null;
        if (!string.IsNullOrWhiteSpace(group.ShortName))
            return group.ShortName.Trim();
        return string.IsNullOrWhiteSpace(group.Name) ? null : group.Name.Trim();
    }

    private static DateTimeOffset ToOffset(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());
}
