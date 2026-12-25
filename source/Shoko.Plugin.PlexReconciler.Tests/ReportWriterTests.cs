using Microsoft.Extensions.Logging;
using Moq;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Reads a CSV report back the way Python's <c>csv.DictReader</c> does: one dictionary per row, keyed by the header.</summary>
internal static class Csv
{
    public static List<Dictionary<string, string>> Read(string path)
    {
        var records = ReportReader.ParseCsv(File.ReadAllText(path));
        var header = records[0];
        return records.Skip(1).Select(r => header.Zip(r).ToDictionary(p => p.First, p => p.Second)).ToList();
    }
}

public sealed class ReportWriterTests : IDisposable
{
    private readonly TempDirectory _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private static ReconcileAction Act(ActionKind kind, Rule rule, string reason) =>
        new(kind, rule, "rk", null, null, EquatableArray<int>.Empty, null, reason);

    private List<string> Names() => Directory.EnumerateFiles(_tmp.Path).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToList();

    private void Touch(string name, string content = "x") => File.WriteAllText(_tmp.File(name), content);

    [Fact]
    public void TheRewatchRuleIsWrittenAsR3()
    {
        Assert.Equal(["R1", "R2", "R3", "R4", "R5"], Enum.GetValues<Rule>().Select(r => r.Value()));
    }

    // ---- pruning ---------------------------------------------------------------------------------------------

    [Fact]
    public void PruneKeepsNewestByRunId()
    {
        var names = Enumerable.Range(1, 5).Select(d => $"2026010{d}T000000Z-abcde{d}.csv").ToList();
        names.ForEach(n => Touch(n));
        Touch("notes.txt", "keep");
        new ReportWriter(_tmp.Path, keep: 2).Prune();
        Assert.Equal([.. names[^2..], "notes.txt"], Names());
    }

    [Fact]
    public void PruneMissingDirIsNoop() => new ReportWriter(_tmp.File("nope"), keep: 2).Prune();

    [Fact]
    public void PruneRemovesTheFilesOfARunTogether()
    {
        // Three runs, none with all three files. Counted per extension nothing is over the limit of two.
        Touch("20260101T000000Z-aaaaaa.csv");
        Touch("20260101T000000Z-aaaaaa.json");
        Touch("20260101T000000Z-aaaaaa.html");
        Touch("20260102T000000Z-bbbbbb.html");
        Touch("20260103T000000Z-cccccc.csv");
        Touch("20260103T000000Z-cccccc.json");
        new ReportWriter(_tmp.Path, keep: 2).Prune();
        Assert.Equal(
            ["20260102T000000Z-bbbbbb.html", "20260103T000000Z-cccccc.csv", "20260103T000000Z-cccccc.json"],
            Names());
    }

    [Fact]
    public void PruneLeavesFilesThatAreNotReportsAloneAndDoesNotCountThem()
    {
        string[] others =
        [
            "0000-export.csv", // sorts before every run id
            "20260101T000000Z-abc1.csv", // not a run id: the suffix is too short
            "20260101T000000Z-ABCDEF.json", // not a run id: upper case
            "20260101T000000Z-aaaaaa.csv.bak",
            "20260101T000000Z-aaaaaa.txt",
            "notes.html",
            "settings.json",
        ];
        foreach (var other in others)
            Touch(other);
        string[] runs = ["20260102T000000Z-bbbbbb.csv", "20260103T000000Z-cccccc.csv"];
        foreach (var run in runs)
            Touch(run);
        new ReportWriter(_tmp.Path, keep: 2).Prune();
        Assert.Equal(others.Concat(runs).Order(StringComparer.Ordinal), Names());
    }

    private sealed class UndeletableReportWriter(string directory, int keep, ILogger<ReportWriter> logger)
        : ReportWriter(directory, keep, logger)
    {
        protected override void RemoveFile(string path) => throw new UnauthorizedAccessException($"secret path {path}");
    }

