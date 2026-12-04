using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Config;

/// <summary>
/// The plugin's settings (SPEC section 4), rendered by Shoko's settings UI from the data annotations below. Secrets
/// carry <see cref="DataType.Password"/> so Shoko masks them on the way out and restores them on the way in.
/// </summary>
public class PlexReconcilerConfig : IPluginConfiguration, IVisibleConfiguration,
    IConfigurationWithCustomValidation<PlexReconcilerConfig>
{
    /// <summary>The smallest valid Plex library section id.</summary>
    public const int MinSectionId = 1;

    /// <summary>Base URL of the Plex Media Server, e.g. <c>http://plex:32400</c>.</summary>
    [Display(Name = "Plex URL", Description = "Base URL of the Plex Media Server, e.g. http://plex:32400.")]
    public string PlexUrl { get; set; } = "";

    /// <summary>The <c>X-Plex-Token</c>. A secret: never logged.</summary>
    [Display(Name = "Plex token", Description = "X-Plex-Token. Set it by linking with Plex on the Plex Reconciler page, or paste one.")]
    [DataType(DataType.Password)]
    public string PlexToken { get; set; } = "";

    /// <summary>Persistent <c>X-Plex-Client-Identifier</c> for plex.tv and the Plex API headers.</summary>
    [Display(Name = "Plex client identifier", Description = "Persistent X-Plex-Client-Identifier sent to plex.tv and the Plex server.")]
    public string PlexClientIdentifier { get; set; } = Guid.NewGuid().ToString("D");

    /// <summary>Plex library section ids that hold anime (each at least 1).</summary>
    [Display(Name = "Plex library sections", Description = "Ids of the Plex library sections that hold anime (each at least 1).")]
    public List<int> PlexSections { get; set; } = [];

    /// <summary>Ordered (Plex prefix, Shoko prefix) pairs; the longest prefix on a path-component boundary wins.</summary>
    [Display(Name = "Path map", Description = "Plex path prefix to Shoko path prefix pairs. The longest prefix on a path boundary wins.")]
    public List<PathMapEntry> PathMap { get; set; } = [];

    /// <summary>Whether a re-watch of a newer release records its own AniDB watch date.</summary>
    [Display(Name = "R2b policy", Description = "Whether re-watching a newer release records its own AniDB watch date (Record) or only reports it (Ignore).")]
    public R2bPolicy R2bPolicy { get; set; } = R2bPolicy.Record;

    /// <summary>Oldest MyList snapshot (hours) that may still drive R2/R2b writes.</summary>
    [Display(Name = "Snapshot max age (hours)", Description = "Oldest MyList snapshot that may still drive R2 and R2b writes.")]
    [Range(1, int.MaxValue)]
    public int SnapshotMaxAgeHours { get; set; } = 26;

    /// <summary>Most writes (R1 + R2 + R2b) one apply run performs.</summary>
    [Display(Name = "Max writes per run", Description = "Most writes (R1, R2, R2b) one apply run performs. 0 allows none.")]
    [Range(0, int.MaxValue)]
    public int MaxWrites { get; set; } = 500;

    /// <summary>Minutes between background full runs; 0 disables polling (webhook-only).</summary>
    [Display(Name = "Poll interval (minutes)", Description = "Minutes between background full runs. 0 disables polling (webhook and event triggers only).")]
    [Range(0, int.MaxValue)]
    [RequiresRestart]
    public int PollMinutes { get; set; } = 15;

    /// <summary>Queue a run when a video is saved as watched in Shoko.</summary>
    [Display(Name = "Run when Shoko marks a file watched", Description = "Queue a run when a video is saved as watched in Shoko (R1).")]
    public bool EnableR1EventTrigger { get; set; } = true;

    /// <summary>Shared secret for the unauthenticated Plex webhook and Tautulli triggers.</summary>
    [Display(Name = "Webhook token", Description = "Shared secret (?token=...) for the Plex Pass webhook and Tautulli trigger. Empty disables the check.")]
    [DataType(DataType.Password)]
    public string WebhookToken { get; set; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Shoko user whose watch data is read and written; <c>null</c> means the first admin user.</summary>
    [Display(Name = "Shoko user id", Description = "Shoko user whose watch data is read and written. Empty uses the first admin user.")]
    public int? ShokoUserId { get; set; }

    /// <summary>The schema cannot constrain list items, so each Plex section id is checked here.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(
        PlexReconcilerConfig config, IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        if (config.PlexSections is { Count: > 0 } && config.PlexSections.Any(id => id < MinSectionId))
            errors[nameof(PlexSections)] = [$"Every Plex section id must be at least {MinSectionId}."];
        return errors;
    }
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
