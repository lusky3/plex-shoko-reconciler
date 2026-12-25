using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Enums;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler;

/// <summary>
/// Plugin entry point. Shoko instantiates it twice through the public parameterless constructor (discovery, then
/// load), so it holds no state; everything lives in the services registered here.
/// </summary>
public class Plugin : IPlugin<PlexReconcilerConfig>, IPluginServiceRegistration, IPluginApplicationRegistration
{
    /// <summary>Must match the <c>id</c> in <c>manifest.json</c>.</summary>
    public static readonly Guid PluginId = new("d043353b-3a04-449b-9dd8-71d7c039987b");

    public Guid ID => PluginId;

    public string Name => "Plex AniDB Reconciler";

    /// <summary>
    /// The embedded admin UI (<see cref="PxarUiEndpoints"/>), offered to Shoko admins as one sidebar entry per page.
    /// The addresses differ by <c>?to=</c> because Shoko de-duplicates pages by name and by address; the sign-in page
    /// sends each on to its own page.
    /// </summary>
    public IReadOnlyList<PluginPage> GetPages() =>
    [
        Page("Status", "status"),
        Page("Runs", "runs"),
        Page("Reported", "reported"),
        Page("Ledger", "ledger"),
    ];

    private static PluginPage Page(string name, string to) => new()
    {
        Name = name,
        Url = PxarSessionEndpoints.PagePath + "?to=" + to,
        CanEmbed = true,
        Visibility = PluginPageVisibility.Admin,
    };

