using System.Reflection;
using System.Runtime.CompilerServices;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Plugin.PlexReconciler.Actions;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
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

    public ReconcileScheduledActionTests()
    {
        _h.Config.PlexToken = "token";
        _h.Rules.PlexSections = [4];
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<Type> ScheduledActions() =>
        typeof(Plugin).Assembly.GetTypes().Where(t => t is { IsPublic: true, IsAbstract: false } && typeof(IScheduledAction).IsAssignableFrom(t));

    private ApplyChangesAction Apply() => new(_h.Runner, new FakeSettings(_h.Config, _h.Rules));

    private PreviewChangesAction Preview() => new(_h.Runner, new FakeSettings(_h.Config, _h.Rules));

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
            "This marks items played on Plex and files watched on AniDB, up to the Max writes per run setting.",
            action.ConfirmationMessage);
    }

    [Fact]
    public void Preview_DoesNotAsk() => Assert.False(Preview().RequiresConfirmation);

    [Fact]
    public async Task Validate_RefusesWhenNotLinked()
    {
        _h.Config.PlexToken = "";
        var refusal = await Apply().Validate(Ct);
        Assert.Equal("Link Plex and choose at least one library on the plugin's Status page first.", refusal?.Reason);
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
}
