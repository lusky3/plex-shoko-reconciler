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
    public void AReportWrittenBeforeTitleAndPathExistedStillReads()
    {
        Publish(RunA);
        const string legacy =
            "rule,kind,status,rating_key,file_id,fid,eids,when,reason,detail,aid,release_group,anidb_state,anidb_viewdate\r\n"
            + "R4,report,reported,rk,,,,,no_shoko_match,,,,,\r\n"
            + "R2,set_file_watched,applied,rk2,3,33,52,2026-01-01T00:00:00+00:00,new_watch,,700,G,HDD,\r\n";
        File.WriteAllText(_tmp.File(RunA + ".csv"), legacy);
        var reader = new ReportReader(_writer, _log);

        var rows = reader.Rows(RunA);

        Assert.NotNull(rows);
        Assert.Equal(2, rows.Count);
        Assert.Equal(("rk2", "new_watch", "", ""), (rows[1].Value("rating_key"), rows[1].Value("reason"), rows[1].Value("title"), rows[1].Value("path")));
        Assert.Equal(("", ""), (rows[1]["title"], rows[1]["path"]));
        Assert.Equal(("", ""), (rows[1].Value("user"), rows[1]["user"]));
        Assert.Equal(2, reader.Summary(RunA)?.Rows);
        Assert.Equal(1, reader.Summary(RunA)?.Reasons[("R4", "no_shoko_match")]);
        var exported = ReportReader.ParseCsv(ReportReader.ToCsv(rows));
        Assert.All(exported, cells => Assert.Equal(17, cells.Count));
        Assert.Equal(["title", "path", "user"], exported[0][^3..]);
    }

    private static Outcome Unmatched(SyncUser? user) => new(
        new ReconcileAction(ActionKind.Report, Rule.R4, "rk", null, null, EquatableArray<int>.Empty, null, "no_shoko_match", User: user),
        Status.Reported);

    [Fact]
    public void AReasonCountsAllUsersAndNamesThemInOrdinalOrder()
    {
        var partner = new SyncUser(20, "partner", 2);
        _writer.Publish(Meta(RunA), [Unmatched(null)]);
        _writer.Publish(Meta(RunB), [Unmatched(partner), Unmatched(null), Unmatched(null)]);
        var reader = new ReportReader(_writer, _log);

        var change = Assert.Single(ReportReader.ReasonChanges(reader.Summary(RunB)!, reader.Summary(RunA)));

        Assert.Equal((3, 2), (change.Count, change.Change));
        Assert.Equal(["", "partner"], change.Users);
    }

    [Fact]
    public void FilmsNotInShokoAreListedLast()
    {
        static Outcome Reported(string reason) => new(
            new ReconcileAction(ActionKind.Report, Rule.R4, "rk", null, null, EquatableArray<int>.Empty, null, reason),
            Status.Reported);
        _writer.Publish(
            Meta(RunA),
            [
                .. Enumerable.Repeat(Reported(Reasons.FilmNotInShoko), 50),
                Reported(Reasons.MultiVersion),
                .. Enumerable.Repeat(Reported(Reasons.NoShokoMatch), 2),
            ]);

        var changes = ReportReader.ReasonChanges(new ReportReader(_writer, _log).Summary(RunA)!, previous: null);

        Assert.Equal([Reasons.NoShokoMatch, Reasons.MultiVersion, Reasons.FilmNotInShoko], changes.Select(c => c.Reason));
    }

    private const string OldR2bCsv =
        "rule,kind,status,rating_key,file_id,fid,eids,when,reason,detail,aid,release_group,anidb_state,anidb_viewdate,title,path\r\n"
        + "R2b,set_file_watched,reported,rk,3,33,52,2026-01-01T00:00:00+00:00,no_playback,,700,G,HDD,,,\r\n"
        + "R3,set_file_watched,reported,rk2,4,34,53,2026-01-01T00:00:00+00:00,no_playback,,700,G,HDD,,,\r\n";

    [Fact]
    public void AReportedR2bRowFromAnOldCsvCountsLikeR3()
    {
        Publish(RunA);
        File.WriteAllText(_tmp.File(RunA + ".csv"), OldR2bCsv);

        var summary = new ReportReader(_writer, _log).Summary(RunA);

        Assert.NotNull(summary);
        Assert.Equal(2, summary.Reasons[("R3", "no_playback")]);
        Assert.DoesNotContain(summary.Reasons.Keys, k => k.Item1 == "R2b");
    }

    [Theory]
    [InlineData("R3")]
    [InlineData("R2b")]
    public void TheRuleFilterMatchesBothNamesOfTheRewatchRule(string filter)
    {
        Publish(RunA);
        File.WriteAllText(_tmp.File(RunA + ".csv"), OldR2bCsv);
        var rows = new ReportReader(_writer, _log).Rows(RunA)!.ToList();
        var matches = new Web.RunFilters(filter, "", "", "");

        Assert.Equal(2, rows.Count(matches.Matches));
        Assert.False(new Web.RunFilters("R4", "", "", "").Matches(rows[0]));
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
