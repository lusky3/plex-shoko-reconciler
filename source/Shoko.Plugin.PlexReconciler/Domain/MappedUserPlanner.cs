namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>
/// Plans one mapped user with the <see cref="ReconcilePlanner"/>: that Plex account's plays, and an index built from
/// the Shoko user's own watch data in place of the MyList. Pure, like the planner itself.
/// </summary>
public static class MappedUserPlanner
{
    /// <param name="items">Items of the selected libraries. Their view count and last view are the owner's.</param>
    /// <param name="history">The plays of this user's Plex account, by rating key.</param>
    /// <param name="watches">What Shoko has as watched for this user's Shoko user.</param>
    public static IReadOnlyList<ReconcileAction> Plan(
        SyncUser user,
        IReadOnlyList<PlexItem> items,
        IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> history,
        PathMatcher matcher,
        ShokoUserWatches watches,
        R2bPolicy r2bPolicy)
    {
        var index = new MyListIndex(IndexRows(matcher.Files, watches));
        return ReconcilePlanner.Plan(PlayedItems(items, history), history, matcher, index, r2bPolicy, snapshotFresh: true)
            .Select(action => action with { User = user })
            .ToList();
    }

    /// <summary>
    /// The items this account has played, with its own number of plays instead of the owner's view data. An item
    /// without a play is left out, because the planner would consider it for R1.
    /// </summary>
    private static List<PlexItem> PlayedItems(
        IReadOnlyList<PlexItem> items, IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> history)
    {
        var played = new List<PlexItem>();
        foreach (var item in items)
        {
            if (history.GetValueOrDefault(item.RatingKey) is { Count: > 0 } plays)
                played.Add(item with { ViewCount = plays.Count, LastViewedAt = null });
        }
        return played;
    }

    /// <summary>
    /// Every Shoko file is listed, so none counts as missing from the MyList. A file and an episode never share a
    /// row: the index then links no file to an episode, which leaves the planner's MyList consistency checks nothing
    /// to compare.
    /// </summary>
    private static IEnumerable<MyListSnapshotEntry> IndexRows(IReadOnlyList<ShokoVideoEntry> files, ShokoUserWatches watches)
    {
        foreach (var file in files)
        {
            var stats = watches.ByVideo.GetValueOrDefault(file.VideoId);
            var watched = stats is { Watched: true };
            yield return Row(file.AniDBFileId, eid: null, stats?.LastWatchedAt, watched);
            if (!watched)
                continue;
            foreach (var eid in file.EpisodeIds)
                yield return Row(fid: null, eid, stats?.LastWatchedAt, watched);
        }
        foreach (var episode in watches.Episodes)
            yield return Row(fid: null, episode.Eid, episode.When, watched: true);
    }

    private static MyListSnapshotEntry Row(int? fid, int? eid, DateTimeOffset? when, bool watched) =>
        new(fid, eid, AnimeId: null, when, State: "", IsViewed: watched);
}
