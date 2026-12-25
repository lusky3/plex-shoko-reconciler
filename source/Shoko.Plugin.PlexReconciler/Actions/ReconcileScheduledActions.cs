using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Actions;

/// <summary>
/// A full reconcile run that an admin starts from Shoko's Scheduled Actions page. Shoko finds the concrete subclasses
/// by scanning this assembly and resolves each from DI for every run, so the constructor takes only registered
/// services. Their IDs derive from the full type names: renaming or moving one loses its stored last runs.
/// The base is public only because a public class cannot derive from a less accessible one; it is abstract, so
/// Shoko never lists it.
/// </summary>
/// <remarks>
/// Manual only: <c>PollMinutes</c> stays the automatic schedule. A run goes through the worker, so the Status page,
/// its refresh and healthz see it, and waits its turn when a poll or webhook run is in progress, so nothing is
/// written twice.
/// </remarks>
public abstract class ReconcileScheduledAction(ReconcileWorker worker, IReconcileSettings settings, bool apply) : IScheduledAction
{
    public abstract string Name { get; }

    public abstract string? Description { get; }

    public ActionCategory Category => ActionCategory.PluginInferred;

    public virtual bool RequiresConfirmation => false;

    public virtual string? ConfirmationMessage => null;

    public IReadOnlyList<ActionTrigger> DefaultTriggers => [];

    public TimeSpan? MinimumInterval => null;

    public bool ScheduleCountsManualRuns => false;

    /// <summary>Refuses what the worker would skip; see <see cref="ActionRuns.Validate"/>.</summary>
    public Task<ActionValidationResult?> Validate(CancellationToken token) => ActionRuns.Validate(settings);

    public async Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        progress.Report(0);
        await ActionRuns.RunAsync(() => worker.RunAndRecordAsync(apply, RunScope.Full, RunSources.ScheduledAction, token), token);
        progress.Report(100);
    }
}

/// <summary>Marks items played on Plex and files watched on AniDB, as an apply run does.</summary>
public sealed class ApplyChangesAction(ReconcileWorker worker, IReconcileSettings settings)
    : ReconcileScheduledAction(worker, settings, apply: true)
{
    public override string Name => "Apply Plex and AniDB changes";

    public override string? Description =>
        "Compares Plex watch state with AniDB MyList and writes the differences to both.";

    public override bool RequiresConfirmation => true;

    // Shoko reads this once, when it registers the action, so the text can't follow the setting.
    public override string? ConfirmationMessage =>
        "This marks items played on Plex and files watched on AniDB for the Plex owner, saves the plays of paired users in Shoko, and copies resume positions between Plex and Shoko if \"Sync resume positions\" is on, all up to the Max writes per run setting.";
}

/// <summary>Plans the same changes as Apply and writes nothing.</summary>
public sealed class PreviewChangesAction(ReconcileWorker worker, IReconcileSettings settings)
    : ReconcileScheduledAction(worker, settings, apply: false)
{
    public override string Name => "Preview Plex and AniDB changes";

    public override string? Description =>
        "Plans what Apply would change and writes a report, without changing Plex or AniDB.";
}
