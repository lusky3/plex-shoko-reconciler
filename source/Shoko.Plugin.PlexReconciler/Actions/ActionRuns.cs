using Shoko.Abstractions.Actions;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Actions;

/// <summary>What every action of this plugin shares: the settings check before a run and how a run's result fails the job.</summary>
internal static class ActionRuns
{
    /// <summary>
    /// Refuses what the worker would skip: the same <see cref="ReconcileWorker.MissingSettings"/> check, and settings
    /// that cannot be read. The reason never quotes the exception, which may repeat stored values.
    /// </summary>
    public static Task<ActionValidationResult?> Validate(IReconcileSettings settings)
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

    /// <summary>
    /// Starts the run and turns what Shoko's queue must see as a failure into an exception: Shoko not ready, a
    /// cancelled token, a run that read nothing, or a run that did not end cleanly. Returns the run otherwise.
    /// </summary>
    public static async Task<RunResult> RunAsync(Func<Task<RunResult>> run, CancellationToken token)
    {
        RunResult result;
        try
        {
            result = await run();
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

        // The same reading of the run that the worker put on the Status page: failed writes, watch dates held
        // back because of unreadable ledger rows, or no library that could be read.
        var (status, why) = ReconcileWorker.Classify(result);
        if (status != WorkerStatus.Ok)
            throw new InvalidOperationException($"Run {result.RunId} did not end cleanly ({status}): {why}");

        return result;
    }
}
