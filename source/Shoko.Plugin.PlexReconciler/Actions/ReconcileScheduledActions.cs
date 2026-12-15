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

    /// <summary>
    /// Refuses what the worker would skip: the same <see cref="ReconcileWorker.MissingSettings"/> check, and settings
    /// that cannot be read. The reason never quotes the exception, which may repeat stored values.
    /// </summary>
    public Task<ActionValidationResult?> Validate(CancellationToken token)
    {
        IReadOnlyList<string> missing;
        try
        {
            missing = ReconcileWorker.MissingSettings(settings.Current, settings.Rules);
        }
        catch (Exception ex)
        {
            return Task.FromResult<ActionValidationResult?>(
                new ActionValidationResult(ReconcileWorker.SettingsUnreadable(ex.GetType().Name)));
        }

        return Task.FromResult<ActionValidationResult?>(missing.Count == 0
            ? null
            : new ActionValidationResult(
                $"Link Plex and choose at least one library on the plugin's Status page first (missing: {string.Join(", ", missing)})."));
    }

    public async Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        progress.Report(0);
        RunResult result;
        try
        {
            result = await worker.RunAndRecordAsync(apply, RunScope.Full, RunSources.ScheduledAction, token);
        }
        catch (Exception ex) when (ShokoReadiness.IsNotReady(ex))
        {
            throw new InvalidOperationException("Shoko is still starting; the action was not run.");
        }

        // A stop lets the run finish the write in flight and return, but Shoko's contract for a cancelled action is
        // an OperationCanceledException. The worker has already recorded the run as it ended.
        token.ThrowIfCancellationRequested();

        if (result.Snapshot == SnapshotState.Unavailable)
        {
            // The run returned normally but did nothing; throwing makes Shoko's queue show the job as failed.
            throw new InvalidOperationException(
                $"Run {result.RunId} could not read Shoko's data and changed nothing: {result.Detail}");
        }

        // The same reading of the run that the worker put on the Status page: failed writes, or watch dates held
        // back because of unreadable ledger rows.
        var (status, why) = ReconcileWorker.Classify(result);
        if (status != WorkerStatus.Ok)
            throw new InvalidOperationException($"Run {result.RunId} did not end cleanly ({status}): {why}");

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

    public override string? ConfirmationMessage =>
        "This marks items played on Plex and files watched on AniDB, up to the Max writes per run setting.";
}

/// <summary>Plans the same changes as Apply and writes nothing.</summary>
public sealed class PreviewChangesAction(ReconcileWorker worker, IReconcileSettings settings)
    : ReconcileScheduledAction(worker, settings, apply: false)
{
    public override string Name => "Preview Plex and AniDB changes";

    public override string? Description =>
        "Plans what Apply would change and writes a report, without changing Plex or AniDB.";
}
