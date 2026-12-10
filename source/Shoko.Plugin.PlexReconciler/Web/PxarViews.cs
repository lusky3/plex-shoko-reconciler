using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>The pages of the top navigation; every other page belongs to one of them.</summary>
public enum NavPage
{
    Status,
    Runs,
    Reported,
    Ledger,
}

/// <summary>Why the last attempt did not end well, in the terms the status page explains.</summary>
public enum ProblemKind
{
    None,
    PlexTokenRejected,
    PlexUnreachable,
    PlexRedirect,
    PlexError,
    NotConfigured,
    LedgerUnavailable,
    LedgerUnreadable,
    SnapshotUnavailable,
    FailedWrites,
    Unexpected,
}

/// <param name="Detail">The worker's own text for the failure; untrusted, shown encoded.</param>
public sealed record RunProblem(ProblemKind Kind, string Detail)
{
    public static readonly RunProblem None = new(ProblemKind.None, "");

    public bool IsPlex =>
        Kind is ProblemKind.PlexTokenRejected or ProblemKind.PlexUnreachable or ProblemKind.PlexRedirect or ProblemKind.PlexError;

    /// <summary>Sorts the worker's last status and error into the cases the page has words for.</summary>
    /// <param name="plexFailure">The kind the worker recorded for a Plex failure.</param>
    public static RunProblem From(string? lastStatus, string? lastError, PlexFailureKind? plexFailure = null)
    {
        var detail = lastError ?? "";
        return lastStatus switch
        {
            null or WorkerStatus.Ok or WorkerStatus.Waiting => None,
            WorkerStatus.NotConfigured => new(ProblemKind.NotConfigured, detail),
            WorkerStatus.SnapshotUnavailable => new(ProblemKind.SnapshotUnavailable, detail),
            WorkerStatus.Failed => new(ProblemKind.FailedWrites, detail),
            WorkerStatus.LedgerUnreadable => new(ProblemKind.LedgerUnreadable, detail),
            WorkerStatus.ErrorPrefix + nameof(PlexException) => new(PlexFailures.Classify(plexFailure), detail),
            WorkerStatus.ErrorPrefix + nameof(LedgerUnavailableException) => new(ProblemKind.LedgerUnavailable, detail),
            _ => new(ProblemKind.Unexpected, detail.Length > 0 ? detail : lastStatus),
        };
    }
}

/// <summary>The page's case for each kind of Plex failure.</summary>
public static class PlexFailures
{
    public static ProblemKind Classify(PlexFailureKind? kind) => kind switch
    {
        PlexFailureKind.TokenRejected => ProblemKind.PlexTokenRejected,
        PlexFailureKind.NoAnswer => ProblemKind.PlexUnreachable,
        PlexFailureKind.Redirect => ProblemKind.PlexRedirect,
        _ => ProblemKind.PlexError,
    };
}

/// <summary>The last attempt as the status page shows it: from the worker, or from the newest report after a restart.</summary>
/// <param name="At">When it ended (from the worker) or started (from the run history); <c>null</c>: never.</param>
/// <param name="Status">A <see cref="WorkerStatus.LastStatus"/> value.</param>
/// <param name="RunId">The run it produced; <c>null</c> when it threw or did not start.</param>
/// <param name="Snapshot">The MyList state it found, as a wire value; <c>null</c> when not known.</param>
/// <param name="FromHistory">True when the worker has nothing in memory and this is the newest report.</param>
public sealed record LastRunView(
    DateTimeOffset? At,
    string? Status,
    string? RunId,
    IReadOnlyDictionary<string, int>? Counts,
    string? Snapshot,
    bool FromHistory)
{
    public static readonly LastRunView Never = new(null, null, null, null, null, false);
}

/// <summary>What the Status page shows; plain data so the renderer does no I/O.</summary>
public sealed record StatusView
{
    /// <summary>A fixed sentence about what the last form did; never text from the request.</summary>
    public string? Notice { get; init; }

