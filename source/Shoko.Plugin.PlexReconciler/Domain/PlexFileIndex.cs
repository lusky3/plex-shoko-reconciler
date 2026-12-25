namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>
/// Which Plex items use the file at a Shoko path, by full path as <see cref="PathMatcher"/> compares it. Several items
/// can share a file, for example the two episodes of one file.
/// </summary>
public sealed class PlexFileIndex
{
    private readonly Dictionary<string, List<PlexItem>> _items = new(StringComparer.Ordinal);

    public PlexFileIndex(IEnumerable<PlexItem> items, IEnumerable<PathMapEntry> pathMap)
    {
        var map = new PathMatcher([], pathMap);
        foreach (var item in items)
        {
            foreach (var path in item.Paths)
            {
                var shokoPath = map.Rewrite(PathMatcher.Normalize(path));
                if (!_items.TryGetValue(shokoPath, out var users))
                    _items[shokoPath] = users = [];
                if (!users.Exists(user => user.RatingKey == item.RatingKey))
                    users.Add(item);
            }
        }
    }

    /// <summary>The items with a part at this path, each once.</summary>
    public IReadOnlyList<PlexItem> ItemsAt(string shokoPath) =>
        _items.GetValueOrDefault(PathMatcher.Normalize(shokoPath)) ?? [];
}
