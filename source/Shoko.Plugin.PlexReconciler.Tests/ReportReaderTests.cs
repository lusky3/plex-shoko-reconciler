using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class ReportReaderTests : IDisposable
{
    private const string RunA = "20260301T120000Z-aaaaaa";
    private const string RunB = "20260302T120000Z-bbbbbb";

    private readonly TempDirectory _tmp = new();
    private readonly ReportWriter _writer;
    private readonly CapturingLogger<ReportReader> _log = new();

    public ReportReaderTests() => _writer = new ReportWriter(_tmp.Path);

    public void Dispose() => _tmp.Dispose();

    private static RunMeta Meta(string runId) => new(runId, "apply", true, "ok");

    private void Publish(string runId) =>
        _writer.Publish(
            Meta(runId),
            [new Outcome(new ReconcileAction(ActionKind.Report, Rule.R4, "rk", null, null, EquatableArray<int>.Empty, null, "no_shoko_match"), Status.Reported)]);

    private string MetaPath(string runId) => _tmp.File(runId + ".json");

    [Fact]
    public void RunsListsPublishedRunsNewestFirst()
    {
        Publish(RunA);
        Publish(RunB);

        var runs = new ReportReader(_writer, _log).Runs();

        Assert.Equal([RunB, RunA], runs.Select(r => r.RunId));
        Assert.Equal(1, runs[0].Rows);
        Assert.Equal(1, runs[0].Reasons[("R4", "no_shoko_match")]);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public void ARunThatCouldNotBeReadIsReadAgainOnTheNextCall()
    {
        Publish(RunA);
        var reader = new ReportReader(_writer, _log);
        var meta = File.ReadAllText(MetaPath(RunA));
        File.WriteAllText(MetaPath(RunA), "{half-written");
        Assert.Null(reader.Summary(RunA));
        Assert.Empty(reader.Runs());

        // The CSV keeps its length and write time: only the meta file became readable.
        File.WriteAllText(MetaPath(RunA), meta);

        Assert.Equal(RunA, reader.Summary(RunA)?.RunId);
        Assert.Equal([RunA], reader.Runs().Select(r => r.RunId));
    }

    [Fact]
    public void AReadSummaryIsServedFromTheCacheWhileTheCsvIsUnchanged()
    {
        Publish(RunA);
        var reader = new ReportReader(_writer, _log);
        var first = reader.Summary(RunA);
        Assert.NotNull(first);

        Assert.Same(first, reader.Summary(RunA));
        Assert.Equal(1, reader.CachedRuns);
    }

    [Fact]
    public void RunsForgetsCachedSummariesOfRunsThatAreGone()
    {
        Publish(RunA);
        Publish(RunB);
        var reader = new ReportReader(_writer, _log);
        Assert.Equal(2, reader.Runs().Count);
        Assert.Equal(2, reader.CachedRuns);

        foreach (var extension in new[] { ".csv", ".json", ".html" })
            File.Delete(_tmp.File(RunA + extension));

        Assert.Equal([RunB], reader.Runs().Select(r => r.RunId));
        Assert.Equal(1, reader.CachedRuns);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public void AnUnlistableDirectoryIsLoggedAsAWarningNotShownAsNoRuns(Type error)
    {
        Publish(RunA);
        var reader = new ReportReader(_writer, _log)
        {
            ListMetaFiles = directory => throw (Exception)Activator.CreateInstance(error, $"cannot read {directory}")!,
        };

        Assert.Empty(reader.Runs());

        var (level, message) = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains(error.Name, message);
        Assert.DoesNotContain(_tmp.Path, message);
    }

    [Fact]
    public void AMissingDirectoryIsAnEmptyListWithoutAWarning()
    {
        var reader = new ReportReader(new ReportWriter(_tmp.File("never-created")), _log);

        Assert.Empty(reader.Runs());
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public void InvalidRunIdsNeverReachTheFileSystem()
    {
        var reader = new ReportReader(_writer, _log);

        Assert.Null(reader.Summary("../" + RunA));
        Assert.Null(reader.Rows("../" + RunA));
        Assert.Equal(0, reader.CachedRuns);
    }
}
