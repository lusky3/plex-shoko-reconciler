using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The <c>/pxar/healthz</c> verdict. The route answers 200 while the worker loop is alive and fewer than
/// <see cref="PxarHealth.MaxFailedRuns"/> runs in a row have failed; otherwise 503. The loop is alive while it is
/// running and either its heartbeat is recent (within twice the poll interval plus five minutes) or its active run is
/// younger than <see cref="PxarHealth.RunStaleMinutes"/>. A run skipped as not configured is not a failed run.
/// </summary>
public sealed record HealthReport(
    string Status,
    string Loop,
    string? Snapshot,
    HealthLastRun? LastRun,
    int FailedRuns,
    string? Unhealthy)
{
    public bool Ok => Loop == "ok" && Unhealthy is null;
}

public sealed record HealthLastRun(string? Id, DateTimeOffset? Finished);

public static class PxarHealth
{
    /// <summary>An active run longer than this is considered hung.</summary>
    public const int RunStaleMinutes = 360;

    /// <summary>Consecutive failed runs after which the service reports unhealthy.</summary>
    public const int MaxFailedRuns = 3;

    /// <summary>Why healthz is unhealthy after Shoko failed to start: no run can start until Shoko is restarted.</summary>
    public const string StartupFailedReason = "Shoko failed to start; the plugin does not run";

    /// <param name="pollMinutes">The poll interval the loop runs with (<see cref="WorkerStatus.EffectivePollMinutes"/>).</param>
    public static HealthReport Evaluate(WorkerStatus s, int pollMinutes, DateTimeOffset now)
    {
        var loopOk = s.LoopRunning && s.Heartbeat is { } beat
            && (s.RunStartedAt is { } started
                ? now - started <= TimeSpan.FromMinutes(RunStaleMinutes)
                : now - beat <= TimeSpan.FromMinutes(2.0 * Math.Max(pollMinutes, 0) + 5));
        var unhealthy = s.StartupFailed
            ? StartupFailedReason
            : s.ConsecutiveFailures >= MaxFailedRuns
                ? $"{s.ConsecutiveFailures} consecutive failed runs (last: {s.LastStatus})"
                : null;
        var last = s.LastRun is null && s.LastRunAt is null
            ? null
            : new HealthLastRun(s.LastRun?.RunId, s.LastRunAt);
        return new HealthReport(
            s.LastStatus ?? "starting",
            loopOk ? "ok" : "stale",
            s.LastRun?.Snapshot.Value(),
            last,
            s.ConsecutiveFailures,
            unhealthy);
    }
}
