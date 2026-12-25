using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Plugin.PlexReconciler.Actions;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Storage;
using Xunit;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// The rules the core enforces on scheduled actions at start-up, the IDs that follow their type names, and what
/// Apply and Preview ask the runner to do.
/// </summary>
public sealed class ReconcileScheduledActionTests : IDisposable
{
    private readonly RunnerHarness _h = new();
    private readonly FakeSettings _settings;
    private readonly ReconcileWorker _worker;

    public ReconcileScheduledActionTests()
    {
        _h.Config.PlexToken = "token";
        _h.Config.PlexUrl = "http://plex:32400";
        _h.Rules.PlexSections = [4];
        _settings = new FakeSettings(_h.Config, _h.Rules);
        _worker = new ReconcileWorker(_h.Runner, _settings, NullLogger<ReconcileWorker>.Instance, _h.Plex);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<Type> ScheduledActions() =>
        typeof(Plugin).Assembly.GetTypes().Where(t => t is { IsPublic: true, IsAbstract: false } && typeof(IScheduledAction).IsAssignableFrom(t));

    private ApplyChangesAction Apply() => new(_worker, _settings);

    private PreviewChangesAction Preview() => new(_worker, _settings);

    private sealed class Reports : IProgress<decimal>
    {
        public List<decimal> Values { get; } = [];

        public void Report(decimal value) => Values.Add(value);
    }

    private RunMeta OnlyRunMeta()
    {
        var path = Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.json"));
        return ReportWriter.LoadRunMeta(path) ?? throw new InvalidOperationException("no meta at " + path);
    }

    [Fact]
    public void ScheduledActions_ArePublicConcreteAndKeepTheirTypeNames() =>
        Assert.Equal(
            [
                "Shoko.Plugin.PlexReconciler.Actions.ApplyChangesAction",
                "Shoko.Plugin.PlexReconciler.Actions.PreviewChangesAction",
            ],
            ScheduledActions().Select(t => t.FullName).Order());

    [Fact]
    public void NoScheduledAction_HasAPublicSettableProperty() =>
        Assert.All(ScheduledActions(), type => Assert.DoesNotContain(
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance), p => p.SetMethod is { IsPublic: true }));

    [Fact]
    public void NoScheduledAction_IsAlsoAnExecutableAction() =>
        Assert.All(ScheduledActions(), type => Assert.False(typeof(IExecutableAction).IsAssignableFrom(type)));

    [Fact]
    public void ScheduledActions_OnlyRunByHand() =>
        Assert.All(ScheduledActions(), type =>
        {
            var action = (IScheduledAction)RuntimeHelpers.GetUninitializedObject(type);
            Assert.Empty(action.DefaultTriggers);
            Assert.Null(action.MinimumInterval);
            Assert.False(action.ScheduleCountsManualRuns);
            Assert.Equal(ActionCategory.PluginInferred, action.Category);
        });

    [Fact]
    public void ScheduledActions_AreNamedForWhatTheyDo()
    {
        Assert.Equal("Apply Plex and AniDB changes", Apply().Name);
        Assert.Equal("Preview Plex and AniDB changes", Preview().Name);
    }

    [Fact]
    public void Apply_AsksFirst()
    {
        var action = Apply();
        Assert.True(action.RequiresConfirmation);
        Assert.Equal(
            "This marks items played on Plex and files watched on AniDB for the Plex owner, saves the plays of paired users in Shoko, and copies resume positions between Plex and Shoko if \"Sync resume positions\" is on, all up to the Max writes per run setting.",
            action.ConfirmationMessage);
    }

    [Fact]
    public void Preview_DoesNotAsk() => Assert.False(Preview().RequiresConfirmation);

    [Fact]
    public async Task Validate_RefusesWhenNotLinked()
    {
        _h.Config.PlexToken = "";
        var refusal = await Apply().Validate(Ct);
        Assert.Equal(
            "Link Plex and choose at least one library on the plugin's Status page first (missing: Plex token).",
            refusal?.Reason);
        Assert.NotNull(await Preview().Validate(Ct));
    }

    // The worker skips a run without a Plex URL, so the action must refuse it too rather than report success.
    [Fact]
    public async Task Validate_RefusesWithoutAPlexUrl()
    {
        _h.Config.PlexUrl = " ";
        var refusal = await Apply().Validate(Ct);
        Assert.Equal(
            "Link Plex and choose at least one library on the plugin's Status page first (missing: Plex URL).",
            refusal?.Reason);
        Assert.NotNull(await Preview().Validate(Ct));
    }

    [Fact]
    public async Task Validate_NamesTheProblemWhenTheSettingsCannotBeRead()
    {
        _settings.Throw = new InvalidOperationException("stored value 'hunter2' is invalid");

        var refusal = await Apply().Validate(Ct);

        Assert.NotNull(refusal);
        Assert.StartsWith(ReconcileWorker.SettingsNotLoaded + " (InvalidOperationException).", refusal.Reason);
        Assert.DoesNotContain("hunter2", refusal.Reason);
        Assert.NotNull(await Preview().Validate(Ct));
    }

