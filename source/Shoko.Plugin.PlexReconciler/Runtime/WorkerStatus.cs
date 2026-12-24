using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>Immutable health snapshot of the worker; replaced as a whole so readers never see a torn update.</summary>
/// <param name="LastRun">Result of the last attempt; <c>null</c> when it threw or was skipped as not configured.</param>
/// <param name="LastRunAt">When the last attempt ended, whatever its outcome.</param>
/// <param name="ConsecutiveFailures">Runs in a row that did not end <c>ok</c>: they threw or got one of the failed statuses below.</param>
/// <param name="LastStatus">
/// <c>waiting</c>, <c>ok</c>, <c>failed</c>, <c>snapshot_unavailable</c>, <c>ledger_unreadable</c>, <c>no_library_read</c>,
/// <c>not_configured</c> or <c>error:Type</c>.
/// </param>
/// <param name="Heartbeat">Last time the loop was seen alive (start, idle beat or finished run).</param>
/// <param name="RunStartedAt">Set while a run is active.</param>
/// <param name="NextPollAt">When the poll timer fires next; <c>null</c> while polling is off.</param>
/// <param name="LastError">Why the last attempt did not end <c>ok</c>, safe to show to an admin; <c>null</c> after a clean run.</param>
/// <param name="ActiveApply">While a run is active: true for an apply run, false for a dry run.</param>
/// <param name="ActiveSource">While a run is active: what asked for it (a <see cref="RunSources"/> value).</param>
/// <param name="QueuedRequests">Requests waiting behind the active run.</param>
/// <param name="EffectivePollMinutes">
/// The poll interval the loop started with (0: polling off); <c>null</c> before the loop starts. A later change to
/// <c>PollMinutes</c> only applies after a restart.
/// </param>
/// <param name="LastPlexFailure">The kind of Plex failure that ended the last attempt; <c>null</c> when it ended any other way.</param>
/// <param name="StartupFailed">Shoko reported that its start-up failed: no run can start until Shoko is restarted, and healthz says so.</param>
public sealed record WorkerStatus(
    RunResult? LastRun,
    DateTimeOffset? LastRunAt,
    int ConsecutiveFailures,
    string? LastStatus = null,
    DateTimeOffset? Heartbeat = null,
    DateTimeOffset? RunStartedAt = null,
    bool LoopRunning = false,
    DateTimeOffset? NextPollAt = null,
    string? LastError = null,
    bool? ActiveApply = null,
    string? ActiveSource = null,
    int QueuedRequests = 0,
    int? EffectivePollMinutes = null,
    PlexFailureKind? LastPlexFailure = null,
    bool StartupFailed = false)
{
    /// <summary>The <see cref="LastStatus"/> of an attempt skipped because Plex is not set up yet.</summary>
    public const string NotConfigured = "not_configured";

    /// <summary>The <see cref="LastStatus"/> while the worker waits for Shoko to finish starting.</summary>
    public const string Waiting = "waiting";

    /// <summary>The <see cref="LastStatus"/> of a run that ended without a failed write.</summary>
    public const string Ok = "ok";

    /// <summary>The <see cref="LastStatus"/> of a run in which at least one write failed.</summary>
    public const string Failed = "failed";

    /// <summary>The <see cref="LastStatus"/> of a run that found no MyList snapshot.</summary>
    public const string SnapshotUnavailable = "snapshot_unavailable";

    /// <summary>The <see cref="LastStatus"/> of a run that held back the Plex owner's watch dates because a ledger row cannot be read.</summary>
    public const string LedgerUnreadable = "ledger_unreadable";

    /// <summary>The <see cref="LastStatus"/> of a run that could read none of the selected Plex libraries, so it compared nothing.</summary>
    public const string NoLibraryRead = "no_library_read";

    /// <summary>What <see cref="LastStatus"/> starts with after a run that threw; the exception's type name follows.</summary>
    public const string ErrorPrefix = "error:";

    public static readonly WorkerStatus Initial = new(null, null, 0);
}
