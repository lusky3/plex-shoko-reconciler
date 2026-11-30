namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>What <see cref="PathMatcher.Lookup"/> found for one Plex path (null: nothing).</summary>
public abstract record PathLookup;

/// <summary>Several Shoko files fit the path: the planner reports <c>ambiguous_path</c>.</summary>
/// <param name="Candidates">Their Shoko file ids, sorted.</param>
public sealed record Ambiguous(EquatableArray<int> Candidates) : PathLookup;

/// <summary>
/// One Shoko file for a Plex path. <paramref name="Path"/> is the Shoko absolute path the path-mapped Plex path
/// equals exactly; null means the hit came only from the parent-dir + filename fallback, which can pick the
/// same-named episode of another show, so it must never drive a write.
/// </summary>
public sealed record Match(ShokoVideoEntry File, string? Path) : PathLookup;

/// <summary>One <c>PathMap</c> rule: a Plex path prefix and the Shoko prefix it stands for.</summary>
public sealed record PathMapEntry(string PlexPrefix, string ShokoPrefix);

/// <summary>Maps Plex file paths to Shoko files.</summary>
public sealed class PathMatcher
{
    private readonly List<(string Plex, string Shoko)> _map;
    private readonly Dictionary<string, Dictionary<int, ShokoVideoEntry>> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, ShokoVideoEntry>> _byKey = new(StringComparer.OrdinalIgnoreCase);

    public PathMatcher(IEnumerable<ShokoVideoEntry> files, IEnumerable<PathMapEntry> pathMap)
    {
        // longest Plex prefix first (stable, so equal lengths keep their configured order)
        _map = pathMap
            .Select(m => (Plex: m.PlexPrefix.TrimEnd('/'), Shoko: m.ShokoPrefix.TrimEnd('/')))
            .OrderByDescending(m => m.Plex.Length)
            .ToList();
        foreach (var file in files)
        {
            foreach (var path in file.AbsolutePaths)
            {
                GetOrAdd(_exact, path)[file.VideoId] = file;
                GetOrAdd(_byKey, Key(path))[file.VideoId] = file;
            }
        }
    }

    private static Dictionary<int, ShokoVideoEntry> GetOrAdd(
        Dictionary<string, Dictionary<int, ShokoVideoEntry>> map, string key)
    {
        if (!map.TryGetValue(key, out var files))
            map[key] = files = [];
        return files;
    }

    /// <summary>Parent directory and file name (compared case-insensitively).</summary>
    private static string Key(string path) =>
        string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).TakeLast(2));

    private string Rewrite(string path)
    {
        foreach (var (plex, shoko) in _map)
        {
            // only on a path-component boundary: /plex/anime must not rewrite /plex/animeX
            if (path == plex || path.StartsWith(plex + "/", StringComparison.Ordinal))
                return shoko + path[plex.Length..];
        }
        return path;
    }

    public PathLookup? Lookup(string plexPath)
    {
        var rewritten = Rewrite(plexPath);
        var exact = _exact.GetValueOrDefault(rewritten);
        var candidates = exact is { Count: > 0 } ? exact : _byKey.GetValueOrDefault(Key(plexPath)) ?? [];
        if (candidates.Count > 1)
            return new Ambiguous(candidates.Keys.Order().ToArray());
        if (candidates.Count == 0)
            return null;
        return new Match(candidates.Values.Single(), ReferenceEquals(candidates, exact) ? rewritten : null);
    }
}