    [Fact]
    public async Task Validate_RefusesWithNoLibrary()
    {
        _h.Rules.PlexSections = [];
        Assert.NotNull(await Apply().Validate(Ct));
        Assert.NotNull(await Preview().Validate(Ct));
    }

    [Fact]
    public async Task Validate_AllowsWhenConfigured()
    {
        Assert.Null(await Apply().Validate(Ct));
        Assert.Null(await Preview().Validate(Ct));
    }

    [Fact]
    public async Task Apply_RunsWithApplyTrueAndSourceScheduledAction()
    {
        _h.NewWatch();
        await Apply().Execute(new Reports(), Ct);

        Assert.Single(_h.Shoko.Writes);
        var meta = OnlyRunMeta();
        Assert.Equal("apply", meta.Mode);
        Assert.Equal("scheduled_action", meta.Source);
    }

    [Fact]
    public async Task Preview_RunsWithApplyFalse()
    {
        _h.NewWatch();
        await Preview().Execute(new Reports(), Ct);

        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
        var meta = OnlyRunMeta();
        Assert.Equal("plan", meta.Mode);
        Assert.Equal("scheduled_action", meta.Source);
    }

    [Fact]
    public async Task Execute_ReportsZeroThenHundred()
    {
        var reports = new Reports();
        await Apply().Execute(reports, Ct);
        Assert.Equal([0m, 100m], reports.Values);
    }

    [Fact]
    public async Task NotReadyFailsTheActionWithPlainMessage()
    {
        _h.NewWatch();
        var attempts = 0;
        _h.Plex.OnList = () =>
        {
            attempts++;
            throw new global::Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException("not ready");
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply().Execute(new Reports(), Ct));

        Assert.Contains("Shoko is still starting", failure.Message);
        Assert.Equal(WorkerStatus.Waiting, _worker.Status.LastStatus);
        Assert.Equal(0, _worker.ConsecutiveFailures);
        Assert.Equal(_h.Rules.PlexSections!.Count, attempts);
    }

    [Fact]
    public async Task Execute_FailsWhenShokoCouldNotBeRead()
    {
        _h.Shoko.Unavailable = true;
        var reports = new Reports();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply().Execute(reports, Ct));