    [Fact]
    public void PruneFailuresLoggedAtWarning()
    {
        for (var d = 1; d < 4; d++)
            Touch($"2026010{d}T000000Z-aaaaaa.csv");
        var messages = new List<(LogLevel Level, string Message)>();
        var logger = new Mock<ILogger<ReportWriter>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        logger
            .Setup(l => l.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(i => messages.Add(((LogLevel)i.Arguments[0]!, i.Arguments[2]!.ToString()!))));
        new UndeletableReportWriter(_tmp.Path, 1, logger.Object).Prune();
        Assert.Equal(2, messages.Count(m => m.Level == LogLevel.Warning && m.Message == "old report not removed (UnauthorizedAccessException)"));
        Assert.DoesNotContain(messages, m => m.Message.Contains("secret path"));
        Assert.Equal(3, Names().Count);
    }

    [Fact]
    public void PruneRemovesCrashLeftoverPartialsButTheNewest()
    {
        Touch("20260101T000000Z-aaaaaa.csv.partial");
        Touch("20260102T000000Z-bbbbbb.csv.partial");
        new ReportWriter(_tmp.Path, keep: 5).Prune();
        Assert.Equal(["20260102T000000Z-bbbbbb.csv.partial"], Names());
    }

    // ---- summary ---------------------------------------------------------------------------------------------

    [Fact]
    public void SummarySplitsReportsByReasonAndWritesByStatus()
    {
        var rep = ActionKind.Report;
        Outcome[] rows =
        [
            new(Act(rep, Rule.R4, "no_shoko_match"), Status.Reported),
            new(Act(rep, Rule.R4, "no_shoko_match"), Status.Reported),
            new(Act(rep, Rule.R4, "fallback_match"), Status.Reported),
            new(Act(rep, Rule.R3, "no_playback"), Status.Reported),
            new(Act(ActionKind.SetFileWatched, Rule.R2, "new_watch"), Status.DryRun),
            new(Act(ActionKind.SetFileWatched, Rule.R2, "new_watch"), Status.Capped),
            new(Act(ActionKind.MarkPlexPlayed, Rule.R1, "anidb_episode_watched"), Status.DryRun),
        ];
        Assert.Equal(
            [
                "R1 dry_run: 1",
                "R2 capped: 1",
                "R2 dry_run: 1",
                "R3 reported no_playback: 1",
                "R4 reported fallback_match: 1",
                "R4 reported no_shoko_match: 2",
            ],
            ReportWriter.Summarize(rows).Split('\n'));
    }

    [Fact]
    public void SummaryEmpty() => Assert.Equal("no actions", ReportWriter.Summarize([]));

    // ---- HTML ------------------------------------------------------------------------------------------------

    [Fact]
    public void HtmlReportEscapesEveryCellAndShowsSummary()
    {
        var evil = new ReconcileAction(
            ActionKind.SetFileWatched,
            Rule.R2,
            "<rk>&",
            3,
            33,
            new[] { 52 },
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "new_watch",
            ReleaseGroup: "<script>alert(\"g\")</script>");
        Outcome[] outcomes =
        [
            new(evil, Status.Failed, "<img src=x onerror=alert(1)>"),
            new(Act(ActionKind.Report, Rule.R4, "no_shoko_match"), Status.Reported),
        ];
        var path = _tmp.File("reports", "run.html");
        ReportWriter.WriteHtmlReport(outcomes, path, fid => fid == 33 ? new MyListFileState("Remote", null, 9) : null);
        var page = File.ReadAllText(path);
        Assert.StartsWith("<!doctype html>", page);
        Assert.DoesNotContain("<script", page);
        Assert.DoesNotContain("<img", page);
        Assert.DoesNotContain("<rk>", page);
        Assert.Contains("&lt;script&gt;alert(&quot;g&quot;)&lt;/script&gt;", page);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", page);
        Assert.Contains("&lt;rk&gt;&amp;", page);
        Assert.True(page.IndexOf("R2 failed: 1", StringComparison.Ordinal) < page.IndexOf("<table", StringComparison.Ordinal)); // summary counts above the table
        Assert.Contains("R4 reported no_shoko_match: 1", page);
        Assert.DoesNotContain("http", page.Replace("http-equiv", "")); // no external resources
        var header = page[page.IndexOf("<thead>", StringComparison.Ordinal)..page.IndexOf("</thead>", StringComparison.Ordinal)];
        foreach (var column in new[] { "rule", "status", "aid", "release_group", "anidb_state", "anidb_viewdate" })
            Assert.Contains($"<th>{column}</th>", header);
        Assert.Equal(3, page.Split("<tr>").Length - 1); // header + 2 rows
        Assert.Contains("<td>Remote</td>", page);
        Assert.Contains("<td>9</td>", page); // aid from the snapshot when Shoko has none
    }

