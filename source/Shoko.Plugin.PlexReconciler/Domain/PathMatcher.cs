using System.Text;

namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>What <see cref="PathMatcher.Lookup"/> found for one Plex path.</summary>
public abstract record PathLookup;

/// <summary>No Shoko file fits the path: the planner reports <c>no_shoko_match</c> or <c>film_not_in_shoko</c>.</summary>
public sealed record NoMatch : PathLookup;

/// <summary>Several Shoko files fit the path: the planner reports <c>ambiguous_path</c>.</summary>
public sealed record Ambiguous : PathLookup;

/// <summary>
/// One Shoko file for a Plex path. <paramref name="Path"/> is the Shoko absolute path (as Shoko spells it) the
/// path-mapped Plex path equals; null means the hit came only from the parent-dir + filename fallback, which can pick
/// the same-named episode of another show, so it must never drive a write.
/// </summary>
public sealed record Match(ShokoVideoEntry File, string? Path) : PathLookup;

/// <summary>
/// One <c>PathMap</c> rule: a Plex path prefix and the Shoko prefix it stands for. Shoko's settings page labels each
/// row of a list of objects by a <c>[Key]</c> member and refuses to register the settings without one, so the Plex
/// prefix (the part that picks the rule) is the key.
/// </summary>
public sealed record PathMapEntry([property: System.ComponentModel.DataAnnotations.Key] string PlexPrefix, string ShokoPrefix);

/// <summary>
/// Maps Plex file paths to Shoko files. Plex and Shoko may run on different systems, so <c>\</c> and <c>/</c> are the
/// same separator everywhere: in Plex paths, Shoko paths and both <c>PathMap</c> prefixes. The same goes for the
/// Unicode form of a name and for repeated separators.
/// </summary>
public sealed class PathMatcher
{
    /// <summary>A Shoko file with one of its paths exactly as Shoko spells it.</summary>
    private sealed record Located(ShokoVideoEntry File, string ShokoPath);

    private readonly List<(string Plex, string Shoko)> _map;
    private readonly Dictionary<string, Dictionary<int, Located>> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, Located>> _byKey = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every Shoko file the matcher was built from, whether or not a Plex item matches it.</summary>
    internal IReadOnlyList<ShokoVideoEntry> Files { get; }

    public PathMatcher(IEnumerable<ShokoVideoEntry> files, IEnumerable<PathMapEntry> pathMap)
    {
        Files = files.ToList();
        // longest Plex prefix first (stable, so equal lengths keep their configured order); a missing rule, or one
        // without a prefix on either side, maps nothing
        _map = (pathMap ?? [])
            .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.PlexPrefix) && !string.IsNullOrWhiteSpace(m.ShokoPrefix))
            .Select(m => (Plex: PrefixKey(m.PlexPrefix), Shoko: PrefixKey(m.ShokoPrefix)))
            .OrderByDescending(m => m.Plex.Length)
            .ToList();
        foreach (var file in Files)
        {
            foreach (var path in file.AbsolutePaths)
            {
                var located = new Located(file, path);
                var normalized = Normalize(path);
                GetOrAdd(_exact, normalized).TryAdd(file.VideoId, located);
                GetOrAdd(_byKey, Key(normalized)).TryAdd(file.VideoId, located);
            }
        }
    }

    private static Dictionary<int, Located> GetOrAdd(Dictionary<string, Dictionary<int, Located>> map, string key)
    {
        if (!map.TryGetValue(key, out var files))
            map[key] = files = [];
        return files;
    }

    /// <summary>
    /// A path as the matcher compares it: <c>/</c> as the only separator, Unicode form C, and one separator where
    /// the path has several in a row. Two at the very start are kept, because they begin a network path. Plex and
    /// Shoko can name the same file in different Unicode forms when they run on different systems.
    /// </summary>
    internal static string Normalize(string path)
    {
        var slashed = FormC(path.Replace('\\', '/'));
        if (!slashed.Contains("//", StringComparison.Ordinal))
            return slashed;
        var result = new StringBuilder(slashed.Length);
        foreach (var c in slashed)
        {
            // position 1 is the second of two leading separators
            if (c != '/' || result.Length == 0 || result[^1] != '/' || result.Length == 1)
                result.Append(c);
        }
        return result.ToString();
    }

    /// <summary>The text in Unicode form C. Text that is not valid Unicode has no such form and is returned as it is.</summary>
    private static string FormC(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    /// <summary>
    /// A path map prefix as the matcher compares it: one separator, no trailing separator. Two prefixes with the
    /// same key are the same rule.
    /// </summary>
    internal static string PrefixKey(string prefix) => Normalize(prefix).TrimEnd('/');

    /// <summary>Parent directory and file name of a normalized path (compared case-insensitively).</summary>
    private static string Key(string path) =>
        string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).TakeLast(2));

    /// <summary>The Shoko path a normalized Plex path stands for; the path itself when no rule fits.</summary>
    internal string Rewrite(string path)
    {
        foreach (var (plex, shoko) in _map)
        {
            // only on a path-component boundary: /plex/anime must not rewrite /plex/animeX
            if (path == plex || path.StartsWith(plex + "/", StringComparison.Ordinal))
                return shoko + path[plex.Length..];
        }
        return path;
    }

    public PathLookup Lookup(string plexPath)
    {
        var normalized = Normalize(plexPath);
        var exact = _exact.GetValueOrDefault(Rewrite(normalized));
        var candidates = exact is { Count: > 0 } ? exact : _byKey.GetValueOrDefault(Key(normalized)) ?? [];
        if (candidates.Count > 1)
            return new Ambiguous();
        if (candidates.Count == 0)
            return new NoMatch();
        var found = candidates.Values.Single();
        return new Match(found.File, ReferenceEquals(candidates, exact) ? found.ShokoPath : null);
    }
}