    public static void RegisterServices(IServiceCollection services, IApplicationPaths applicationPaths)
    {
        var dataDirectory = Path.Combine(applicationPaths.DataPath, "plugins", PluginId.ToString());
        Directory.CreateDirectory(dataDirectory);

        services.TryAddSingleton(TimeProvider.System);
        services.AddPxarAdminSessions();
        services.AddSingleton<ConfigurationProvider<PlexReconcilerConfig>>(
            sp => sp.GetRequiredService<IConfigurationService>().CreateProvider<PlexReconcilerConfig>());
        services.AddSingleton<ConfigurationProvider<ReconcileRules>>(
            sp => sp.GetRequiredService<IConfigurationService>().CreateProvider<ReconcileRules>());
        services.AddSingleton<IReconcileSettings, ProviderReconcileSettings>();
        services.AddPlexClient(sp =>
        {
            var config = sp.GetRequiredService<IReconcileSettings>().Current;
            return new PlexConnection(config.PlexUrl, config.PlexToken, config.PlexClientIdentifier);
        });
        services.AddPlexOAuthClient();
        services.AddSingleton(sp => new LedgerStore(
            Path.Combine(dataDirectory, "ledger.sqlite"),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<LedgerStore>>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton(sp => new PositionStore(
            sp.GetRequiredService<LedgerStore>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton(sp => new PxarLedgerDropIn(
            dataDirectory,
            sp.GetRequiredService<LedgerStore>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<PxarLedgerDropIn>>()));
        services.AddSingleton(sp => new ReportWriter(
            Path.Combine(dataDirectory, "reports"),
            ReportWriter.DefaultKeep,
            sp.GetService<Microsoft.Extensions.Logging.ILogger<ReportWriter>>()));
        services.AddSingleton<ReportReader>();
        services.AddSingleton<ShokoSnapshotReader>();
        services.AddSingleton<IShokoSnapshotReader>(sp => sp.GetRequiredService<ShokoSnapshotReader>());
        services.AddSingleton<ShokoWatchWriter>();
        services.AddSingleton<IShokoWatchWriter>(sp => sp.GetRequiredService<ShokoWatchWriter>());
        services.AddSingleton<IShokoUserReader, ShokoUserReader>();
        services.AddSingleton<ShokoPositions>();
        services.AddSingleton<IShokoPositions>(sp => sp.GetRequiredService<ShokoPositions>());
        services.AddSingleton<ShokoGenericSync>();
        services.AddSingleton<IShokoGenericSync>(sp => sp.GetRequiredService<ShokoGenericSync>());
        services.AddSingleton<SeenShokoPositions>();
        services.AddSingleton<PairedCopies>();
        services.AddSingleton<PairedPositions>();
        services.AddSingleton<PositionLookup>();
        services.AddSingleton<PositionSync>();
        services.AddSingleton<PositionQueue>();
        services.AddSingleton<ReconcileRunner>();
        services.AddSingleton<ReconcileWorker>();
        services.AddSingleton<PositionLoop>();
        services.AddSingleton<PlexLinkService>();
        services.AddSingleton<IPlexServerProbe, PlexServerProbe>();
        services.AddHostedService(sp => sp.GetRequiredService<ReconcileWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<PositionLoop>());
    }

    public static void RegisterServices(IApplicationBuilder application, IApplicationPaths applicationPaths) =>
        application.UseEndpoints(endpoints => endpoints.MapPxarEndpoints().MapPxarUiEndpoints());

    public void Setup(IServiceProvider serviceProvider)
    {
        var settings = serviceProvider.GetRequiredService<IReconcileSettings>();
        var logger = serviceProvider.GetService<ILogger<Plugin>>();
        if (serviceProvider.GetService<IConfigurationService>() is { } configurationService)
            ReconcileRules.BackUpLegacyRules(configurationService, logger);
        LoadRules(settings, logger);
        // Before the hosted services start, so the first run already sees PXAR's writes.
        serviceProvider.GetService<PxarLedgerDropIn>()?.Run();
        var worker = serviceProvider.GetRequiredService<ReconcileWorker>();
        var writer = serviceProvider.GetRequiredService<ShokoWatchWriter>();
        var positions = serviceProvider.GetRequiredService<ShokoPositions>();
        var seen = serviceProvider.GetRequiredService<SeenShokoPositions>();
        var loop = serviceProvider.GetRequiredService<PositionLoop>();
        var time = serviceProvider.GetRequiredService<TimeProvider>();
        serviceProvider.GetRequiredService<IUserDataService>().VideoUserDataSaved += (_, e) =>
        {
            // First, because it never throws: an error in either one leaves the other alone.
            OnPositionSaved(e, settings, positions, seen, loop, time, logger);
            OnVideoUserDataSaved(e, worker, settings, writer.IsWriting);
        };
    }

    /// <summary>
    /// Loads the rules once, so that on an upgrade from 0.1.0-rc.3 Shoko creates their file (copying the library ids,
    /// path map and re-watch rule out of the visible configuration's file) before anything can save the visible
    /// configuration, which drops the keys it no longer declares. Setup runs before Shoko starts the web host and the
    /// hosted services, so no page, webhook or run of this plugin can save first. A failure is logged, not thrown:
    /// a plugin that throws here stops Shoko from finishing its start. The backup Setup makes first
    /// (<see cref="ReconcileRules.BackUpLegacyRules"/>) keeps the values for a later load if this one fails.
    /// </summary>
    internal static void LoadRules(IReconcileSettings settings, ILogger? logger)
    {
        try
        {
            _ = settings.Rules;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "The library, path map and re-watch settings could not be loaded");
        }
    }

    /// <summary>
    /// A video saved as watched in Shoko may be an R1 (AniDB to Plex) source: queue a full run. The reconciler's own
    /// writes (<paramref name="isOwnWrite"/>) are ignored, so a run never triggers itself.
    /// </summary>
    internal static void OnVideoUserDataSaved(
        VideoUserDataSavedEventArgs e,
        ReconcileWorker worker,
        IReconcileSettings settings,
        Func<int, bool> isOwnWrite)
    {
        if (!e.UserData.IsWatched || isOwnWrite(e.Video.LocalID) || !TriggerEnabled(settings))
            return;
        worker.Enqueue(new TriggerRequest(null, true, Domain.RunSources.ShokoEvent));
    }

    /// <summary>
    /// A new position of the owner in a file saved in Shoko: remember when it changed, and queue the file for a copy.
    /// Shoko raises the event inside its save, so this never throws and only looks at what is in memory.
    /// </summary>
    internal static void OnPositionSaved(
        VideoUserDataSavedEventArgs e,
        IReconcileSettings settings,
        ShokoPositions positions,
        SeenShokoPositions seen,
        PositionLoop loop,
        TimeProvider time,
        ILogger? logger)
    {
        try
        {
            if (!settings.Current.SyncResumePositions || !positions.IsOwner(e.User.LocalID))
                return;
            var position = positions.ToPosition(e.UserData);
            if (position.Watched || position.OwnTimeline)
                return;
            var (userId, fileId) = (e.User.LocalID, e.Video.LocalID);
            if (seen.Observe(userId, fileId, position.PositionMs, time.GetUtcNow(), positions.IsWriting(fileId, userId, position.PositionMs)))
                loop.Enqueue(fileId);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("A position saved in Shoko could not be taken in ({Error})", PositionErrors.TextOf(ex));
        }
    }

    /// <summary>This runs inside Shoko's own save, which must not fail because the plugin settings cannot be loaded.</summary>
    private static bool TriggerEnabled(IReconcileSettings settings)
    {
        try
        {
            return settings.Current.EnableR1EventTrigger;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
