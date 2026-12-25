using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Finds the Plex item and the Shoko file of one request (<c>specs/resume-position.md</c>, I-1 and T-5) in the latest
/// listing of the libraries. A run hands its own over. Without a usable one the libraries are listed here, at most once
/// an hour. Used by one run or request at a time.
/// </summary>
public sealed class PositionLookup(IPlexClient plex, IPlexPositions items, IShokoPositions shoko, TimeProvider time)
{
    private static readonly TimeSpan ListsAgainAfter = TimeSpan.FromHours(1);

    private PlexListing? _latest;

    /// <summary>When this class last began to list the libraries, whatever came of it.</summary>
    private DateTimeOffset? _listedAt;

    /// <summary>Keeps the listing of a run in place of an older one.</summary>
    public void Keep(PlexListing listing) => _latest = listing;

    /// <summary>
    /// The item and the file of the request, which names one of them, with the item as Plex has it now and the file's
    /// path; <c>null</c> when there is no such pair or a run would leave it alone too.
    /// </summary>
    /// <param name="source">What the settings say now. A listing made with anything else is not used.</param>
    /// <param name="changed">Whether the settings have changed since <paramref name="source"/> was read.</param>
    /// <exception cref="PlexException">Plex could not be read.</exception>
    /// <exception cref="ShokoException">Shoko could not be read.</exception>
    internal async Task<(PlexItem Item, ShokoVideoEntry File, string Path)?> FindAsync(
        PositionRequest request, ListingSource source, ReconcileRules rules, Func<bool> changed, CancellationToken stop)
    {
        PlexItem? named = null;
        if (request.RatingKey is { } key)
        {
            named = await items.GetItemAsync(key, stop).ConfigureAwait(false);
            // Asked here too, so that such an item does not make the libraries be listed.
            if (named is null || !IsSynced(named, source, rules))
                return null;
        }
        if ((request.FileId ?? FileAt(named, source)) is not { } fileId || shoko.GetFile(fileId) is not { AbsolutePaths.Count: > 0 } file)
            return null;
        var listing = _latest?.Source == source ? _latest : null;
        for (var listedAgain = false; ; listedAgain = true)
        {
            var listedItems = listing is null ? [] : ItemsOf(file, listing);
            // Two episodes in one file always look like that, so listing again would mostly find the same.
            if (listedItems.Count > 1)
                return null;
            if (listing is not null
                && listedItems is [var listed]
                && (named is null || named.RatingKey == listed.RatingKey)
                // Read again when it was named, because listing the libraries can take minutes.
                && await items.GetItemAsync(listed.RatingKey, stop).ConfigureAwait(false) is { } item
                // Else the listing is older than the item, and can't say who shares a path the item has got since.
                && item.Paths == listed.Paths)
            {
                return Pair(item, file, listing, source, rules);
            }
            // Plex may have scanned the file anew since: the item then has another key or other paths.
            if (listedAgain)
                return null;
            listing = await ListAsync(source, changed, stop).ConfigureAwait(false);
        }
    }

    /// <summary>The item with its one file; <c>null</c> when the settings or I-1 leave it out.</summary>
    private (PlexItem Item, ShokoVideoEntry File, string Path)? Pair(
        PlexItem item, ShokoVideoEntry file, PlexListing listing, ListingSource source, ReconcileRules rules)
    {
        if (!IsSynced(item, source, rules))
            return null;
        var matcher = new PathMatcher([file], source.PathMap);
        return PositionCandidates.FileOf(item, Lookup, listing.Index) is var (_, path) ? (item, file, path) : null;

        // The matcher knows this file only, so Shoko is asked whether another one is at the same path.
        PathLookup Lookup(string plexPath) =>
            matcher.Lookup(plexPath) is Match { Path: { } at } match && shoko.FileAtPath(at) == file.VideoId ? match : new NoMatch();
    }

    private static bool IsSynced(PlexItem item, ListingSource source, ReconcileRules rules) =>
        source.Sections.Contains(item.Section) && (!item.IsFilm || rules.Confirms(item.Section, source.Server));

    /// <summary>
    /// The Shoko file at the first path of the item; <c>null</c> when there is none. The other paths must be the same
    /// file's (I-1), which <see cref="Pair"/> checks.
    /// </summary>
    private int? FileAt(PlexItem? item, ListingSource source) =>
        item is { Paths.Count: > 0 }
            ? shoko.FileAtPath(new PathMatcher([], source.PathMap).Rewrite(PathMatcher.Normalize(item.Paths[0])))
            : null;

    /// <summary>The items at any path of the file, each once.</summary>
    private static List<PlexItem> ItemsOf(ShokoVideoEntry file, PlexListing listing) =>
        [.. file.AbsolutePaths.SelectMany(listing.Index.ItemsAt).DistinctBy(item => item.RatingKey, StringComparer.Ordinal)];

    /// <summary>
    /// Lists the selected libraries without their history; <c>null</c> when that was tried within the last hour, or
    /// when the settings change meanwhile, because the client then reads from the new server.
    /// </summary>
    private async Task<PlexListing?> ListAsync(ListingSource source, Func<bool> changed, CancellationToken stop)
    {
        var now = time.GetUtcNow();
        // A time in the future is one from before the clock was set back.
        if (_listedAt <= now && now - _listedAt < ListsAgainAfter)
            return null;
        _listedAt = now;
        var sections = await plex.GetSectionsAsync(stop).ConfigureAwait(false);
        var found = new List<PlexItem>();
        foreach (var id in source.Sections)
        {
            if (changed())
                return null;
            // A library that is gone or of another type is left out, as in a run.
            if (sections.FirstOrDefault(section => section.Key == id) is not { } library || !PlexSectionTypes.CanBeSynced(library.Type))
                continue;
            found.AddRange(library.Type == PlexSectionTypes.Movie
                ? await plex.ListFilmsAsync(id, stop).ConfigureAwait(false)
                : await plex.ListEpisodesAsync(id, stop).ConfigureAwait(false));
        }
        if (changed())
            return null;
        return _latest = new PlexListing(source, found);
    }
}
