using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>An item and its one Shoko file, with the positions one decision is about.</summary>
/// <param name="Path">The file's path as Shoko spells it.</param>
internal sealed record PositionPair(PlexItem Item, ShokoVideoEntry File, string Path, ShokoPosition Shoko, StoredPosition? Stored)
{
    public string Key => Item.RatingKey;

    public int FileId => File.VideoId;

    /// <summary>Only for an item whose position could be read: an unknown one must never pass for none.</summary>
    public long PlexMs => Item.ViewOffsetMs!.Value;

    public long ShokoMs => Shoko.PositionMs;
}

/// <summary>Which items of a run may have their position copied.</summary>
internal static class PositionCandidates
{
    /// <summary>
    /// The items nobody has played whose paths are all one Shoko file that no other item uses (I-1, I-2). Those the run
    /// holds back, or whose position in Plex is not known, are among them: the caller leaves them for a later run.
    /// </summary>
    public static List<(PlexItem Item, ShokoVideoEntry File, string Path)> Of(PositionRun run)
    {
        var index = new PlexFileIndex(run.Items, run.PathMap);
        var found = new List<(PlexItem, ShokoVideoEntry, string)>();
        foreach (var item in run.Items)
        {
            if (item.ViewCount > 0 || run.Played.Contains(item.RatingKey))
                continue;
            var matches = item.Paths.Select(run.Matcher.Lookup).ToList();
            if (matches.FirstOrDefault() is Match { Path: { } path, File: var file }
                && matches.TrueForAll(match => match is Match { Path: not null } other && other.File.VideoId == file.VideoId)
                && file.AbsolutePaths.SelectMany(index.ItemsAt).All(user => user.RatingKey == item.RatingKey))
            {
                found.Add((item, file, path));
            }
        }
        return found;
    }
}