        var meta = OnlyRunMeta();
        Assert.Contains(meta.RunId, failure.Message);
        Assert.Contains("MyList unavailable", failure.Message);
        Assert.DoesNotContain(100m, reports.Values);
    }

    // Shoko's queue shows a job as failed only when Execute throws, so a run with failed writes must not end quietly.
    [Fact]
    public async Task Execute_FailsWhenAWriteFailed()
    {
        _h.NewWatch();
        _h.Shoko.ThrowOnWrite[1] = new Shoko.ShokoException("save failed");
        var reports = new Reports();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply().Execute(reports, Ct));

        Assert.Equal(WorkerStatus.Failed, _worker.Status.LastStatus);
        Assert.Contains(OnlyRunMeta().RunId, failure.Message);
        Assert.Contains("1 write(s) failed", failure.Message);
        Assert.DoesNotContain(100m, reports.Values);
    }

    [Fact]
    public async Task Execute_FailsWhenWatchDatesWereHeldBackByAnUnreadableLedgerRow()
    {
        _h.NewWatch();
        await _h.Run();
        _h.ExecLedger("UPDATE actions SET eids = '50,x' WHERE id = 1");
        var reports = new Reports();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Preview().Execute(reports, Ct));

        var status = _worker.Status;
        Assert.Equal(WorkerStatus.LedgerUnreadable, status.LastStatus);
        Assert.Contains(status.LastRun!.RunId, failure.Message);
        Assert.Contains("Ledger row 1 cannot be read", failure.Message);
        Assert.Contains("no watch date of the Plex owner", failure.Message);
        Assert.DoesNotContain(100m, reports.Values);
    }

    [Fact]
    public async Task Execute_FailsWhenNoLibraryCouldBeRead()
    {
        _h.Plex.Sections = [];
        var reports = new Reports();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Preview().Execute(reports, Ct));

        Assert.Equal(WorkerStatus.NoLibraryRead, _worker.Status.LastStatus);
        Assert.Contains(OnlyRunMeta().RunId, failure.Message);
        Assert.Contains("None of the selected Plex libraries could be read", failure.Message);
        Assert.DoesNotContain(100m, reports.Values);
    }

    // The action and the Status page must not disagree about a run: both use the worker's reading of it.
    [Fact]
    public async Task Execute_FailsWithTheReasonTheWorkerRecorded()
    {
        _h.NewWatch();
        _h.Shoko.ThrowOnWrite[1] = new Shoko.ShokoException("save failed");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply().Execute(new Reports(), Ct));

        Assert.EndsWith(_worker.Status.LastError!, failure.Message);
    }

    // Shoko's IScheduledAction.Execute contract: a cancelled action throws, even when its run came back.
    [Fact]
    public async Task Execute_ThrowsWhenCancelledByTheTimeTheRunReturns()
    {
        _h.NewWatch();
        using var cts = new CancellationTokenSource();
        _h.Shoko.OnWrite = _ => cts.Cancel(); // the write in flight completes and the run returns normally
        var reports = new Reports();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Apply().Execute(reports, cts.Token));

        Assert.Single(_h.Shoko.Writes);
        Assert.Equal(WorkerStatus.Ok, _worker.Status.LastStatus); // the run itself is recorded as it ended
        Assert.DoesNotContain(100m, reports.Values);
    }

    [Fact]
    public async Task Apply_WaitsForARunInProgress()
    {
        _h.NewWatch();
        var inWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Shoko.OnWriteAsync = async _ =>
        {
            inWrite.TrySetResult();
            await release.Task;
        };

        var first = _h.Run(ct: Ct);
        await inWrite.Task.WaitAsync(Ct);

        var apply = Apply().Execute(new Reports(), Ct);
        await Task.Delay(200, Ct);
        Assert.False(apply.IsCompleted);

        release.SetResult();
        await first;
        await apply.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Single(_h.Shoko.Writes);
    }

    [Fact]
    public async Task Execute_PassesTheTokenToTheRunner()
    {
        _h.NewWatch();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Apply().Execute(new Reports(), cts.Token));
        Assert.Empty(_h.Shoko.Writes);
    }

    // The Status page, its auto-refresh and healthz read the worker's status, so a scheduled run must show there.
    [Fact]
    public async Task Execute_RecordsTheRunInTheWorkerStatus()
    {
        _h.NewWatch();
        await Apply().Execute(new Reports(), Ct);

        var status = _worker.Status;
        Assert.Equal(OnlyRunMeta().RunId, status.LastRun?.RunId);
        Assert.NotNull(status.LastRunAt);
        Assert.Equal(WorkerStatus.Ok, status.LastStatus);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Null(status.RunStartedAt);
    }

    [Fact]
    public async Task Execute_CountsAFailedScheduledRun()
    {
        _h.Shoko.Unavailable = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Preview().Execute(new Reports(), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply().Execute(new Reports(), Ct));

        var status = _worker.Status;
        Assert.Equal(2, status.ConsecutiveFailures);
        Assert.Equal(WorkerStatus.SnapshotUnavailable, status.LastStatus);
        Assert.NotNull(status.LastRunAt);
        Assert.Null(status.RunStartedAt);
    }

    [Fact]
    public async Task Execute_IsReportedAsActiveWhileItRuns()
    {
        _h.NewWatch();
        var inWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Shoko.OnWriteAsync = async _ =>
        {
            inWrite.TrySetResult();
            await release.Task;
        };

        var apply = Apply().Execute(new Reports(), Ct);
        await inWrite.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var active = _worker.Status;
        Assert.NotNull(active.RunStartedAt);
        Assert.True(active.ActiveApply);
        Assert.Equal(RunSources.ScheduledAction, active.ActiveSource);

        release.SetResult();
        await apply.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Null(_worker.Status.RunStartedAt);
        Assert.Null(_worker.Status.ActiveSource);
    }

    [Fact]
    public async Task Execute_ARunThatThrowsIsCountedAndStillFailsTheJob()
    {
        _h.Plex.OnList = () => throw new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply().Execute(new Reports(), Ct));

        Assert.Equal(1, _worker.Status.ConsecutiveFailures);
        Assert.Equal(WorkerStatus.ErrorPrefix + nameof(InvalidOperationException), _worker.Status.LastStatus);
        Assert.Null(_worker.Status.RunStartedAt);
    }

    // A queued request skipped while a scheduled run is in progress must not hide that run on the Status page.
    [Fact]
    public async Task AQueuedRunSkippedDuringAScheduledRunKeepsItActive()
    {
        _h.NewWatch();
        var inWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Shoko.OnWriteAsync = async _ =>
        {
            inWrite.TrySetResult();
            await release.Task;
        };
        var apply = Apply().Execute(new Reports(), Ct);
        await inWrite.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        _h.Config.PlexToken = "";
        await _worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);

        Assert.Equal(WorkerStatus.NotConfigured, _worker.Status.LastStatus);
        Assert.Equal(RunSources.ScheduledAction, _worker.Status.ActiveSource);
        Assert.NotNull(_worker.Status.RunStartedAt);

        release.SetResult();
        await apply.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Null(_worker.Status.RunStartedAt);
    }
}
