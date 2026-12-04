using System.Security.Cryptography;
using Shoko.Abstractions.Config;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Config;

/// <summary>
/// The plugin's settings (SPEC section 4), rendered by Shoko's settings UI. Phase 4 adds the UI attributes
/// (secret masking, sections, descriptions); the shape and defaults are final.
/// </summary>
public class PlexReconcilerConfig : IPluginConfiguration, IVisibleConfiguration
{
    /// <summary>Base URL of the Plex Media Server, e.g. <c>http://plex:32400</c>.</summary>
    public string PlexUrl { get; set; } = "";

    /// <summary>The <c>X-Plex-Token</c>. A secret: never logged.</summary>
    public string PlexToken { get; set; } = "";

    /// <summary>Persistent <c>X-Plex-Client-Identifier</c> for plex.tv and the Plex API headers.</summary>
    public string PlexClientIdentifier { get; set; } = Guid.NewGuid().ToString("D");

    /// <summary>Plex library section ids that hold anime (each at least 1).</summary>
    public List<int> PlexSections { get; set; } = [];

    /// <summary>Ordered (Plex prefix, Shoko prefix) pairs; the longest prefix on a path-component boundary wins.</summary>
    public List<PathMapEntry> PathMap { get; set; } = [];

    /// <summary>Whether a re-watch of a newer release records its own AniDB watch date.</summary>
    public R2bPolicy R2bPolicy { get; set; } = R2bPolicy.Record;

    /// <summary>Oldest MyList snapshot (hours) that may still drive R2/R2b writes.</summary>
    public int SnapshotMaxAgeHours { get; set; } = 26;

    /// <summary>Most writes (R1 + R2 + R2b) one apply run performs.</summary>
    public int MaxWrites { get; set; } = 500;

    /// <summary>Minutes between background full runs; 0 disables polling (webhook-only).</summary>
    public int PollMinutes { get; set; } = 15;

    /// <summary>Queue a run when a video is saved as watched in Shoko.</summary>
    public bool EnableR1EventTrigger { get; set; } = true;

    /// <summary>Shared secret for the unauthenticated Plex webhook and Tautulli triggers.</summary>
    public string WebhookToken { get; set; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Shoko user whose watch data is read and written; <c>null</c> means the first admin user.</summary>
    public int? ShokoUserId { get; set; }
}

/// <summary>Where the runtime reads the current settings (the live Shoko-managed configuration).</summary>
public interface IReconcileSettings
{
    PlexReconcilerConfig Current { get; }

    /// <summary>Applies <paramref name="change"/> to the live settings and persists the result.</summary>
    void Update(Action<PlexReconcilerConfig> change);
}

/// <summary>Settings straight from Shoko's configuration provider, so edits in the UI apply to the next run.</summary>
public sealed class ProviderReconcileSettings(ConfigurationProvider<PlexReconcilerConfig> provider) : IReconcileSettings
{
    private readonly object _gate = new();

    public PlexReconcilerConfig Current => provider.Load(copy: false);

    public void Update(Action<PlexReconcilerConfig> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var config = provider.Load(copy: true);
            change(config);
            provider.Save(config);
        }
    }
}
