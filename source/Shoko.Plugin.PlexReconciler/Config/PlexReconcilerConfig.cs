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

    /// <summary>Longest poll interval: 7 days. A <see cref="PeriodicTimer"/> period must stay well under 49 days.</summary>
    public const int MaxPollMinutes = 7 * 24 * 60;

    /// <summary>Longest snapshot age: one year.</summary>
    public const int MaxSnapshotAgeHours = 365 * 24;

    /// <summary>Base URL of the Plex Media Server, e.g. <c>http://plex:32400</c>.</summary>
    [Display(Name = "Plex URL", Description = "Base URL of the Plex Media Server, e.g. http://plex:32400.")]
    public string PlexUrl { get; set; } = "";

    /// <summary>The <c>X-Plex-Token</c>. A secret: never logged.</summary>
    [Display(Name = "Plex token", Description = "X-Plex-Token. Set it by linking with Plex on the Plex AniDB Reconciler page, or paste one.")]
    [DataType(DataType.Password)]
    public string PlexToken { get; set; } = "";

    /// <summary>Persistent <c>X-Plex-Client-Identifier</c> for plex.tv and the Plex API headers.</summary>
    [Display(Name = "Plex client identifier", Description = "Persistent X-Plex-Client-Identifier sent to plex.tv and the Plex server.")]
    public string PlexClientIdentifier { get; set; } = Guid.NewGuid().ToString("D");

    /// <summary>Plex library section ids that hold anime (each at least 1).</summary>
    [Display(Name = "Plex library sections", Description = "Ids of the Plex library sections that hold anime (each at least 1). Nothing runs until at least one is set.")]
    public List<int> PlexSections { get; set; } = [];

    /// <summary>Ordered (Plex prefix, Shoko prefix) pairs; the longest prefix on a path-component boundary wins.</summary>
    [Display(Name = "Path map", Description = "Only needed when Plex and Shoko see the same files under different folders, for example Plex /data/anime and Shoko /mnt/anime. The longest matching prefix wins.")]
    public List<PathMapEntry> PathMap { get; set; } = [];

    /// <summary>Whether a re-watch of a newer release records its own AniDB watch date (rule R2b).</summary>
    [Display(Name = "Re-watch of a newer release", Description = "What to do when Plex shows a watch of a newer release of an episode AniDB already has as watched. Record: mark the newer file watched on AniDB with its own watch date. Ignore: change nothing and only list it in the report.")]
    public R2bPolicy R2bPolicy { get; set; } = R2bPolicy.Record;

    /// <summary>Oldest MyList snapshot (hours) that may still drive R2/R2b writes.</summary>
    [Display(Name = "Snapshot max age (hours)", Description = "Currently has no effect: Shoko does not expose when the MyList was fetched. An empty MyList is what holds back writes from Plex to AniDB.")]
    [Range(1, MaxSnapshotAgeHours)]
    public int SnapshotMaxAgeHours { get; set; } = 26;

    /// <summary>Most writes (R1 + R2 + R2b) one apply run performs.</summary>
    [Display(Name = "Max writes per run", Description = "Most changes one apply run makes, counting items marked played on Plex and files marked watched on AniDB together. The rest wait for the next run. 0 allows none.")]
    [Range(0, int.MaxValue)]
    public int MaxWrites { get; set; } = 500;

    /// <summary>Minutes between background full apply runs; 0 (the default) disables polling.</summary>
    [Display(Name = "Poll interval (minutes)", Description = "Minutes between automatic apply runs. 0 turns polling off; runs then start only from webhooks, Shoko watch events (if enabled) and the admin page.")]
    [Range(0, MaxPollMinutes)]
    [RequiresRestart]
    public int PollMinutes { get; set; }

    /// <summary>Queue an apply run when a video is saved as watched in Shoko (an R1 source). Off by default.</summary>
    [Display(Name = "Run when Shoko marks a file watched", Description = "Start an apply run whenever a file is marked watched in Shoko, so the matching Plex item is marked played soon after.")]
    public bool EnableR1EventTrigger { get; set; }

    /// <summary>Shared secret for the Plex webhook and the Tautulli trigger; empty disables the webhook.</summary>
    [Display(Name = "Webhook token", Description = "Shared secret for the Plex webhook and the Tautulli trigger, sent as ?token=... or the X-Pxar-Token header. Empty: the webhook is disabled and /pxar/trigger accepts only a Shoko admin API key.")]
    [DataType(DataType.Password)]
    public string WebhookToken { get; set; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Shoko user whose watch data is read and written; <c>null</c> means the first admin user.</summary>
    [Display(Name = "Shoko user id", Description = "Shoko user whose watch data is read and written. Empty uses the first admin user.")]
    public int? ShokoUserId { get; set; }

    /// <summary>
    /// Checks the schema cannot express (list items) and repeats the numeric bounds, so a configuration saved past the
    /// settings form is held to the same limits.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(
        PlexReconcilerConfig config, IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        if (config.PlexSections is { Count: > 0 } && config.PlexSections.Any(id => id < MinSectionId))
            errors[nameof(PlexSections)] = [$"Every Plex section id must be at least {MinSectionId}."];
        if (config.PathMap is { Count: > 0 } && config.PathMap.Any(
                m => m is null || string.IsNullOrWhiteSpace(m.PlexPrefix) || string.IsNullOrWhiteSpace(m.ShokoPrefix)))
            errors[nameof(PathMap)] = ["Every path map entry needs a Plex prefix and a Shoko prefix."];
        if (config.PollMinutes is < 0 or > MaxPollMinutes)
            errors[nameof(PollMinutes)] = [$"The poll interval must be between 0 and {MaxPollMinutes} minutes (7 days)."];
        if (config.SnapshotMaxAgeHours is < 1 or > MaxSnapshotAgeHours)
            errors[nameof(SnapshotMaxAgeHours)] = [$"The snapshot max age must be between 1 and {MaxSnapshotAgeHours} hours."];
        if (config.MaxWrites < 0)
            errors[nameof(MaxWrites)] = ["Max writes per run cannot be negative."];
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