    public required bool PlexTokenStored { get; init; }
    public required string PlexUrl { get; init; }
    public required IReadOnlyList<int> PlexLibraries { get; init; }
    public required bool WebhookTokenSet { get; init; }
    public required int PathMapEntries { get; init; }

    /// <summary>What the Rules panel's form shows: the stored rules, or the refused submission.</summary>
    public required RulesView Rules { get; init; }

    /// <summary><c>null</c>: the first admin user.</summary>
    public required int? ShokoUserId { get; init; }

    /// <summary>Scheme and host of this request, for the addresses to paste into Plex and Tautulli.</summary>
    public required string BaseUrl { get; init; }

    public required bool LoopRunning { get; init; }
    public DateTimeOffset? RunStartedAt { get; init; }
    public bool? ActiveApply { get; init; }
    public string? ActiveSource { get; init; }
    public int QueuedRequests { get; init; }
    public DateTimeOffset? NextPollAt { get; init; }

    /// <summary>The poll interval in the settings now.</summary>
    public required int ConfiguredPollMinutes { get; init; }

    /// <summary>The interval the worker started with; <c>null</c> before the loop starts.</summary>
    public int? EffectivePollMinutes { get; init; }

    public required LastRunView Last { get; init; }
    public required RunProblem Problem { get; init; }

    /// <summary>What a run cannot start without, right now (names from <see cref="ReconcileWorker.MissingSettings"/>).</summary>
    public required IReadOnlyList<string> MissingSettings { get; init; }

    /// <summary>The worker's own text for why its last attempt did not end well; untrusted, shown encoded.</summary>
    public string? LastError { get; init; }

    public bool Busy => RunStartedAt is not null || QueuedRequests > 0;
}

/// <summary>One row of the path map form, exactly as typed or stored.</summary>
public sealed record PathMapRow(string Plex, string Shoko);

/// <summary>The Rules panel: the re-watch rule and the path map rows, with what to say when a save was refused.</summary>
/// <param name="Rewatch">The wire name of the selected re-watch rule (<c>Record</c> or <c>Ignore</c>); anything else selects none.</param>
/// <param name="Error">A fixed sentence about why the submitted form was refused; <c>null</c> when there is none.</param>
public sealed record RulesView(string Rewatch, IReadOnlyList<PathMapRow> Rows, string? Error = null);

/// <summary>What the apply confirmation page shows.</summary>
public sealed record ApplyConfirmView
{
    public required int MaxWrites { get; init; }

    /// <summary>The newest full dry run, when there is one.</summary>
    public RunSummary? LatestDryRun { get; init; }

    public required IReadOnlyList<string> MissingSettings { get; init; }
    public required bool PlexTokenStored { get; init; }
    public required bool PlexServerChosen { get; init; }
}

/// <summary>The query filters of a run detail page (empty string: not filtered).</summary>
public sealed record RunFilters(string Rule, string Status, string Reason, string Search)
{
    public bool Any => Rule.Length > 0 || Status.Length > 0 || Reason.Length > 0 || Search.Length > 0;

    public bool Matches(ReportRow row) =>
        (Rule.Length == 0 || Wire.CurrentRuleName(row.Value("rule")) == Wire.CurrentRuleName(Rule))
        && (Status.Length == 0 || row.Value("status") == Status)
        && (Reason.Length == 0 || row.Value("reason") == Reason)
        && (Search.Length == 0 || Enumerable.Range(0, ReportWriter.Columns.Count)
            .Any(i => row.Value(i).Contains(Search, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>One page of a list: the only place the page count and offset are worked out.</summary>
public sealed record Paging(long Total, int Page, int PageSize, int Last)
{
    public int Offset => (Page - 1) * PageSize;

    /// <summary>Clamps the size to 1..<paramref name="maxPageSize"/> and the page to 1..last.</summary>
    public static Paging For(long total, int page, int pageSize, int maxPageSize)
    {
        var size = Math.Clamp(pageSize, 1, maxPageSize);
        var last = (int)Math.Max(1, (Math.Max(total, 0) + size - 1) / size);
        return new Paging(total, Math.Clamp(page, 1, last), size, last);
    }
}
