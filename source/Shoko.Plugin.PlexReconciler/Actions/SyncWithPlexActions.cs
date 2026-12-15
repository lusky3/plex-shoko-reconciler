using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Actions;

/// <summary>
/// "Sync with Plex" on a series, an episode or a file in Shoko: an apply run limited to the AniDB episodes of that
/// target. Shoko finds the three classes by scanning this assembly and builds each from DI, so the constructors take
/// only registered services. Their IDs derive from the full type names: renaming or moving one is permanent.
/// </summary>
internal static class SyncWithPlex
{
    public const string ActionName = "Sync with Plex";

    /// <summary>
    /// Runs the scope. A target with no AniDB episode (a series with no episodes, a file linked to none) is a normal
    /// finish: one log line and no run.
    /// </summary>
    public static async Task RunAsync(
        ReconcileWorker worker, ILogger logger, string kind, int id, IEnumerable<IShokoEpisode> episodes, CancellationToken token)
    {
        // AniDB episode id 0 is what Shoko holds for an episode that has no AniDB link.
        var eids = episodes.Select(e => e.AnidbEpisodeID).Where(eid => eid > 0).ToHashSet();
        if (eids.Count == 0)
        {
            logger.LogInformation("Sync with Plex: {Kind} {Id} has no AniDB episodes, so there is nothing to sync", kind, id);
            return;
        }

        var result = await ActionRuns.RunAsync(() => worker.RunScopedAsync(eids, RunSources.QuickAction, token), token);

        // Shoko's actions report by logging: say why a run that matched nothing left the report empty.
        if (result.Counts.Values.Sum() == 0)
        {
            // Its episodes are already in sync or not in the chosen Plex libraries.
            logger.LogInformation(
                "Sync with Plex: {Kind} {Id}: nothing to change for its {Episodes} AniDB episode(s); they are already in sync or not in the chosen Plex libraries. Run {RunId} changed nothing",
                kind, id, eids.Count, result.RunId);
        }
        else if (result.Count(Status.Applied) == 0 && result.Count(Status.Failed) == 0 && result.Count(Status.Reported) > 0)
        {
            // For example a snapshot incomplete file: nothing was written, and the report is where to look.
            logger.LogInformation(
                "Sync with Plex: {Kind} {Id}: nothing was written; {Reported} row(s) were reported only (see the run report). Run {RunId}",
                kind, id, result.Count(Status.Reported), result.RunId);
        }
    }
}

/// <summary>Syncs the watch state of every episode of one series.</summary>
public sealed class SyncSeriesWithPlexAction(
    ReconcileWorker worker, IReconcileSettings settings, ILogger<SyncSeriesWithPlexAction> logger) : SeriesAction
{
    public override string Name => SyncWithPlex.ActionName;

    public override string? Description => "Compares this series' watch state with Plex and AniDB and writes the differences.";

    public override ActionCategory Category => ActionCategory.PluginInferred;

    public override ActionPermission Permission => ActionPermission.Admin;

    public override bool IsPrimaryAction => true;

    public override bool RequiresConfirmation => false;

    public override Task<ActionValidationResult?> Validate(CancellationToken token = default) => ActionRuns.Validate(settings);

    public override Task Execute(CancellationToken token = default) =>
        SyncWithPlex.RunAsync(worker, logger, "series", Series.LocalID, Series.Episodes, token);
}

/// <summary>Syncs the watch state of one episode.</summary>
public sealed class SyncEpisodeWithPlexAction(
    ReconcileWorker worker, IReconcileSettings settings, ILogger<SyncEpisodeWithPlexAction> logger) : EpisodeAction
{
    public override string Name => SyncWithPlex.ActionName;

    public override string? Description => "Compares this episode's watch state with Plex and AniDB and writes the differences.";

    public override ActionCategory Category => ActionCategory.PluginInferred;

    public override ActionPermission Permission => ActionPermission.Admin;

    public override bool IsPrimaryAction => true;

    public override bool RequiresConfirmation => false;

    public override Task<ActionValidationResult?> Validate(CancellationToken token = default) => ActionRuns.Validate(settings);

    public override Task Execute(CancellationToken token = default) =>
        SyncWithPlex.RunAsync(worker, logger, "episode", Episode.LocalID, [Episode], token);
}

/// <summary>Syncs the watch state of the episodes one file is linked to.</summary>
public sealed class SyncVideoWithPlexAction(
    ReconcileWorker worker, IReconcileSettings settings, ILogger<SyncVideoWithPlexAction> logger) : VideoAction
{
    public override string Name => SyncWithPlex.ActionName;

    public override string? Description => "Compares the watch state of this file's episodes with Plex and AniDB and writes the differences.";

    public override ActionCategory Category => ActionCategory.PluginInferred;

    public override ActionPermission Permission => ActionPermission.Admin;

    public override bool IsPrimaryAction => true;

    public override bool RequiresConfirmation => false;

    public override Task<ActionValidationResult?> Validate(CancellationToken token = default) => ActionRuns.Validate(settings);

    public override Task Execute(CancellationToken token = default) =>
        SyncWithPlex.RunAsync(worker, logger, "file", Video.LocalID, Video.Episodes, token);
}