    [Fact]
    public void HtmlReportEmpty()
    {
        var path = _tmp.File("run.html");
        ReportWriter.WriteHtmlReport([], path);
        Assert.Contains("no actions", File.ReadAllText(path));
    }

    // ---- CSV -------------------------------------------------------------------------------------------------

    [Fact]
    public void CsvNeutralisesFormulaCells()
    {
        var action = new ReconcileAction(
            ActionKind.Report, Rule.R4, "=HYPERLINK(1)", null, null, EquatableArray<int>.Empty, null, "+cmd", ReleaseGroup: "@SUM(A1)");
        var path = _tmp.File("r.csv");
        ReportWriter.WriteCsv([new(action, Status.Reported, "-1+1"), new(Act(ActionKind.Report, Rule.R4, "\tx"), Status.Reported, "\rx")], path);
        var rows = Csv.Read(path);
        Assert.Equal(("'=HYPERLINK(1)", "'+cmd", "'-1+1", "'@SUM(A1)"), (rows[0]["rating_key"], rows[0]["reason"], rows[0]["detail"], rows[0]["release_group"]));
        Assert.Equal(("'\tx", "'\rx"), (rows[1]["reason"], rows[1]["detail"]));
        Assert.Equal(("R4", ""), (rows[1]["rule"], rows[1]["eids"])); // ordinary and empty cells unchanged
    }

