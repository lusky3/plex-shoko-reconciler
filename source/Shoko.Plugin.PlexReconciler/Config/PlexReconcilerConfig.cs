using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Plugin;

namespace Shoko.Plugin.PlexReconciler.Config;

/// <summary>
/// The plugin's settings (SPEC section 4), rendered by Shoko's settings UI from the data annotations below. Secrets
/// carry <see cref="DataType.Password"/> so Shoko masks them on the way out and restores them on the way in. Only
/// types Shoko-WebUI 2.6.1 can draw belong here; the library ids, path map and re-watch rule live in
/// <see cref="ReconcileRules"/>.
/// </summary>
public class PlexReconcilerConfig : IPluginConfiguration, IVisibleConfiguration,
    IConfigurationWithCustomValidation<PlexReconcilerConfig>
{
    /// <summary>The smallest valid Plex library section id.</summary>
    public const int MinSectionId = 1;

    /// <summary>
    /// Longest poll interval in effect: 7 days. A <see cref="PeriodicTimer"/> period must stay well under 49 days. A
    /// larger stored value is valid and is treated as this one.
    /// </summary>
    public const int MaxPollMinutes = 7 * 24 * 60;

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

    /// <summary>Oldest MyList snapshot (hours) that may still drive R2/R3 writes.</summary>
    [Display(Name = "Snapshot max age (hours)", Description = "Currently has no effect: Shoko does not expose when the MyList was fetched. An empty MyList is what holds back writes from Plex to AniDB.")]
    [Range(1, int.MaxValue)]
    public int SnapshotMaxAgeHours { get; set; } = 26;

    /// <summary>Most writes (R1 + R2 + R3 + R5) one apply run performs.</summary>
    [Display(Name = "Max writes per run", Description = "Most changes one apply run makes, counting items marked played on Plex, files marked watched on AniDB and resume positions copied together. The rest wait for the next run. 0 allows none.")]
    [Range(0, int.MaxValue)]
    public int MaxWrites { get; set; } = 500;

    /// <summary>Minutes between background full apply runs; 0 (the default) disables polling.</summary>
    [Display(Name = "Poll interval (minutes)", Description = "Minutes between automatic apply runs. 0 turns polling off; runs then start only from webhooks, Shoko watch events (if enabled) and the admin page. Values above 7 days are treated as 7 days.")]
    [Range(0, int.MaxValue)]
    [RequiresRestart]
    public int PollMinutes { get; set; }

    /// <summary>Queue an apply run when a video is saved as watched in Shoko (an R1 source). Off by default.</summary>
    [Display(Name = "Run when Shoko marks a file watched", Description = "Start an apply run whenever a file is marked watched in Shoko, so the matching Plex item is marked played soon after.")]
    public bool EnableR1EventTrigger { get; set; }

    /// <summary>Copy resume positions between Plex and Shoko, in full runs and soon after a change. Off by default.</summary>
    [Display(Name = "Sync resume positions", Description = "Copy the position of a half-watched episode or film between Plex and Shoko, in every full run and soon after a save in Shoko or, with the Plex webhook, a pause or stop in Plex. Paired users: from Plex to Shoko only, and only with the webhook.")]
    public bool SyncResumePositions { get; set; }

    /// <summary>Shared secret for the Plex webhook and the Tautulli trigger; empty disables the webhook.</summary>
    [Display(Name = "Webhook token", Description = "Shared secret for the Plex webhook and the Tautulli trigger, sent as ?token=... or the X-Pxar-Token header. Empty: the webhook is disabled and /pxar/trigger accepts only a Shoko admin API key.")]
    [DataType(DataType.Password)]
    public string WebhookToken { get; set; } = NewWebhookToken();

    /// <summary>A new webhook token: 16 random bytes from a cryptographic generator, as 32 lowercase hex characters.</summary>
    public static string NewWebhookToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The Plex owner's Shoko user, whose watch data is read and written; <c>null</c> means the first admin user.</summary>
    [Display(Name = "Shoko user id", Description = "The Shoko user the Plex owner syncs with: its watch data is read and written. Empty uses the first admin user. Other people are paired on the plugin's Users page.")]
    public int? ShokoUserId { get; set; }

    /// <summary>
    /// Shoko runs this when it loads a stored configuration as well as when it saves one, so it rejects only what
    /// was never accepted: a value that loaded in an earlier version has to keep loading. Values the runtime can
    /// work with (a poll interval above <see cref="MaxPollMinutes"/>) pass. The library ids are checked by
    /// <see cref="ReconcileRules.Validate"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(
        PlexReconcilerConfig config, IConfigurationService configurationService, IPluginManager pluginManager)
    {
        var errors = new Dictionary<string, IReadOnlyList<string>>();
        if (config.PollMinutes < 0)
            errors[nameof(PollMinutes)] = ["The poll interval cannot be negative."];
        if (config.SnapshotMaxAgeHours < 1)
            errors[nameof(SnapshotMaxAgeHours)] = ["The snapshot max age must be at least 1 hour."];
        if (config.MaxWrites < 0)
            errors[nameof(MaxWrites)] = ["Max writes per run cannot be negative."];
        return errors;
    }
}

/// <summary>Where the runtime reads the current settings (the live Shoko-managed configurations).</summary>
public interface IReconcileSettings
{
    PlexReconcilerConfig Current { get; }

    /// <summary>The settings Shoko's form does not show: library ids, path map and re-watch rule.</summary>
    ReconcileRules Rules { get; }

    /// <summary>Applies <paramref name="change"/> to the live settings and persists the result.</summary>
    void Update(Action<PlexReconcilerConfig> change);

    /// <summary>Applies <paramref name="change"/> to the live rules and persists the result.</summary>
    void UpdateRules(Action<ReconcileRules> change);
}

/// <summary>Settings straight from Shoko's configuration providers, so edits apply to the next run.</summary>
public sealed class ProviderReconcileSettings(
    ConfigurationProvider<PlexReconcilerConfig> provider,
    ConfigurationProvider<ReconcileRules> rulesProvider) : IReconcileSettings
{
    private readonly object _gate = new();
    private readonly object _rulesGate = new();

    public PlexReconcilerConfig Current => provider.Load(copy: false);

    public ReconcileRules Rules => rulesProvider.Load(copy: false);

    public void Update(Action<PlexReconcilerConfig> change) => Change(provider, _gate, change);

    public void UpdateRules(Action<ReconcileRules> change) => Change(rulesProvider, _rulesGate, change);

    private static void Change<TConfig>(ConfigurationProvider<TConfig> source, object gate, Action<TConfig> change)
        where TConfig : class, IConfiguration, new()
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            var config = source.Load(copy: true);
            change(config);
            source.Save(config);
        }
    }
}
