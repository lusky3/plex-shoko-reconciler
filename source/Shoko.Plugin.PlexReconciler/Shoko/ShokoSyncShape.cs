using System.Reflection;
using Shoko.Abstractions.Metadata.Anidb.Models;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// The public properties of Shoko's MyList sync types that this plugin version knows. <see cref="ShokoGenericSync"/>
/// passes Shoko's plan back with only its steps replaced, keeps steps by a few of their properties and sets some of
/// the options, so a property added by a later Shoko would travel, or keep a default, without the plugin having
/// looked at it. The plugin is built against one Shoko.Abstractions version and runs inside whatever Shoko is
/// installed, so the question is asked of the running types.
/// </summary>
internal static class ShokoSyncShape
{
    /// <summary>What Shoko.Abstractions 6.0.0 to 6.0.2-alpha.7 have. A test pins the package the plugin is built against to it.</summary>
    internal static readonly IReadOnlyDictionary<Type, IReadOnlySet<string>> Known = new Dictionary<Type, IReadOnlySet<string>>
    {
        [typeof(MylistSyncPlan)] = new HashSet<string>(StringComparer.Ordinal) { "Actions", "CreatedAt" },
        [typeof(MylistSyncAction)] = new HashSet<string>(StringComparer.Ordinal)
        {
            "AnidbEpisode", "DeleteType", "Description", "Direction", "Entry", "EpisodeUserData", "HasEntry", "HasEpisode",
            "HasLocalEpisode", "HasVideo", "IsEntryConsistent", "Kind", "ShokoEpisode", "State", "Video", "VideoUserData", "WatchedAt",
        },
        [typeof(MylistSyncOptions)] = new HashSet<string>(StringComparer.Ordinal)
        {
            "DeleteType", "FetchMode", "IncludeNoOperations", "PlanOnly", "ReadUnwatched", "ReadWatched", "SetUnwatched", "SetWatched",
            "StorageState", "Targets", "UpdateStates", "WatchedEpisodeMode", "WatchedSyncMode",
        },
    };

    /// <summary>
    /// The properties of the running Shoko's sync types that are not in <see cref="Known"/>, as <c>Type.Property</c>;
    /// empty when there is none. Read once: the types cannot change while Shoko runs.
    /// </summary>
    internal static IReadOnlyList<string> Unknown { get; } = FindUnknown(Known);

    internal static IReadOnlyList<string> FindUnknown(IEnumerable<KeyValuePair<Type, IReadOnlySet<string>>> known) =>
    [
        .. known
            .SelectMany(k => PropertyNames(k.Key).Where(name => !k.Value.Contains(name)).Select(name => $"{k.Key.Name}.{name}"))
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>The public instance properties of a type. A property Shoko removed is not this check's business: using it fails loudly.</summary>
    internal static IEnumerable<string> PropertyNames(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name);
}