    [Fact]
    public void CsvHasPxarColumnsAndRowFormat()
    {
        var action = new ReconcileAction(
            ActionKind.SetFileWatched, Rule.R3, "rk, \"quoted\"", 3, 33, new[] { 52, 53 },
            new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.FromHours(1)), "rewatch_new_release", AnimeId: 700, ReleaseGroup: "G");
        var path = _tmp.File("r.csv");
        ReportWriter.WriteCsv([new(action, Status.Applied)], path, fid => new MyListFileState("HDD", new DateTimeOffset(2025, 5, 1, 21, 0, 0, TimeSpan.Zero).AddTicks(1_234_560), 1));
        var text = File.ReadAllText(path);
        Assert.StartsWith("rule,kind,status,rating_key,file_id,fid,eids,when,reason,detail,aid,release_group,anidb_state,anidb_viewdate,title,path,user\r\n", text);
        Assert.EndsWith(
            "R3,set_file_watched,applied,\"rk, \"\"quoted\"\"\",3,33,52;53,2026-01-01T00:00:00+00:00,rewatch_new_release,,700,G,HDD,2025-05-01T21:00:00.123456+00:00,,,\r\n",
            text);
    }

    [Fact]
    public void TitlePathAndUserAreTheLastColumnsAndTheOlderOnesKeepTheirOrder()
    {
        Assert.Equal(
            [
                "rule", "kind", "status", "rating_key", "file_id", "fid", "eids", "when", "reason", "detail", "aid",
                "release_group", "anidb_state", "anidb_viewdate", "title", "path", "user",
            ],
            ReportWriter.Columns);
    }

    [Fact]
    public void CsvRoundTripsTitleAndPath()
    {
        var action = new ReconcileAction(
            ActionKind.SetFileWatched, Rule.R2, "rk", 3, 33, new[] { 52 }, null, "new_watch",
            Title: "Show, the \"Sequel\" S01E05 Pilot", Path: "/anime/Show, the Sequel/e5.mkv");
        var path = _tmp.File("r.csv");

        ReportWriter.WriteCsv([new(action, Status.DryRun)], path);

        var row = Csv.Read(path).Single();
        Assert.Equal(("Show, the \"Sequel\" S01E05 Pilot", "/anime/Show, the Sequel/e5.mkv"), (row["title"], row["path"]));
        var read = new ReportRow(ReportReader.ParseCsv(File.ReadAllText(path))[1]);
        Assert.Equal((action.Title, action.Path), (read.Value("title"), read.Value("path")));
    }

    [Fact]
    public void ATitleOrPathThatLooksLikeAFormulaIsGuardedAndReadsBackUnchanged()
    {
        var action = new ReconcileAction(
            ActionKind.Report, Rule.R4, "rk", null, null, EquatableArray<int>.Empty, null, "no_shoko_match",
            Title: "=HYPERLINK(\"http://evil\")", Path: "@SUM(A1)/e1.mkv");
        var path = _tmp.File("r.csv");

        ReportWriter.WriteCsv([new(action, Status.Reported)], path);

        var stored = File.ReadAllText(path);
        var row = Csv.Read(path).Single();
        Assert.Equal(("'=HYPERLINK(\"http://evil\")", "'@SUM(A1)/e1.mkv"), (row["title"], row["path"]));
        var read = new ReportRow(ReportReader.ParseCsv(stored)[1]);
        Assert.Equal((action.Title, action.Path), (read.Value("title"), read.Value("path")));
        Assert.Equal(stored, ReportReader.ToCsv([read]));
    }

    private static Outcome WatchFor(SyncUser? user) => new(
        new ReconcileAction(ActionKind.SetFileWatched, Rule.R2, "rk", 3, 33, new[] { 52 }, null, "new_watch", User: user),
        Status.Applied);

    private static MyListFileState? OnAniDb(int? fid) =>
        new("HDD", new DateTimeOffset(2025, 5, 1, 21, 0, 0, TimeSpan.Zero), 700);

    [Fact]
    public void ARowNamesItsUserAndShowsTheOwnersMyListForTheOwnerOnly()
    {
        var path = _tmp.File("r.csv");

        ReportWriter.WriteCsv([WatchFor(new SyncUser(20, "partner", 2)), WatchFor(null)], path, OnAniDb);

        var lines = File.ReadAllText(path).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.EndsWith(",path,user", lines[0]);
        Assert.EndsWith(",partner", lines[1]);
        var rows = Csv.Read(path);
        Assert.Equal(["partner", ""], rows.Select(r => r["user"]));
        Assert.Equal(("", ""), (rows[0]["anidb_state"], rows[0]["anidb_viewdate"]));
        Assert.Equal(("HDD", "2025-05-01T21:00:00+00:00"), (rows[1]["anidb_state"], rows[1]["anidb_viewdate"]));
        Assert.Equal(["700", "700"], rows.Select(r => r["aid"])); // the file's anime is not the owner's data
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("", "Plex account 20")] // a pair without a name must not read as the owner
    public void TheUserCellIsGuardedAndNeverEmptyForAMappedUser(string name, string cell)
    {
        var path = _tmp.File("r.csv");

        ReportWriter.WriteCsv([WatchFor(new SyncUser(20, name, 2))], path);

        Assert.Equal(cell, Csv.Read(path).Single()["user"]);
        var read = new ReportRow(ReportReader.ParseCsv(File.ReadAllText(path))[1]);
        Assert.Equal(File.ReadAllText(path), ReportReader.ToCsv([read]));
    }

    [Fact]
    public void HtmlReportEscapesTheUser()
    {
        var path = _tmp.File("run.html");

        ReportWriter.WriteHtmlReport([WatchFor(new SyncUser(20, "<b>x</b>", 2))], path);

        var page = File.ReadAllText(path);
        Assert.Contains("<th>path</th><th>user</th>", page);
        Assert.Contains("<td>&lt;b&gt;x&lt;/b&gt;</td></tr>", page);
        Assert.DoesNotContain("<b>", page);
    }

    [Fact]
    public void HtmlReportShowsTitleAndPathEscaped()
    {
        var action = new ReconcileAction(
            ActionKind.Report, Rule.R4, "rk", null, null, EquatableArray<int>.Empty, null, "no_shoko_match",
            Title: "<b>Show</b> S01E05", Path: "/anime/<i>Show</i>/e5.mkv");
        var path = _tmp.File("run.html");

        ReportWriter.WriteHtmlReport([new(action, Status.Reported)], path);

        var page = File.ReadAllText(path);
        Assert.Contains("<th>title</th><th>path</th>", page);
        Assert.Contains("<td>&lt;b&gt;Show&lt;/b&gt; S01E05</td><td>/anime/&lt;i&gt;Show&lt;/i&gt;/e5.mkv</td>", page);
        Assert.DoesNotContain("<b>", page);
        Assert.DoesNotContain("<i>", page);
    }

    [Fact]
    public void IntegerColumnsAreNotGuardedSoANegativeIdStaysANumber()
    {
        var action = new ReconcileAction(
            ActionKind.SetFileWatched, Rule.R2, "-rk", -3, -33, new[] { 52 }, null, "-reason", AnimeId: -700, ReleaseGroup: "-G");
        var path = _tmp.File("r.csv");
        ReportWriter.WriteCsv([new(action, Status.Failed, "-detail")], path);
        var row = Csv.Read(path).Single();
        Assert.Equal(("-3", "-33", "-700"), (row["file_id"], row["fid"], row["aid"]));
        Assert.Equal(("'-rk", "'-reason", "'-detail", "'-G"), (row["rating_key"], row["reason"], row["detail"], row["release_group"]));
        Assert.Equal(File.ReadAllText(path), ReportReader.ToCsv([new ReportRow(ReportReader.ParseCsv(File.ReadAllText(path))[1])]));
    }

    [Theory]
    [InlineData("'-ZR-", "-ZR-")]
    [InlineData("'=1+1", "=1+1")]
    [InlineData("'quoted", "'quoted")]
    [InlineData("plain", "plain")]
    [InlineData("'", "'")]
    [InlineData("", "")]
    public void CsvCellValueUndoesTheFormulaGuard(string cell, string value) => Assert.Equal(value, ReportWriter.CsvCellValue(cell));

    [Theory]
    [InlineData("=x", "'=x")]
    [InlineData("'=x", "''=x")]
    [InlineData("''=x", "'''=x")]
    [InlineData("'-ZR-", "''-ZR-")]
    [InlineData("'\tx", "''\tx")]
    [InlineData("plain", "plain")]
    [InlineData("'quoted", "'quoted")]
    [InlineData("it's =x", "it's =x")]
    [InlineData("'", "'")]
    [InlineData("''", "''")]
    [InlineData("", "")]
    public void FormulaGuardRoundTrips(string value, string cell)
    {
        Assert.Equal(cell, ReportWriter.CsvSafe(value));
        Assert.Equal(value, ReportWriter.CsvCellValue(cell));
    }

    [Fact]
    public void ReExportingAReportKeepsAValueThatStartsWithAnApostropheAndAFormulaCharacter()
    {
        var action = new ReconcileAction(
            ActionKind.Report, Rule.R4, "'=x", null, null, EquatableArray<int>.Empty, null, "=y", ReleaseGroup: "'-ZR-");
        var path = _tmp.File("r.csv");
        ReportWriter.WriteCsv([new(action, Status.Reported, "plain")], path);
        var stored = File.ReadAllText(path);

        var rows = ReportReader.ParseCsv(stored).Skip(1).Select(cells => new ReportRow(cells)).ToList();

        Assert.Equal(("'=x", "=y", "'-ZR-", "plain"), (rows[0].Value("rating_key"), rows[0].Value("reason"), rows[0].Value("release_group"), rows[0].Value("detail")));
        Assert.Equal(stored, ReportReader.ToCsv(rows));
    }

    // ---- run meta --------------------------------------------------------------------------------------------

    [Fact]
    public void RunMetaRoundTrips()
    {
        var meta = new RunMeta("20260101T000000Z-abcdef", "apply", false, "stale", new[] { "R1", "R2" }, 7);
        ReportWriter.WriteRunMeta(meta, _tmp.File("m.json"));
        Assert.Equal(meta, ReportWriter.LoadRunMeta(_tmp.File("m.json")));
        var plain = new RunMeta("r", "plan", true, "ok");
        ReportWriter.WriteRunMeta(plain, _tmp.File("p.json"));
        Assert.Equal(plain, ReportWriter.LoadRunMeta(_tmp.File("p.json")));
        Assert.Equal(
            "{\"file_id\": 7, \"full\": false, \"mode\": \"apply\", \"rules\": [\"R1\", \"R2\"], \"run_id\": \"20260101T000000Z-abcdef\", \"snapshot\": \"stale\"}\n",
            File.ReadAllText(_tmp.File("m.json")));
    }

    [Fact]
    public void RunMetaRoundTripsTheSource()
    {
        var meta = new RunMeta("20260101T000000Z-abcdef", "apply", true, "ok", Source: "webhook");
        ReportWriter.WriteRunMeta(meta, _tmp.File("m.json"));

        Assert.Equal(meta, ReportWriter.LoadRunMeta(_tmp.File("m.json")));
        Assert.Equal("webhook", ReportWriter.LoadRunMeta(_tmp.File("m.json"))?.Source);
        Assert.Equal(
            "{\"file_id\": null, \"full\": true, \"mode\": \"apply\", \"rules\": null, \"run_id\": \"20260101T000000Z-abcdef\", \"snapshot\": \"ok\", \"source\": \"webhook\"}\n",
            File.ReadAllText(_tmp.File("m.json")));
    }

    [Fact]
    public void RunMetaRoundTripsTheMyListCounts()
    {
        var meta = new RunMeta("r", "plan", true, "ok", MylistRows: 52028, MylistIds: 51547);
        ReportWriter.WriteRunMeta(meta, _tmp.File("m.json"));

        Assert.Equal(meta, ReportWriter.LoadRunMeta(_tmp.File("m.json")));
        Assert.Contains("\"mylist_ids\": 51547, \"mylist_rows\": 52028", File.ReadAllText(_tmp.File("m.json")));
    }

    [Fact]
    public void RunMetaRoundTripsThatNoLibraryWasRead()
    {
        var meta = new RunMeta("r", "apply", true, "ok", NoLibraryRead: true);
        ReportWriter.WriteRunMeta(meta, _tmp.File("m.json"));

        Assert.Equal(meta, ReportWriter.LoadRunMeta(_tmp.File("m.json")));
        Assert.Contains("\"no_library_read\": true", File.ReadAllText(_tmp.File("m.json")));
    }

    [Fact]
    public void AMetaFileWithoutNoLibraryReadReadsItAsFalse()
    {
        File.WriteAllText(_tmp.File("m.json"), "{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\"}");
        Assert.False(ReportWriter.LoadRunMeta(_tmp.File("m.json"))?.NoLibraryRead);

        ReportWriter.WriteRunMeta(new RunMeta("r", "plan", true, "ok"), _tmp.File("n.json"));
        Assert.DoesNotContain("no_library_read", File.ReadAllText(_tmp.File("n.json")));
    }

    [Fact]
    public void AMetaFileWithoutTheMyListCountsReadsThemAsNull()
    {
        File.WriteAllText(_tmp.File("m.json"), "{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\"}");

        var meta = ReportWriter.LoadRunMeta(_tmp.File("m.json"));

        Assert.Null(meta?.MylistRows);
        Assert.Null(meta?.MylistIds);

        ReportWriter.WriteRunMeta(new RunMeta("r", "plan", true, "ok"), _tmp.File("n.json"));
        Assert.DoesNotContain("mylist", File.ReadAllText(_tmp.File("n.json")));
    }

    [Theory]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\"}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\", \"source\": null}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\", \"source\": 5}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\", \"source\": [\"poll\"]}")]
    public void AMetaFileWithoutAUsableSourceIsStillAMetaFile(string data)
    {
        File.WriteAllText(_tmp.File("m.json"), data);

        Assert.Equal(new RunMeta("r", "plan", true, "ok"), ReportWriter.LoadRunMeta(_tmp.File("m.json")));
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("{bad")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"dance\", \"full\": true, \"snapshot\": \"ok\"}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": 1, \"snapshot\": \"ok\"}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": null}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\", \"rules\": \"R1\"}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\", \"file_id\": true}")]
    [InlineData("{\"run_id\": \"r\", \"mode\": \"plan\", \"full\": true, \"snapshot\": \"ok\", \"file_id\": \"7\"}")]
    public void RunMetaRejectsBadFiles(string data)
    {
        File.WriteAllText(_tmp.File("m.json"), data);
        Assert.Null(ReportWriter.LoadRunMeta(_tmp.File("m.json")));
        Assert.Null(ReportWriter.LoadRunMeta(_tmp.File("missing.json")));
    }

    // ---- atomic publish (PXAR runner._finish) ----------------------------------------------------------------

    private static readonly RunMeta Meta = new("20260301T120000Z-abcdef", "apply", true, "ok");

    private static Outcome[] SomeOutcomes() => [new(Act(ActionKind.Report, Rule.R4, "no_shoko_match"), Status.Reported)];

    private sealed class ObservingReportWriter(string directory) : ReportWriter(directory)
    {
        public List<bool> CsvVisibleWhenMetaWritten { get; } = [];

        protected override void WriteMeta(RunMeta meta, string path)
        {
            base.WriteMeta(meta, path);
            CsvVisibleWhenMetaWritten.Add(File.Exists(Path.ChangeExtension(path, ".csv")));
        }
    }

    [Fact]
    public void PublishWritesCsvMetaAndHtml()
    {
        var csv = new ReportWriter(_tmp.Path).Publish(Meta, SomeOutcomes());
        Assert.Equal(_tmp.File(Meta.RunId + ".csv"), csv);
        Assert.Equal([Meta.RunId + ".csv", Meta.RunId + ".html", Meta.RunId + ".json"], Names());
        Assert.Equal(Meta, ReportWriter.LoadRunMeta(_tmp.File(Meta.RunId + ".json")));
        Assert.Equal("no_shoko_match", Csv.Read(csv).Single()["reason"]);
    }

    [Fact]
    public void CsvIsPublishedLastSoReadersNeverSeeAPartialReport()
    {
        var writer = new ObservingReportWriter(_tmp.Path);
        var csv = writer.Publish(Meta, SomeOutcomes());
        Assert.Equal([false], writer.CsvVisibleWhenMetaWritten); // the CSV wasn't visible yet when the meta file was written
        Assert.True(File.Exists(csv));
        Assert.DoesNotContain(Names(), n => n.EndsWith(".partial", StringComparison.Ordinal));
    }

    private sealed class FailingMetaReportWriter(string directory) : ReportWriter(directory)
    {
        protected override void WriteMeta(RunMeta meta, string path) => throw new IOException("disk full");
    }

    [Fact]
    public void AFailedMetaWriteLeavesNoPartialCsv()
    {
        Assert.Throws<IOException>(() => new FailingMetaReportWriter(_tmp.Path).Publish(Meta, SomeOutcomes()));
        Assert.DoesNotContain(Names(), n => n.EndsWith(".partial", StringComparison.Ordinal) || n.EndsWith(".csv", StringComparison.Ordinal));
    }

    private sealed class FailingHtmlReportWriter(string directory, int keep, Exception error, ILogger<ReportWriter>? logger = null)
        : ReportWriter(directory, keep, logger)
    {
        protected override void WriteHtml(IReadOnlyList<Outcome> outcomes, string path, FileStateLookup fileState) => throw error;
    }

    /// <summary>An older run without an HTML twin: with keep = 1, pruning removes both of its files.</summary>
    private void TouchOlderRun()
    {
        foreach (var extension in new[] { ".csv", ".json" })
            Touch("20260101T000000Z-aaaaaa" + extension);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public void AFailedHtmlWriteKeepsTheCsvAndThePublishStillSucceedsAndPrunes(Type error)
    {
        // The CSV and meta are published and the writes ledgered by now: a missing HTML twin must not turn the run
        // into a failed one.
        TouchOlderRun();
        var log = new CapturingLogger<ReportWriter>();
        var failure = (Exception)Activator.CreateInstance(error, "disk full at /secret/path")!;

        var csv = new FailingHtmlReportWriter(_tmp.Path, 1, failure, log).Publish(Meta, SomeOutcomes());

        Assert.Equal(_tmp.File(Meta.RunId + ".csv"), csv);
        Assert.Equal([Meta.RunId + ".csv", Meta.RunId + ".json"], Names()); // kept, and the older run was pruned
        var (level, message) = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains(Meta.RunId, message);
        Assert.Contains(error.Name, message);
        Assert.DoesNotContain("/secret/path", message);
    }

    [Fact]
    public void AnUnexpectedHtmlFailureStillPrunesBeforeItSurfaces()
    {
        TouchOlderRun();
        var writer = new FailingHtmlReportWriter(_tmp.Path, 1, new InvalidOperationException("bug"));

        Assert.Throws<InvalidOperationException>(() => writer.Publish(Meta, SomeOutcomes()));

        Assert.Equal([Meta.RunId + ".csv", Meta.RunId + ".json"], Names());
    }

    [Fact]
    public void PublishNeverPrunesTheRunItJustPublishedEvenWhenItsIdIsTheOldest()
    {
        // The host clock went back: the stored runs have later ids than the new one.
        foreach (var day in new[] { 5, 6, 7 })
        {
            foreach (var extension in new[] { ".csv", ".json", ".html" })
                Touch($"2026010{day}T000000Z-aaaaaa{extension}");
        }
        var published = Meta with { RunId = "20260101T000000Z-abcdef" };

        var csv = new ReportWriter(_tmp.Path, keep: 2).Publish(published, SomeOutcomes());

        Assert.True(File.Exists(csv));
        Assert.Equal(
            new[] { "20260101T000000Z-abcdef", "20260107T000000Z-aaaaaa" }
                .SelectMany(run => new[] { run + ".csv", run + ".html", run + ".json" }),
            Names());
    }

    [Fact]
    public void PublishPrunesToTheNewestRuns()
    {
        var writer = new ReportWriter(_tmp.Path, keep: 2);
        foreach (var day in new[] { 1, 2, 3 })
            writer.Publish(Meta with { RunId = $"2026010{day}T000000Z-abcdef" }, SomeOutcomes());
        Assert.Equal(6, Names().Count);
        Assert.DoesNotContain(Names(), n => n.StartsWith("20260101", StringComparison.Ordinal));
    }
}
