using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// The settings a listing of the Plex libraries is made with, copied, because a save can change the live settings in
/// place. A listing says nothing once one of them differs.
/// </summary>
/// <param name="Sections">The selected libraries, each once, in the order of the settings.</param>
public sealed record ListingSource(string Server, EquatableArray<int> Sections, EquatableArray<PathMapEntry> PathMap)
{
    public static ListingSource Of(string? plexUrl, ReconcileRules rules) => new(
        plexUrl ?? "",
        // A file edited by hand can name a library twice.
        new EquatableArray<int>((rules.PlexSections ?? []).Distinct()),
        new EquatableArray<PathMapEntry>(rules.PathMap ?? []));
}

/// <summary>Every item of the selected Plex libraries that could be read, by the file it uses.</summary>
/// <param name="complete">
/// Whether every selected library was read, so that an item not among <paramref name="items"/> is gone from the selected
/// libraries.
/// </param>
public sealed class PlexListing(ListingSource source, IEnumerable<PlexItem> items, bool complete = false)
{
    public bool Complete { get; } = complete;

    public ListingSource Source { get; } = source;

    public PlexFileIndex Index { get; } = new(items, source.PathMap);
}
