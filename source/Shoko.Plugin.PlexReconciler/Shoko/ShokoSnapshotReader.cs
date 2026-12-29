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
/// <c>IMylistService</c> exposes no "last fetched" time (<c>GetEntriesAsync(Auto)</c> refetches from AniDB when
/// Shoko itself considers its cache old).
/// </para>
/// </summary>
public sealed class ShokoSnapshotReader(
    IVideoService videos,
    IMylistService mylist,
    IReconcileSettings settings,
    TimeProvider time) : IShokoSnapshotReader, IMyListCache
{
    /// <summary>
    /// Only <c>Cache</c>: <c>MylistService.ResolveFetchMode</c> keeps a mode that has any transport flag as it is, so the
    /// setting's <c>Http</c> is not added, and <c>GetEntriesAsync</c> skips its HTTP branch (Shoko 6.0.0 and 6.0.1). With
    /// <c>IgnoreTimeCheck</c> a cache that is not empty is returned however old it is; an empty one is returned as it is.
    /// </summary>
    internal const MylistFetchMode CacheOnly = MylistFetchMode.Cache | MylistFetchMode.IgnoreTimeCheck;

    public async Task<MyListIndex> ReadCachedAsync(CancellationToken ct) =>
        new((await mylist.GetEntriesAsync(CacheOnly, ct).ConfigureAwait(false)).Select(ToSnapshotEntry));

    public async Task<ShokoSnapshot> ReadAsync(CancellationToken ct)
    {
        IReadOnlyList<MylistEntry> entries;
        try
        {
            entries = await mylist.GetEntriesAsync(MylistFetchMode.Auto, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ShokoReadiness.IsNotReady(ex))
        {
            throw new ShokoNotReadyException("Shoko is still starting", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ShokoException($"MyList unavailable ({ex.GetType().Name})", ex);
        }

        var now = time.GetUtcNow();
        // The age below is always zero: Shoko does not say when it fetched the MyList, so a non-empty one is taken
        // as fetched now. SnapshotMaxAgeHours (1 or more) therefore changes nothing until Shoko exposes that time.
        DateTimeOffset? fetchedAt = entries.Count == 0 ? null : now;
        var fresh = fetchedAt is { } at && SnapshotFreshness.IsFresh(now - at, MaxAge(settings.Current.SnapshotMaxAgeHours));
        List<ShokoVideoEntry> files;
        try
        {
            files = videos.GetAllVideos().Select(ToEntry).ToList();
        }
        catch (Exception ex) when (ShokoReadiness.IsNotReady(ex))
        {
            throw new ShokoNotReadyException("Shoko is still starting", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Reported like a failed MyList read, so the run ends with a report. Only the type is named: Shoko's
            // own message may hold a path.
            throw new ShokoException($"Shoko's videos could not be listed ({ex.GetType().Name})", ex);
        }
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
        entry.ViewedAt is { } viewed ? ShokoTime.Utc(viewed) : null,
        entry.State.ToString(),
        entry.IsViewed,
        entry.MylistID == 0 ? null : entry.MylistID);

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
            PathsOf(video),
            video.ImportedAt is { } imported ? ShokoTime.Utc(imported) : null,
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
        if (AniDbFileIdFromUri(release.ReleaseURI) is { } fromUri)
            return fromUri;
        if (!string.IsNullOrWhiteSpace(release.ReleaseURI))
            return null;
        return HasProviderName(release.ProviderName, "AniDB") && release.ID is { } id ? PositiveInt(id) : null;
    }

    /// <summary>The fid in an AniDB file page URL, current (<c>/file/&lt;fid&gt;</c>) or legacy (<c>animedb.pl</c>).</summary>
    private static int? AniDbFileIdFromUri(string? releaseUri)
    {
        if (AniDbUri(releaseUri) is not { } uri)
            return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
            return null;
        if (segments[0].Equals("file", StringComparison.OrdinalIgnoreCase))
            return PositiveInt(segments[1]);
        var legacy = segments[0].Equals("perl-bin", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("animedb.pl", StringComparison.OrdinalIgnoreCase);
        return legacy ? FileIdFromLegacyQuery(uri.Query) : null;
    }

    /// <summary>The URI when it is an http(s) address on anidb.net, else null.</summary>
    private static Uri? AniDbUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
            return null;
        var web = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        var anidb = uri.Host.Equals("anidb.net", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("www.anidb.net", StringComparison.OrdinalIgnoreCase);
        return web && anidb ? uri : null;
    }

    /// <summary><c>?show=file&amp;fid=&lt;fid&gt;</c> in any order; the last usable <c>fid</c> counts.</summary>
    private static int? FileIdFromLegacyQuery(string query)
    {
        var showsFile = false;
        int? fid = null;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = part[..eq];
            var value = part[(eq + 1)..];
            if (key.Equals("show", StringComparison.OrdinalIgnoreCase) && value.Equals("file", StringComparison.OrdinalIgnoreCase))
                showsFile = true;
            else if (key.Equals("fid", StringComparison.OrdinalIgnoreCase) && PositiveInt(value) is { } parsed)
                fid = parsed;
        }
        return showsFile ? fid : null;
    }

    private static int? PositiveInt(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;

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

    /// <summary>The path of each place Shoko has the video at.</summary>
    internal static EquatableArray<string> PathsOf(IVideo video) => new(video.Files.Select(TryGetPath).OfType<string>());

    /// <summary>The path of one place; <c>null</c> when it has none.</summary>
    internal static string? TryGetPath(IVideoFile file)
    {
        try
        {
            var path = file.Path;
            return string.IsNullOrEmpty(path) ? null : path;
        }
        catch (NullReferenceException)
        {
            // Shoko throws this from Path when the location's managed folder was deleted but its record remains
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
}
