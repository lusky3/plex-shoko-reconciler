using Shoko.Abstractions.Plugin;

namespace Shoko.Plugin.PlexReconciler;

/// <summary>
/// Plugin entry point. Shoko instantiates it through the public parameterless constructor, so it holds no state.
/// Service registration, the settings page and the embedded web UI arrive in later phases.
/// </summary>
public class Plugin : IPlugin
{
    /// <summary>Must match the <c>id</c> in <c>manifest.json</c>.</summary>
    public Guid ID => new("d043353b-3a04-449b-9dd8-71d7c039987b");

    public string Name => "Plex AniDB Reconciler";
}
