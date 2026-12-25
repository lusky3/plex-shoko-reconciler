using System.Net;
using Moq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shoko.Abstractions.Config.Exceptions;
using Shoko.Abstractions.Config.Services;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class PxarUiEndpointsTests : IAsyncDisposable
{
    private const string PlexSecret = "PLEX-SECRET-TOKEN-123";
    private const string WebhookSecret = "WEBHOOK-SECRET-456";
    private const string RunA = "20260101T000000Z-aaaaaa";
    private const string RunB = "20260102T000000Z-bbbbbb";
    private const string RunC = "20260103T000000Z-cccccc";
    private const string Script = "<script>alert(\"x\")&</script>";
    private const string Csp = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'self'";
    private const string Refresh = "<meta http-equiv=\"refresh\" content=\"10;url=/pxar\">";

    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class PlexWithSections : IPlexClient
    {
        public Exception? Throw { get; set; }
        public IReadOnlyList<PlexSection> Sections { get; set; } =
            [new PlexSection(4, "Anime", "show"), new PlexSection(7, "TV", "show")];

        /// <summary>Runs at the start of every read of the library list.</summary>
        public Action? OnSections { get; set; }

        public Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct = default)
        {
            OnSections?.Invoke();
            return Throw is { } failure ? throw failure : Task.FromResult(Sections);
        }

        public Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PlexItem>> ListFilmsAsync(int section, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<PlexAccount>> GetAccountsAsync(CancellationToken ct = default) =>
            Throw is { } failure
                ? throw failure
                : Task.FromResult<IReadOnlyList<PlexAccount>>([new PlexAccount(1, "owner"), new PlexAccount(20, "partner")]);

        public Task<bool> HasPlaysAsync(long accountId, CancellationToken ct = default) => Task.FromResult(true);

        public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetAccountHistoryAsync(int section, long accountId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, int>> GetViewCountsAsync(IReadOnlyCollection<string> ratingKeys, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task MarkPlayedAsync(string ratingKey, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeProbe : IPlexServerProbe
    {
        public Exception? Throw { get; set; }
        public List<string> Probed { get; } = [];

        public Task ProbeAsync(string baseUrl, CancellationToken ct = default)
        {
            Probed.Add(baseUrl);
            return Throw is { } failure ? throw failure : Task.CompletedTask;
        }
    }

    /// <summary>Keeps every log line the host writes, with the exception text, so a test can look for a secret in them.</summary>
    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        private readonly List<string> _lines = [];

        /// <summary>A copy: the host can still log the end of a request after its answer has arrived.</summary>
        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                    return [.. _lines];
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
                _lines.Add(formatter(state, exception) + " " + exception);
        }
    }

    private readonly CapturingLogs _logs = new();
    private readonly RunnerHarness _h = new();
    private readonly TempDirectory _tmp = new();
    private readonly PlexReconcilerConfig _config;
    private readonly ReconcileRules _rules;
    private readonly FakeSettings _settings;
    private readonly ReconcileWorker _worker;
    private readonly FakePlexOAuth _oauth = new();
    private readonly PlexWithSections _plex = new();
    private readonly FakeProbe _probe = new();
    private readonly FakeTimeProvider _time = new(Start);
    private readonly ReportWriter _reports;
    private readonly LedgerStore _ledger;
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    public PxarUiEndpointsTests()
    {
        _config = _h.Config;
        _rules = _h.Rules;
        _config.PlexToken = PlexSecret;
        _config.WebhookToken = WebhookSecret;
        _config.PlexUrl = "http://plex:32400";
        var settings = _settings = new FakeSettings(_config, _rules);
        _worker = new ReconcileWorker(_h.Runner, settings, NullLogger<ReconcileWorker>.Instance, _h.Plex);
        // The worker is never started here; the pages are shown as they look while its loop runs.
        _worker.Update(s => s with { LoopRunning = true });
        // The same store the worker's runner writes to, so a run's reports are the ones the pages and the scans read.
        _reports = new ReportWriter(_h.ReportsPath);
        _ledger = new LedgerStore(_tmp.File("ledger.sqlite"));

        // No snapshot reader is registered: a page that asked for one would fail.
        _app = PxarTestHost.Start(
            services =>
            {
                services.AddSingleton<TimeProvider>(_time);
                services.AddSingleton<ILoggerProvider>(_logs);
                services.AddSingleton<IReconcileSettings>(settings);
                services.AddSingleton<IPlexOAuthClient>(_oauth);
                services.AddSingleton<IPlexClient>(_plex);
                services.AddSingleton<IPlexServerProbe>(_probe);
                services.AddSingleton<IShokoUserReader>(_h.Shoko);
                services.AddSingleton<PlexLinkService>();
                services.AddSingleton(_worker);
                services.AddSingleton(_h.PositionSync);
                services.AddSingleton<PositionQueue>();
                services.AddSingleton<PositionLoop>();
                services.AddSingleton(_ledger);
                services.AddSingleton(_reports);
                services.AddSingleton<ReportReader>();
                services.AddSingleton<PositionStore>();
                services.AddSingleton(_h.PairedCopies);
            },
            app => app.MapPxarEndpoints().MapPxarUiEndpoints());
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _ledger.Dispose();
        _tmp.Dispose();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string? auth = "admin", string? origin = null, string? referer = null, HttpContent? content = null, (string Name, string Value)? extraHeader = null)
    {
        var r = new HttpRequestMessage(method, url) { Content = content };
        if (extraHeader is { } extra)
            r.Headers.Add(extra.Name, extra.Value);
        if (auth is not null)
            r.Headers.Add(TestAuthHandler.Header, auth);
        if (origin is not null)
            r.Headers.Add("Origin", origin);
        if (referer is not null)
            r.Headers.Referrer = new Uri(referer);
        return _client.SendAsync(r, Ct);
    }

    private Task<HttpResponseMessage> Post(string url, params (string, string)[] fields) =>
        Send(HttpMethod.Post, url, origin: "http://localhost", content: fields.Length == 0 ? null : Form(fields));

    /// <summary>Saves the library picker as a page opened for the current server would.</summary>
    private Task<HttpResponseMessage> PostLibraries(params (string, string)[] fields) =>
        Post("/pxar/link/sections", [("server", _config.PlexUrl), .. fields]);

    private async Task<string> Get(string url)
    {
        var r = await Send(HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadAsStringAsync(Ct);
    }

    private static Task<string> Body(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);

    private static FormUrlEncodedContent Form(params (string, string)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));

    private static ReconcileAction Act(
        Rule rule, string reason, string? ratingKey = "rk1", ActionKind kind = ActionKind.Report, string? title = null, string? path = null) =>
        new(kind, rule, ratingKey, 3, 33, new[] { 52 }, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), reason)
        {
            Title = title,
            Path = path,
        };

    private void Publish(string runId, bool full, string snapshot, params Outcome[] outcomes) =>
        _reports.Publish(new RunMeta(runId, "plan", full, snapshot), outcomes);

    private void PublishAs(string runId, string mode, string? source, params Outcome[] outcomes) =>
        _reports.Publish(new RunMeta(runId, mode, true, "ok", Source: source), outcomes);

    private static RunResult Result(string runId, SnapshotState snapshot = SnapshotState.Ok, params (string Key, int Count)[] counts) =>
        new(runId, counts.ToDictionary(c => c.Key, c => c.Count), "unused", snapshot);

    // ---- escaping ------------------------------------------------------------------------------------------

    [Fact]
    public async Task RunDetailEscapesRowsReasonsAndEchoedFilters()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, Script, "<rk>&\"", title: "<b>Show</b> S01E01", path: "/plex/<i>a</i>.mkv"), Status.Reported, Script));
        var page = await Get($"/pxar/runs/{RunA}");
        Assert.DoesNotContain("<script>", page);
        Assert.DoesNotContain("<b>Show", page);
        Assert.DoesNotContain("<i>a", page);
        Assert.Contains("&lt;script&gt;alert(&quot;x&quot;)&amp;&lt;/script&gt;", page);
        Assert.Contains("&lt;rk&gt;&amp;&quot;", page);
        Assert.Contains("&lt;b&gt;Show&lt;/b&gt; S01E01", page);
        Assert.Contains("/plex/&lt;i&gt;a&lt;/i&gt;.mkv", page);

        var echoed = await Get($"/pxar/runs/{RunA}?q={Uri.EscapeDataString(Script)}&reason={Uri.EscapeDataString(Script)}&rule=%22%3E%3Cb%3E&status=%22%3E%3Ci%3E");
        Assert.DoesNotContain("<script>", echoed);
        Assert.DoesNotContain("<b>", echoed);
        Assert.DoesNotContain("<i>", echoed);
        Assert.Contains("value=\"&lt;script&gt;alert(&quot;x&quot;)&amp;&lt;/script&gt;\"", echoed);
        Assert.Contains("&quot;&gt;&lt;b&gt;", echoed);
    }

    [Fact]
    public async Task LedgerEscapesJsonAndColumns()
    {
        _ledger.Record(RunA, Act(Rule.R1, "r", "<rk>", ActionKind.MarkPlexPlayed), Status.Applied, Script,
            new Dictionary<string, object?> { ["note"] = Script }, new Dictionary<string, object?> { ["a"] = "\"&" });
        var page = await Get("/pxar/ledger");
        Assert.DoesNotContain("<script>", page);
        Assert.Contains("&lt;rk&gt;", page);
        Assert.Contains("<pre>", page);
        Assert.Contains("&lt;script&gt;", page);
    }

    // ---- resume positions ----------------------------------------------------------------------------------

    private void StorePositions()
    {
        var positions = new PositionStore(_ledger, _time);
        var scope = new PositionScope(_config.PlexUrl!, _h.Shoko.OwnerId);
        positions.Copied("101", 7, scope, 600_000, 600_000, PositionRow.ToShoko, 0, 600_000, applied: true);
        positions.Conflict("102", 8, scope, 600_000, 480_000);
        positions.Copied("909", 9, scope with { Server = "http://another:32400" }, 600_000, 600_000, PositionRow.ToPlex, 0, 600_000, applied: true);
        positions.Conflict("808", 9, scope with { ShokoUserId = _h.Shoko.OwnerId + 1 }, 600_000, 480_000);
    }

    [Fact]
    public async Task TheStatusPageShowsThePositionsOfTheChosenServerAndUserAfterTheRules()
    {
        _config.SyncResumePositions = true;
        StorePositions();

        var page = await Get("/pxar");

        var rules = page.IndexOf(">Rules</h2>", StringComparison.Ordinal);
        var panel = page.IndexOf(">Resume positions</h2>", StringComparison.Ordinal);
        Assert.InRange(panel, rules + 1, page.IndexOf(">AniDB MyList</h2>", StringComparison.Ordinal) - 1);
        Assert.Contains("<p>Open conflicts: 1.", page);
        Assert.Contains("<td>101</td>", page);
        Assert.Contains("<td>102</td>", page);
        Assert.DoesNotContain("<td>909</td>", page);
        Assert.DoesNotContain("<td>808</td>", page);
    }

    [Fact]
    public async Task WithResumePositionsOffNothingOfThemIsRead()
    {
        await File.WriteAllTextAsync(_tmp.File("ledger.sqlite"), new string('x', 4096), Ct);

        var page = await Get("/pxar");

        Assert.Contains("Off. Turn on Sync resume positions", page);
        Assert.DoesNotContain("could not be opened", page);
    }

    [Fact]
    public async Task AnUnavailableLedgerDoesNotBreakTheStatusPage()
    {
        _config.SyncResumePositions = true;
        await File.WriteAllTextAsync(_tmp.File("ledger.sqlite"), new string('x', 4096), Ct);

        var page = await Get("/pxar");

        Assert.Contains($"<p class=\"problem\">The ledger file could not be opened ({LedgerUnavailableException.Corrupt}).", page);
        Assert.Contains(">Rules</h2>", page);
        Assert.Contains(">Runs</h2>", page);
    }

    [Fact]
    public async Task ShokoUsersThatCannotBeListedDoNotBreakTheStatusPage()
    {
        _config.SyncResumePositions = true;
        StorePositions();
        _h.Shoko.ThrowOnListUsers = new ShokoException("Shoko's users could not be listed (IOException)");

        var page = await Get("/pxar");

        Assert.Contains("<p class=\"problem\">Shoko's users could not be read, so it is not known whose positions to show.</p>", page.Replace("&#39;", "'"));
        Assert.DoesNotContain("<td>101</td>", page);
        Assert.Contains(">Runs</h2>", page);
    }

    [Fact]
    public async Task TheStatusPageShowsThePositionsPanelWithoutAPlexServer()
    {
        _config.SyncResumePositions = true;
        StorePositions();
        _config.PlexUrl = "";

        var page = await Get("/pxar");

        Assert.Contains("Nothing copied yet.", page);
    }

    [Fact]
    public async Task TheStatusPageShowsThePairedUsersCopiesUnderTheirNames()
    {
        _config.SyncResumePositions = true;
        _rules.UserMappings.AddRange([new UserMapping(20, "<b>x</b>", 2), new UserMapping(21, "sam", 3), new UserMapping(22, "sam", 4)]);
        foreach (var account in new[] { 20, 21, 30 })
            _h.PairedCopies.Add(new PairedCopy(_config.PlexUrl!, $"70{account}", account, 600_000, 0, Start, Applied: true));
        _h.PairedCopies.Add(new PairedCopy("http://another:32400", "909", 20, 600_000, 0, Start, Applied: true));

        var page = await Get("/pxar");

        Assert.Contains("<td>7020</td><td>&lt;b&gt;x&lt;/b&gt;</td>", page);
        Assert.Contains("<td>7021</td><td>sam (id 21)</td>", page);
        Assert.Contains("<td>7030</td><td>Plex account 30</td>", page);
        Assert.DoesNotContain("<td>909</td>", page);
        Assert.DoesNotContain("No webhook token is set", page);
        Assert.DoesNotContain(_logs.Lines, line => line.Contains("sam", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task TheStatusPageWarnsWhenPairedUsersHaveNoWebhookToken(bool enabled, bool pairs, bool warns)
    {
        _config.SyncResumePositions = enabled;
        _config.WebhookToken = " ";
        if (pairs)
            _rules.UserMappings.Add(new UserMapping(20, "partner", 2));

        var page = await Get("/pxar");

        Assert.Equal(warns, page.Contains("No webhook token is set, so the positions of paired users are not copied.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task R5RowsHaveWordsOnTheRunAndReportedPages()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R5, Reasons.PositionConflict), Status.Reported, "Plex 0:10:00, Shoko 0:08:00"),
            new Outcome(Act(Rule.R5, Reasons.PositionPlexNewer, "rk2", ActionKind.CopyPosition), Status.Skipped,
                "position_playing; Plex 0:10:00, Shoko none"),
            new Outcome(Act(Rule.R5, Reasons.PositionShokoNewer, "rk3", ActionKind.CopyPosition), Status.Failed,
                "<i>; Plex none, Shoko 0:10:00"));

        var run = await Get($"/pxar/runs/{RunA}");
        var reported = await Get("/pxar/reported");

        Assert.Contains("Positions differ <small>position_conflict</small>", run);
        Assert.Contains("<td>Copy resume position</td>", run);
        Assert.Contains("<td>Playing in Plex <small>position_playing</small>; Plex 0:10:00, Shoko none</td>", run);
        Assert.Contains("<td>&lt;i&gt;; Plex none, Shoko 0:10:00</td>", run);
        Assert.Contains(
            $"<td>R5</td><td><a href=\"/pxar/runs/{RunA}?status=reported&amp;rule=R5&amp;reason=position_conflict\">Positions differ</a>", reported);
    }

    // ---- users ---------------------------------------------------------------------------------------------

    private static ReconcileAction PartnerWatch(string name = "partner", string reason = "new_watch") =>
        Act(Rule.R2, reason, "rk2", ActionKind.SetFileWatched) with { User = new SyncUser(20, name, 2) };

    [Fact]
    public async Task TheRunPageShowsWhoseRowItIs()
    {
        Publish(RunA, true, "ok",
            new Outcome(PartnerWatch(), Status.DryRun),
            new Outcome(Act(Rule.R2, "new_watch", "rk1", ActionKind.SetFileWatched), Status.DryRun));

        var page = await Get($"/pxar/runs/{RunA}");

        Assert.Contains("<th scope=\"col\">User</th>", page);
        Assert.Contains("<td>partner</td>", page);
        Assert.Contains("<td>owner</td>", page);
    }

    [Fact]
    public async Task AnAccountNameIsEncodedOnEveryPageThatShowsIt()
    {
        const string name = "<b>x</b>";
        const string encoded = "<td>&lt;b&gt;x&lt;/b&gt;</td>";
        var action = PartnerWatch(name);
        Publish(RunA, true, "ok", new Outcome(action with { Kind = ActionKind.Report, Rule = Rule.R4 }, Status.Reported));
        _ledger.Record(RunA, action, Status.Applied);
        _rules.UserMappings.Add(new UserMapping(20, name, 2));

        foreach (var url in new[] { $"/pxar/runs/{RunA}", "/pxar/reported", "/pxar/ledger" })
        {
            var page = await Get(url);
            Assert.Contains(encoded, page);
            Assert.DoesNotContain(name, page);
        }
        var twin = await File.ReadAllTextAsync(Path.Combine(_h.ReportsPath, RunA + ".html"), Ct);
        Assert.Contains(encoded, twin);
        Assert.DoesNotContain(name, twin);
    }

    [Fact]
    public async Task TheReportedPageNamesTheUsersBehindATotal()
    {
        var owners = Act(Rule.R4, "no_shoko_match");
        PublishAs(RunA, "apply", null, new Outcome(owners, Status.Reported));
        PublishAs(RunB, "apply", null,
            new Outcome(owners, Status.Reported),
            new Outcome(owners, Status.Reported),
            new Outcome(owners with { User = new SyncUser(20, "partner", 2) }, Status.Reported));

        var page = await Get("/pxar/reported");

        Assert.Contains("<th scope=\"col\">Users</th>", page);
        Assert.Contains("<td>3</td><td>+2</td><td>owner, partner</td>", page);
    }

    [Fact]
    public async Task TheLedgerPageNamesTheUserOfEachRow()
    {
        _ledger.Record(RunA, Act(Rule.R2, "new_watch", "rk1", ActionKind.SetFileWatched), Status.Applied);
        var owner = await Get("/pxar/ledger");
        Assert.Contains("<th scope=\"col\">User</th>", owner);
        Assert.Contains("<td>owner</td>", owner);

        _ledger.Record(RunA, PartnerWatch(), Status.Applied);
        _rules.UserMappings.Add(null!);
        _rules.UserMappings.Add(new UserMapping(20, "partner", 2));

        var paired = await Get("/pxar/ledger");
        Assert.Contains("<td>partner</td><td>Set watched in Shoko</td>", paired);
        Assert.Contains("<td>owner</td><td>Set watched in Shoko</td>", paired);

        _rules.UserMappings.RemoveAll(pair => pair is not null);
        Assert.Contains("<td>Plex account 20</td>", await Get("/pxar/ledger"));

        _rules.UserMappings = null!;
        Assert.Contains("<td>Plex account 20</td>", await Get("/pxar/ledger"));
    }

    [Fact]
    public async Task TheLedgerPageOpensWhenTwoStoredPairsHoldOneAccount()
    {
        _ledger.Record(RunA, PartnerWatch(), Status.Applied);
        // Only a file edited by hand can hold this.
        _rules.UserMappings.AddRange([new UserMapping(20, "partner", 2), new UserMapping(20, "neighbour", 3)]);

        var page = await Get("/pxar/ledger");
        Assert.Contains("<td>partner</td>", page);
        Assert.DoesNotContain("neighbour", page);

        // One account under one name twice is not two people.
        _rules.UserMappings[1] = new UserMapping(20, "partner", 3);
        Assert.Contains("<td>partner</td>", await Get("/pxar/ledger"));
    }

    [Fact]
    public async Task TheLedgerPageStillOpensWhenThePairsCannotBeRead()
    {
        _ledger.Record(RunA, PartnerWatch(), Status.Applied);
        _settings.Throw = new InvalidOperationException("stored rules are corrupt");

        Assert.Contains("<td>Plex account 20</td>", await Get("/pxar/ledger"));
    }

    // Two accounts of one name, one named like the owner, one without a name, and one whose name is its own.
    private static readonly (long Account, string Name, string Shown)[] LookAlikes =
    [
        (20, "<b>sam", "<b>sam (id 20)"), (30, "<b>sam", "<b>sam (id 30)"), (40, "Owner", "Owner (id 40)"),
        (50, " ", "Plex account 50"), (60, "kid", "kid"),
    ];

    private static string Encoded(string name) => $"<td>{Markup.Encode(name)}</td>";

    [Fact]
    public async Task AccountsThatLookAlikeAreToldApartOnTheRunReportedAndStatusPages()
    {
        // None of the Shoko users exists, so the run leaves every pair out with a row of its own.
        _rules.UserMappings = [null!, .. LookAlikes.Select((a, i) => new UserMapping(a.Account, a.Name, 90 + i))];
        var result = await _h.Run(apply: false);

        var run = await Get($"/pxar/runs/{result.RunId}");
        var reported = await Get("/pxar/reported");
        var afterRestart = await Get("/pxar");
        _worker.Update(s => s with { LastRunAt = Start, LastStatus = WorkerStatus.Ok, LastRun = result });
        var live = await Get("/pxar");

        Assert.All(LookAlikes, a => Assert.Contains(Encoded(a.Shown), run));
        Assert.Contains(Encoded(string.Join(", ", LookAlikes.Select(a => a.Shown).Order(StringComparer.Ordinal))), reported);
        foreach (var status in new[] { afterRestart, live })
            Assert.All(LookAlikes, a => Assert.Contains($"{Markup.Encode(a.Shown)}: User pair not valid", status));
        Assert.All([run, reported, afterRestart, live], page => Assert.DoesNotContain("<b>", page));
    }

    [Fact]
    public async Task AccountsThatLookAlikeAreToldApartOnTheLedgerPage()
    {
        foreach (var (account, name, _) in LookAlikes)
        {
            _ledger.Record(RunA, PartnerWatch() with { User = new SyncUser(account, name, 2) }, Status.Applied);
            _rules.UserMappings.Add(new UserMapping(account, name, 2));
        }

        var page = await Get("/pxar/ledger");

        Assert.All(LookAlikes, a => Assert.Contains(Encoded(a.Shown), page));
        Assert.DoesNotContain("<b>", page);

        // With one of the two gone, the other's name is its own again.
        _rules.UserMappings.RemoveAll(pair => pair.PlexAccountId == 30);
        page = await Get("/pxar/ledger");
        Assert.Contains(Encoded("<b>sam"), page);
        Assert.Contains(Encoded("Plex account 30"), page);
    }

    [Theory]
    [InlineData("OWNER", new[] { "rkFirst", "rkThird" })] // the page shows "owner" for a row without a user
    [InlineData("part", new[] { "rkSecond" })]
    public async Task TheRunPageAndItsCsvSearchTheUserAsShown(string search, string[] found)
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match", "rkFirst"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "rkSecond") with { User = new SyncUser(20, "partner", 2) }, Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "rkThird") with { User = new SyncUser(40, "Owner (id 40)", 3) }, Status.Reported));

        foreach (var url in new[] { $"/pxar/runs/{RunA}", $"/pxar/runs/{RunA}/csv" })
        {
            var answer = await Get($"{url}?q={search}");
            foreach (var key in new[] { "rkFirst", "rkSecond", "rkThird" })
                Assert.Equal(found.Contains(key), answer.Contains(key, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ServersSectionsStatusAndReportedLinksEscapeDynamicValues()
    {
        _oauth.Servers = [new PlexServer(Script, [new PlexServerConnection("http://plex:32400/\"<x>", true)])];
        var servers = await Get("/pxar/link/servers");
        Assert.DoesNotContain("<script>", servers);
        Assert.DoesNotContain("<x>", servers);
        Assert.Contains("&lt;script&gt;", servers);

        _plex.Sections = [new PlexSection(4, Script, "<type>&\"")];
        var sections = await Get("/pxar/link/sections");
        Assert.DoesNotContain("<script>", sections);
        Assert.DoesNotContain("<type>", sections);
        Assert.Contains("&lt;script&gt;", sections);

        _config.PlexUrl = "http://plex:32400/\"<b>";
        var status = await Get("/pxar");
        Assert.DoesNotContain("<b>", status);
        Assert.Contains("&lt;b&gt;", status);

        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "bad&reason\"<tag>"), Status.Reported));
        var reported = await Get("/pxar/reported");
        Assert.DoesNotContain("<tag>", reported);
        Assert.Contains("reason=bad%26reason%22%3Ctag%3E", reported);
        Assert.Contains("\">bad&amp;reason&quot;&lt;tag&gt;</a>", reported);
    }

    [Fact]
    public async Task StatusEscapesWorkerErrorsSourcesAndRunIds()
    {
        _worker.Update(s => s with
        {
            RunStartedAt = Start,
            ActiveApply = false,
            ActiveSource = "<i>src</i>",
            LastRunAt = Start,
            LastStatus = "error:<u>Type</u>",
            LastError = Script,
        });
        var page = await Get("/pxar");
        Assert.DoesNotContain("<script>", page);
        Assert.DoesNotContain("<i>src", page);
        Assert.DoesNotContain("<u>", page);
        Assert.Contains("&lt;i&gt;src&lt;/i&gt;", page);
        Assert.Contains("&lt;script&gt;", page);
    }

    [Fact]
    public async Task LinkErrorPagesEscapeTheServerAddress()
    {
        _config.PlexUrl = "http://plex:32400/\"<b>";
        _plex.Throw = new PlexException("Plex GET /library/sections timed out", kind: PlexFailureKind.NoAnswer);
        var unreachable = await Body(await Send(HttpMethod.Get, "/pxar/link/sections"));
        Assert.DoesNotContain("<b>", unreachable);
        Assert.Contains("http://plex:32400/&quot;&lt;b&gt;", unreachable);

        _oauth.Servers = [new PlexServer("Home", [new PlexServerConnection("http://x/\"<em>", true)])];
        _probe.Throw = new PlexException("Plex GET /library/sections timed out");
        var refused = await Body(await Post("/pxar/link/server", ("uri", "http://x/\"<em>")));
        Assert.DoesNotContain("<em>", refused);
        Assert.Contains("Shoko could not reach http://x/&quot;&lt;em&gt;.", refused);
    }

    // ---- CSV formula guard -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+cmd")]
    [InlineData("-cmd")]
    [InlineData("@SUM(A1)")]
    [InlineData("\tcmd")]
    [InlineData("\rcmd")]
    public async Task FormulaCellsAreGuardedInCsvAndStrippedButEscapedInHtml(string cell)
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match"), Status.Reported, cell + "<i>"));
        var csv = await (await Send(HttpMethod.Get, $"/pxar/runs/{RunA}/csv")).Content.ReadAsStringAsync(Ct);
        var rows = ReportReader.ParseCsv(csv);
        Assert.Equal("'" + cell + "<i>", rows[1][ReportRow.IndexOf("detail")]);

        var html = await Get($"/pxar/runs/{RunA}");
        Assert.Contains(WebUtility.HtmlEncode(cell + "<i>"), html);
        Assert.DoesNotContain("'" + WebUtility.HtmlEncode(cell), html);
        Assert.DoesNotContain("<i>", html);
    }

    [Fact]
    public async Task CsvDownloadHeadersAndFilters()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match", "rk1"), Status.Reported),
            new Outcome(Act(Rule.R3, "other", "rk2"), Status.Reported));
        var r = await Send(HttpMethod.Get, $"/pxar/runs/{RunA}/csv?rule=R3");
        Assert.StartsWith("text/csv", r.Content.Headers.ContentType!.ToString());
        Assert.Equal("attachment", r.Content.Headers.ContentDisposition!.DispositionType);
        var rows = ReportReader.ParseCsv(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal(2, rows.Count);
        Assert.Equal("rk2", rows[1][ReportRow.IndexOf("rating_key")]);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task CsvKeepsWireValuesAndIsoTimes()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R2, "new_watch", "rk1", ActionKind.SetFileWatched), Status.DryRun));
        var rows = ReportReader.ParseCsv(await Body(await Send(HttpMethod.Get, $"/pxar/runs/{RunA}/csv")));
        Assert.Equal("dry_run", rows[1][ReportRow.IndexOf("status")]);
        Assert.Equal("set_file_watched", rows[1][ReportRow.IndexOf("kind")]);
        Assert.Equal("2026-01-01T12:00:00+00:00", rows[1][ReportRow.IndexOf("when")]);
    }

    // ---- filters ---------------------------------------------------------------------------------------------

    private void PublishFilterRun() => Publish(RunA, true, "ok",
        new Outcome(Act(Rule.R4, "no_shoko_match", "rkAlpha"), Status.Reported),
        new Outcome(Act(Rule.R3, "new_release", "rkBeta"), Status.Reported),
        new Outcome(Act(Rule.R2, "new_watch", "rkGamma", ActionKind.SetFileWatched), Status.Applied),
        new Outcome(Act(Rule.R4, "other_reason", "rkDelta"), Status.Skipped));

    [Fact]
    public async Task TheRuleFilterSelectsR3WhenTheUrlSaysTheOldNameR2b()
    {
        PublishFilterRun();
        var page = await Get($"/pxar/runs/{RunA}?rule=R2b");
        Assert.Contains("<option value=\"R3\" selected>R3</option>", page);
        Assert.DoesNotContain("value=\"R2b\"", page);
    }

    [Theory]
    [InlineData("rule=R4", new[] { "rkAlpha", "rkDelta" })]
    [InlineData("status=applied", new[] { "rkGamma" })]
    [InlineData("reason=new_release", new[] { "rkBeta" })]
    [InlineData("q=RKALPHA", new[] { "rkAlpha" })]
    [InlineData("rule=R4&status=skipped", new[] { "rkDelta" })]
    [InlineData("rule=R4&status=applied", new string[0])]
    [InlineData("rule=R4&status=reported&reason=no_shoko_match&q=alpha", new[] { "rkAlpha" })]
    public async Task FiltersNarrowTheRunDetailAndCsv(string query, string[] expected)
    {
        PublishFilterRun();
        var all = new[] { "rkAlpha", "rkBeta", "rkGamma", "rkDelta" };
        var page = await Get($"/pxar/runs/{RunA}?{query}");
        foreach (var key in all)
            Assert.Equal(expected.Contains(key), page.Contains($"<td>{key}</td>"));
        var csv = ReportReader.ParseCsv(await (await Send(HttpMethod.Get, $"/pxar/runs/{RunA}/csv?{query}")).Content.ReadAsStringAsync(Ct));
        Assert.Equal(expected.Order(), csv.Skip(1).Select(r => r[ReportRow.IndexOf("rating_key")]).Order());
    }

    [Fact]
    public async Task TheReasonFilterListsTheReasonsOfThatRunAndFiltersCanBeCleared()
    {
        PublishFilterRun();
        var page = await Get($"/pxar/runs/{RunA}");
        Assert.Contains("<select name=\"reason\">", page);
        Assert.DoesNotContain("<input name=\"reason\"", page);
        foreach (var reason in new[] { "no_shoko_match", "new_release", "new_watch", "other_reason" })
            Assert.Contains($"<option value=\"{reason}\"", page);
        Assert.DoesNotContain("<option value=\"eid_mismatch\"", page);
        Assert.DoesNotContain("Clear filters", page);

        var filtered = await Get($"/pxar/runs/{RunA}?reason=new_release");
        Assert.Contains("<option value=\"new_release\" selected>", filtered);
        Assert.Contains($"<a href=\"/pxar/runs/{RunA}\">Clear filters</a>", filtered);
    }

    // ---- run id validation -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("..%2F..%2Fetc%2Fpasswd")]
    [InlineData("20260101T000000Z-AAAAAA")]
    [InlineData("20260101T000000Z-aaaaaaa")]
    [InlineData("20260101T000000Z-zzzzzz")]
    [InlineData("not-a-run")]
    public async Task InvalidOrUnknownRunIdsAre404(string runId)
    {
        foreach (var suffix in new[] { "", "/csv" })
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/pxar/runs/{runId}{suffix}")).StatusCode);
    }

    [Theory]
    [InlineData("20260101T000000Z-aaaaaa\n")]
    [InlineData("٢٠٢٦٠١٠١T٠٠٠٠٠٠Z-aaaaaa")]
    public void RunIdValidationRejectsTrailingNewlineAndNonAsciiDigits(string runId) =>
        Assert.False(ReportReader.IsValidRunId(runId));

    // ---- runs ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RunsListIsNewestFirstWithStartKindTriggerScopeAndCounts()
    {
        PublishAs(RunA, "apply", "plex_webhook", new Outcome(Act(Rule.R4, "x"), Status.Reported));
        Publish(RunB, false, "stale");
        var page = await Get("/pxar/runs");
        Assert.True(page.IndexOf(RunB, StringComparison.Ordinal) < page.IndexOf(RunA, StringComparison.Ordinal));
        Assert.Contains("<th scope=\"col\">Started (UTC)</th>", page);
        Assert.Contains("<th scope=\"col\">Trigger</th>", page);
        Assert.Contains("<time datetime=\"2026-01-01T00:00:00+00:00\">2026-01-01 00:00 UTC</time>", page);
        Assert.Contains("<td>Plex webhook</td>", page);
        Assert.Contains("<td>Apply</td>", page);
        Assert.Contains("<td>Dry run</td>", page);
        Assert.Contains("scoped", page);
        Assert.Contains("stale", page);
        Assert.Contains("Reported: 1", page);
        Assert.DoesNotContain(">plan<", page);
    }

    [Fact]
    public async Task RunDetailShowsHowManyMyListRowsAndListsWereReadOnlyWhenRecorded()
    {
        _reports.Publish(new RunMeta(RunA, "plan", true, "ok", MylistRows: 52028, MylistIds: 51547), []);
        _reports.Publish(new RunMeta(RunB, "plan", true, "ok"), []);

        var recorded = await Get($"/pxar/runs/{RunA}");
        var older = await Get($"/pxar/runs/{RunB}");

        Assert.Contains("MyList read: 52028 rows, 51547 lists", recorded);
        Assert.DoesNotContain("MyList read:", older);
    }

    [Fact]
    public async Task RunDetailLeadsWithTitleAndPathAndSaysWhatEachRowDoes()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed, "Show S01E05 Pilot", "/plex/show/e5.mkv"), Status.DryRun),
            new Outcome(Act(Rule.R2, "new_watch", "rk2", ActionKind.SetFileWatched, "Show S01E06", "/shoko/show/e6.mkv"), Status.DryRun),
            new Outcome(Act(Rule.R4, "no_shoko_match", "rk3", title: "Show S01E07"), Status.Reported));
        var page = await Get($"/pxar/runs/{RunA}");

        Assert.Contains("<tr><td><strong>Show S01E05 Pilot</strong><br><span class=\"path\">/plex/show/e5.mkv</span></td><td>Mark played in Plex</td>", page);
        Assert.Contains("<td>Set watched in Shoko at <time datetime=\"2026-01-01T12:00:00+00:00\">2026-01-01 12:00 UTC</time></td>", page);
        Assert.Contains("<td>Reported only</td>", page);
        Assert.True(page.IndexOf("<th scope=\"col\">Episode and file</th>", StringComparison.Ordinal) < page.IndexOf("<th scope=\"col\">Plex item</th>", StringComparison.Ordinal));
        foreach (var header in new[] { "What", "Rule", "Result", "Reason", "Plex item", "Shoko file", "AniDB file", "AniDB episodes", "AniDB anime", "AniDB view date (UTC)" })
            Assert.Contains($"<th scope=\"col\">{header}</th>", page);
        foreach (var raw in new[] { ">fid<", ">eids<", ">aid<", ">kind<", ">rating_key<" })
            Assert.DoesNotContain(raw, page);
    }

    [Fact]
    public async Task RunDetailExplainsRulesResultsAndReasons()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match"), Status.Reported),
            new Outcome(Act(Rule.R2, "new_watch", "rk2", ActionKind.SetFileWatched), Status.Capped));
        var page = await Get($"/pxar/runs/{RunA}");

        Assert.Contains("<dt>R1</dt><dd>Watched on AniDB. Will be marked played in Plex.</dd>", page);
        Assert.Contains("<dt>R2</dt><dd>Watched in Plex. Will be recorded on the Shoko file.</dd>", page);
        Assert.Contains("<dt>R3</dt><dd>A re-watch of a different release.</dd>", page);
        Assert.Contains("<dt>R4</dt><dd>Could not be decided. Reported only.</dd>", page);
        Assert.Contains("Needs your attention. Nothing was changed.", page);
        Assert.Contains("Path map", page);
        Assert.Contains("Max writes per run", page);
        Assert.Contains("<td>Reported <small>reported</small></td>", page);
        Assert.Contains("<td>Held back <small>capped</small></td>", page);
        Assert.Contains("<small>no_shoko_match</small>", page);
    }

    [Fact]
    public async Task ADryRunSaysNothingChangedAndLinksToTheApplyConfirmation()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed), Status.DryRun),
            new Outcome(Act(Rule.R2, "new_watch", "rk2", ActionKind.SetFileWatched), Status.DryRun));
        var page = await Get($"/pxar/runs/{RunA}");
        Assert.Contains("Dry run. Nothing was changed. 2 writes would be made.", page);
        Assert.Contains("<a href=\"/pxar/run/apply\">Apply changes…</a>", page);
        Assert.DoesNotContain("plan, full", page);

        PublishAs(RunB, "apply", "web_ui", new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed), Status.Applied));
        var applied = await Get($"/pxar/runs/{RunB}");
        Assert.Contains("Apply run. 1 applied, 0 failed.", applied);
        Assert.Contains("web UI", applied);
        Assert.DoesNotContain("Nothing was changed", applied.Split("<details>")[0]);
    }

    [Theory]
    [InlineData(true, "ok", "Nothing to change.")]
    [InlineData(true, "stale", "The MyList was stale or empty, so the Plex owner&#39;s watch dates were not written to Shoko.")]
    [InlineData(true, "unavailable", "Nothing was compared: Shoko could not load the AniDB MyList.")]
    [InlineData(false, "ok", "Nothing to change for the items this run covered.")]
    public async Task ARunWithoutRowsSaysWhy(bool full, string snapshot, string expected)
    {
        Publish(RunA, full, snapshot);
        Assert.Contains(expected, await Get($"/pxar/runs/{RunA}"));
        Assert.Contains(expected, await Get("/pxar/runs"));
        Assert.DoesNotContain("no actions", await Get($"/pxar/runs/{RunA}"));
    }

    [Fact]
    public async Task RunDetailStatusDropdownMatchesCsvWireStatuses()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed), Status.DryRun),
            new Outcome(Act(Rule.R2, "new_watch", "rk2", ActionKind.SetFileWatched), Status.SkippedLedger));
        var page = await Get($"/pxar/runs/{RunA}");
        Assert.Contains("<option value=\"dry_run\">Dry run (dry_run)</option>", page);
        Assert.Contains("<option value=\"skipped_ledger\">Already done (skipped_ledger)</option>", page);
        Assert.DoesNotContain("<option value=\"planned\">", page);
        Assert.DoesNotContain("<option value=\"shoko_changed\">", page);
        var filtered = await Get($"/pxar/runs/{RunA}?status=dry_run");
        Assert.Contains("<td>rk1</td>", filtered);
        Assert.DoesNotContain("<td>rk2</td>", filtered);
    }

    // ---- authorization and headers ---------------------------------------------------------------------------

    /// <summary>The routes callers without a Shoko login reach (the sign-in among them); everything else needs the admin policy.</summary>
    private static readonly string[] AnonymousRoutes = ["/pxar/healthz", "/pxar/session", "/pxar/session.js", "/pxar/trigger", "/pxar/webhook/plex"];

    /// <summary>Every route the plugin maps, read from the running app so a new route cannot be left out of these tests.</summary>
    private List<(string Method, string Pattern, Microsoft.AspNetCore.Routing.RouteEndpoint Endpoint)> MappedRoutes()
    {
        var endpoints = _app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints;
        var routes = endpoints.Select(e => Assert.IsType<Microsoft.AspNetCore.Routing.RouteEndpoint>(e)).ToList();
        Assert.All(routes, e => Assert.StartsWith("/pxar", e.RoutePattern.RawText, StringComparison.Ordinal));
        return routes
            .SelectMany(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods
                .Select(m => (Method: m, Pattern: e.RoutePattern.RawText!.TrimEnd('/'), Endpoint: e)))
            .OrderBy(r => r.Method, StringComparer.Ordinal).ThenBy(r => r.Pattern, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>A request URL for a route pattern: a run id that exists on disk only if a test published it, and PIN 99.</summary>
    private static string UrlOf(string pattern) =>
        pattern.Replace("{runId}", RunA, StringComparison.Ordinal)
        + (pattern.EndsWith("/poll", StringComparison.Ordinal) ? "?pinId=99" : "");

    [Fact]
    public void TheRouteTableIsTheDocumentedOne()
    {
        Assert.Equal(
            new[]
            {
                "GET /pxar",
                "GET /pxar/api/runs",
                "GET /pxar/api/runs/{runId}",
                "GET /pxar/auth/plex/poll",
                "GET /pxar/auth/plex/resources",
                "GET /pxar/healthz",
                "GET /pxar/ledger",
                "GET /pxar/link/pending",
                "GET /pxar/link/sections",
                "GET /pxar/link/servers",
                "GET /pxar/link/unlink",
                "GET /pxar/reported",
                "GET /pxar/run/apply",
                "GET /pxar/runs",
                "GET /pxar/runs/{runId}",
                "GET /pxar/runs/{runId}/csv",
                "GET /pxar/session",
                "GET /pxar/session.js",
                "GET /pxar/users",
                "GET /pxar/webhook-token",
                "POST /pxar/auth/plex/poll",
                "POST /pxar/auth/plex/start",
                "POST /pxar/auth/plex/unlink",
                "POST /pxar/link/check",
                "POST /pxar/link/sections",
                "POST /pxar/link/server",
                "POST /pxar/link/start",
                "POST /pxar/link/unlink",
                "POST /pxar/rules",
                "POST /pxar/run",
                "POST /pxar/session",
                "POST /pxar/trigger",
                "POST /pxar/users",
                "POST /pxar/webhook-token",
                "POST /pxar/webhook/plex",
            },
            MappedRoutes().Select(r => r.Method + " " + r.Pattern));
    }

    [Fact]
    public void EveryRouteButTheAnonymousOnesCarriesTheAdminPolicy()
    {
        var routes = MappedRoutes();
        foreach (var (method, pattern, endpoint) in routes)
        {
            var anonymous = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null;
            var policies = endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>().Select(d => d.Policy).ToList();
            if (AnonymousRoutes.Contains(pattern))
            {
                Assert.True(anonymous, $"{method} {pattern} must be anonymous");
                continue;
            }
            Assert.False(anonymous, $"{method} {pattern} must not be anonymous");
            Assert.True(policies.Contains(PxarAdminSession.PolicyName), $"{method} {pattern} must require the Admin policy");
        }
        Assert.Equal(AnonymousRoutes, routes.Where(r => AnonymousRoutes.Contains(r.Pattern)).Select(r => r.Pattern).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task EveryAdminRouteTurnsAwayAnonymousAndNonAdminCallers()
    {
        foreach (var (method, pattern, _) in MappedRoutes().Where(r => !AnonymousRoutes.Contains(r.Pattern)))
        {
            var anonymous = await Send(new HttpMethod(method), UrlOf(pattern), auth: null);
            Assert.True(HttpStatusCode.Unauthorized == anonymous.StatusCode, $"{method} {pattern} without a login");
            var user = await Send(new HttpMethod(method), UrlOf(pattern), auth: "apikey");
            Assert.True(HttpStatusCode.Forbidden == user.StatusCode, $"{method} {pattern} as a non-admin");
        }
    }

    /// <summary>Everything a request could change, as one comparable value.</summary>
    private string StateFingerprint()
    {
        var link = _app.Services.GetRequiredService<PlexLinkService>();
        var reports = Directory.Exists(_h.ReportsPath) ? Directory.GetFiles(_h.ReportsPath).Length : 0;
        return string.Join(
            '|',
            _config.PlexToken, _config.PlexUrl, string.Join(',', _rules.PlexSections), _rules.R2bPolicy, string.Join(',', _rules.PathMap), string.Join(',', _rules.UserMappings), _config.PlexClientIdentifier,
            _config.WebhookToken, _config.PollMinutes, _config.MaxWrites,
            _worker.Status.QueuedRequests, _worker.Status.LastStatus, _worker.Status.RunStartedAt,
            _oauth.StartedWith.Count, _oauth.Polled.Count, link.Pending?.PinId, link.IsLinked,
            _ledger.Count(), reports, _h.Shoko.Writes.Count, _h.Plex.Scrobbles.Count);
    }

    [Fact]
    public async Task NoGetRouteChangesState()
    {
        // A sign-in request is pending and already approved on plex.tv, so a GET that completed it would show.
        _config.PlexToken = "";
        await Post("/pxar/link/start");
        _oauth.PollToken = "approved-on-plex-tv";
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match"), Domain.Status.Reported));
        var before = StateFingerprint();

        var gets = MappedRoutes().Where(r => r.Method == "GET").ToList();
        Assert.NotEmpty(gets);
        foreach (var (_, pattern, _) in gets)
        {
            var response = await Send(HttpMethod.Get, UrlOf(pattern));
            Assert.True(HttpStatusCode.InternalServerError != response.StatusCode, $"GET {pattern} failed");
            Assert.True(before == StateFingerprint(), $"GET {pattern} changed state");
        }

        // With a token stored the link pages take their other branch.
        _config.PlexToken = PlexSecret;
        before = StateFingerprint();
        foreach (var (_, pattern, _) in gets)
        {
            await Send(HttpMethod.Get, UrlOf(pattern));
            Assert.True(before == StateFingerprint(), $"GET {pattern} changed state while linked");
        }
    }

    [Theory]
    [InlineData("/pxar")]
    [InlineData("/pxar/run/apply")]
    [InlineData("/pxar/runs")]
    [InlineData("/pxar/runs/" + RunA)]
    [InlineData("/pxar/reported")]
    [InlineData("/pxar/ledger")]
    [InlineData("/pxar/users")]
    [InlineData("/pxar/link/pending")]
    [InlineData("/pxar/link/servers")]
    [InlineData("/pxar/link/sections")]
    [InlineData("/pxar/link/unlink")]
    [InlineData("/pxar/webhook-token")]
    [InlineData("/pxar/runs/nope")]
    public async Task HtmlRoutesCarryTheSecurityHeaders(string url)
    {
        Publish(RunA, true, "ok");
        var r = await Send(HttpMethod.Get, url);
        Assert.Equal(Csp, PxarUiEndpoints.ContentSecurityPolicy);
        Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("same-origin", r.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("no-store", r.Headers.GetValues("Cache-Control").Single());
    }

    [Fact]
    public async Task PagesNeverContainScriptOrSecrets()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match"), Status.Reported));
        _ledger.Record(RunA, Act(Rule.R1, "r", "rk", ActionKind.MarkPlexPlayed), Status.Applied);
        await Post("/pxar/link/start");
        var urls = new[]
        {
            "/pxar", "/pxar/run/apply", "/pxar/runs", $"/pxar/runs/{RunA}", "/pxar/reported", "/pxar/ledger",
            "/pxar/link/pending", "/pxar/link/servers", "/pxar/link/sections", "/pxar/link/unlink", "/pxar/users",
        };
        foreach (var url in urls)
        {
            var page = await Get(url);
            Assert.DoesNotContain(PlexSecret, page);
            Assert.DoesNotContain(WebhookSecret, page);
            Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" onclick", page, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("javascript:", page, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- layout, accessibility and naming --------------------------------------------------------------------

    [Theory]
    [InlineData("/pxar")]
    [InlineData("/pxar/run/apply")]
    [InlineData("/pxar/link/servers")]
    [InlineData("/pxar/link/sections")]
    [InlineData("/pxar/link/unlink")]
    [InlineData("/pxar/runs")]
    [InlineData("/pxar/runs/" + RunA)]
    [InlineData("/pxar/reported")]
    [InlineData("/pxar/ledger")]
    [InlineData("/pxar/users")]
    public async Task EveryPageHasLandmarksATitleAndAHeading(string url)
    {
        Publish(RunA, true, "ok");
        var page = await Get(url);
        Assert.Contains("<main id=\"main\">", page);
        Assert.Contains("</main>", page);
        Assert.Contains(" - Plex AniDB Reconciler</title>", page);
        Assert.Contains("<h1>", page);
        Assert.DoesNotContain("<th>", page);
        Assert.DoesNotContain("<th scope=\"col\"></th>", page);
    }

    [Fact]
    public async Task Layout_HasNoTopNavigation()
    {
        Publish(RunA, true, "ok");
        foreach (var url in new[] { "/pxar", "/pxar/runs", "/pxar/runs/" + RunA, "/pxar/reported", "/pxar/ledger", "/pxar/link/servers" })
        {
            var page = await Get(url);
            Assert.DoesNotContain("<nav", page);
            Assert.DoesNotContain("<header", page);
            Assert.DoesNotContain("topnav", page);
            Assert.DoesNotContain("aria-current=", page);
        }
    }

    [Fact]
    public async Task ErrorPagesKeepTheirInPageLinks()
    {
        var notFound = await Body(await Send(HttpMethod.Get, "/pxar/runs/nope"));
        Assert.Contains("<a href=\"/pxar\">Back to status</a>", notFound);
        var badRun = await Body(await Post("/pxar/run?apply=maybe"));
        Assert.Contains("<a href=\"/pxar\">Back to status</a>", badRun);
    }

    [Fact]
    public async Task TheStyleSheetMatchesShokosDarkThemeAndShowsFocus()
    {
        var page = await Get("/pxar");
        // Shoko's web UI is dark only ("Shoko Gray"); the page says so to the browser and uses the theme's own colors.
        Assert.Contains(":root{color-scheme:dark;", page);
        Assert.Contains("<meta name=\"color-scheme\" content=\"dark\">", page);
        Assert.Contains("<meta name=\"theme-color\" content=\"#282e38\">", page);
        Assert.Contains("--primary:#44a3ff", page);
        Assert.Contains("--panel:#2c333e", page);
        Assert.DoesNotContain("prefers-color-scheme", page);
        Assert.DoesNotContain(".topnav", page);
        // The offset for the old sticky top navigation, which is gone.
        Assert.DoesNotContain("scroll-padding-top", page);
        Assert.Contains(":focus-visible{outline:", page);
        Assert.Contains(".bad{color:", page);
        Assert.Contains(".ok{color:", page);
        Assert.Contains(".warn{color:", page);
        Assert.Contains("@media (prefers-reduced-motion:reduce)", page);
        Assert.DoesNotContain("transition:all", page);
        Assert.DoesNotContain("outline:none", page);
    }

    [Fact]
    public async Task EveryPageOffersASkipLinkToTheMainRegion()
    {
        foreach (var url in new[] { "/pxar", "/pxar/runs", "/pxar/reported", "/pxar/ledger", "/pxar/link/servers" })
        {
            var page = await Get(url);
            Assert.Contains("<a class=\"skip\" href=\"#main\">Skip to content</a>", page);
            Assert.Contains("<main id=\"main\">", page);
            Assert.True(page.IndexOf("class=\"skip\"", StringComparison.Ordinal) < page.IndexOf("<main", StringComparison.Ordinal), url);
        }
    }

    [Fact]
    public async Task TheActionGroupIsNotAParagraphSoALinkAfterAFormStaysInIt()
    {
        // A <p> is closed by the browser when it meets a <form>, which left the link after the button outside the group.
        var page = await Get("/pxar");
        Assert.Contains("<div class=\"actions\">", page);
        Assert.DoesNotContain("<p class=\"actions\">", page);
    }

    [Fact]
    public async Task TheSummaryTileDoesNotCallAStoredTokenHealthyWhenPlexRejectsIt()
    {
        var healthy = await Get("/pxar");
        Assert.Contains("<span class=\"ok\">token stored</span>", healthy);

        _worker.Update(s => s with { LastRunAt = Start, LastStatus = "error:PlexException", LastError = "Plex GET /x returned HTTP 401", LastPlexFailure = PlexFailureKind.TokenRejected });
        var rejected = await Get("/pxar");
        Assert.Contains("<span class=\"bad\">needs attention</span>", rejected);
        Assert.DoesNotContain("<span class=\"ok\">token stored</span>", rejected);
    }

    [Fact]
    public async Task PagesThatAskOneThingAreCards()
    {
        foreach (var url in new[] { "/pxar/run/apply", "/pxar/link/unlink", "/pxar/link/sections" })
            Assert.Contains("<div class=\"card\"><h1>", await Get(url));
    }

    [Fact]
    public async Task WideTablesScrollInsideANamedFocusableRegion()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match"), Status.Reported));
        _ledger.Record(RunA, Act(Rule.R1, "r", "rk", ActionKind.MarkPlexPlayed), Status.Applied);
        Assert.Contains("<div class=\"scroll\" role=\"region\" aria-label=\"Run rows\" tabindex=\"0\"><table>", await Get($"/pxar/runs/{RunA}"));
        Assert.Contains("<div class=\"scroll\" role=\"region\" aria-label=\"Ledger rows\" tabindex=\"0\"><table>", await Get("/pxar/ledger"));
    }

    [Fact]
    public async Task TheStatusPageUsesRowHeadersTheProductNameAndExplainsPxar()
    {
        var page = await Get("/pxar/");
        Assert.Contains("<h1>Plex AniDB Reconciler</h1>", page);
        Assert.Contains("<th scope=\"row\">Plex account</th>", page);
        Assert.DoesNotContain(">Setting<", page);
        Assert.Contains("PXAR in these addresses is the short name of Plex AniDB Reconciler.", page);
    }

    // ---- reported --------------------------------------------------------------------------------------------

    [Fact]
    public async Task ReportedShowsDeltaIncludingReasonsThatDroppedToZero()
    {
        Publish(RunA, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported),
            new Outcome(Act(Rule.R3, "gone_reason", "b"), Status.Reported),
            new Outcome(Act(Rule.R3, "gone_reason", "c"), Status.Reported));
        Publish(RunB, true, "ok",
            new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "d"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "e"), Status.Reported));
        Publish(RunC, false, "ok", new Outcome(Act(Rule.R4, "scoped_only", "z"), Status.Reported));
        var page = await Get("/pxar/reported");
        Assert.Contains(RunB, page);
        Assert.DoesNotContain("scoped_only", page);
        Assert.Matches(@"<small>no_shoko_match</small></td><td>3</td><td>\+2</td>", page);
        Assert.Matches(@"gone_reason</a></td><td>0</td><td>-2</td>", page);
        Assert.Contains("Needs your attention. Nothing was changed", page);
        Assert.Contains("<dt>R4</dt>", page);
    }

    [Fact]
    public async Task ReportedComparesWithThePreviousFullRunOfTheSameMode()
    {
        PublishAs(RunA, "apply", "poll",
            new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported));
        PublishAs(RunB, "plan", "web_ui",
            new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "b"), Status.Reported));
        PublishAs(RunC, "apply", "poll",
            new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "b"), Status.Reported),
            new Outcome(Act(Rule.R4, "no_shoko_match", "c"), Status.Reported));
        var page = await Get("/pxar/reported");
        Assert.Matches(@"<small>no_shoko_match</small></td><td>3</td><td>\+2</td>", page);
        Assert.Contains("previous full apply run", page);
        Assert.Contains($"<a href=\"/pxar/runs/{RunA}\">", page);
        Assert.DoesNotContain(RunB, page);
    }

    [Fact]
    public async Task ReportedWithoutAnEarlierRunOfTheSameModeSaysSo()
    {
        PublishAs(RunA, "apply", null, new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported));
        PublishAs(RunB, "plan", null, new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported));
        var page = await Get("/pxar/reported");
        Assert.Contains("There is no earlier full dry run to compare with.", page);
        Assert.Contains("<td>n/a</td>", page);
    }

    [Fact]
    public async Task ReportedExplainsFilmsNotInShokoNextToTheReason()
    {
        PublishAs(RunA, "apply", null,
            new Outcome(Act(Rule.R4, Reasons.NoShokoMatch, "a"), Status.Reported),
            new Outcome(Act(Rule.R4, Reasons.FilmNotInShoko, "b"), Status.Reported));

        var page = await Get("/pxar/reported");

        Assert.Contains("<small>film_not_in_shoko</small><br><span class=\"note\">Not in Shoko. Expected for films that aren&#39;t anime.</span></td>", page);
        Assert.Contains("<small>no_shoko_match</small></td>", page); // the others are explained in the legend
    }

    [Fact]
    public async Task ReportedWithoutRunsSaysSo()
    {
        Assert.Contains("No complete run report yet", await Get("/pxar/reported"));
    }

    [Fact]
    public async Task ReportedSkipsUnavailableRunsAndKeepsZeroDropsWhenLatestIsClean()
    {
        Publish(RunA, true, "ok", new Outcome(Act(Rule.R4, "no_shoko_match", "a"), Status.Reported));
        Publish(RunB, true, "ok");
        Publish(RunC, true, "unavailable");
        var page = await Get("/pxar/reported");
        Assert.Contains(RunB, page);
        Assert.DoesNotContain(RunC, page);
        Assert.Matches(@"<small>no_shoko_match</small></td><td>0</td><td>-1</td>", page);
    }

    // ---- ledger ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task LedgerIsNewestFirstAndPagesAreBounded()
    {
        for (var i = 1; i <= 5; i++)
            _ledger.Record(RunA, Act(Rule.R1, "r", "rk" + i, ActionKind.MarkPlexPlayed), Status.Applied);
        var p2 = await Get("/pxar/ledger?page=2&pageSize=2");
        Assert.Contains("Page 2 of 3 (5 rows)", p2);
        Assert.Contains("<td>rk3</td>", p2);
        Assert.Contains("<td>rk2</td>", p2);
        Assert.DoesNotContain("<td>rk5</td>", p2);
        Assert.Contains("href=\"/pxar/ledger?page=1&amp;pageSize=2\"", p2);
        Assert.Contains("href=\"/pxar/ledger?page=3&amp;pageSize=2\"", p2);
        Assert.Contains("Page 1 of 5", await Get("/pxar/ledger?pageSize=0"));
        Assert.Contains("Page 3 of 3", await Get("/pxar/ledger?page=99&pageSize=2"));
        Assert.Contains("Page 1 of 3", await Get("/pxar/ledger?page=0&pageSize=2"));
        var big = await Get("/pxar/ledger?pageSize=100000");
        Assert.Contains("Page 1 of 1", big);
        Assert.Contains("<td>rk1</td>", big);
        Assert.True(big.IndexOf("<td>rk5</td>", StringComparison.Ordinal) < big.IndexOf("<td>rk1</td>", StringComparison.Ordinal));
        Assert.Contains("Page 1 of 1", await Get("/pxar/ledger?pageSize=abc&page=abc"));
    }

    [Fact]
    public async Task LedgerClampsPageSizeTo500()
    {
        for (var i = 0; i < 3; i++)
            _ledger.Record(RunA, Act(Rule.R1, "r", "rk", ActionKind.MarkPlexPlayed), Status.Applied);
        Assert.Equal(500, PxarUiEndpoints.MaxPageSize);
        Assert.Equal(100, PxarUiEndpoints.DefaultPageSize);
        Assert.Contains("Page 1 of 1", await Get("/pxar/ledger?pageSize=501"));
    }

    [Fact]
    public async Task LedgerHasReadableHeadersALinkToTheRunAndFormattedTimes()
    {
        _ledger.Record(RunA, Act(Rule.R2, "new_watch", "rk1", ActionKind.SetFileWatched), Status.Applied);
        var page = await Get("/pxar/ledger");
        foreach (var header in new[] { "Run", "Recorded (UTC)", "Rule", "Action", "Result", "Plex item", "Shoko file", "AniDB file", "Watch date written (UTC)", "Before", "After" })
            Assert.Contains($"<th scope=\"col\">{header}</th>", page);
        foreach (var raw in new[] { ">rating_key<", ">file_id<", ">fid<", ">when<", ">before<" })
            Assert.DoesNotContain(raw, page);
        Assert.Contains($"<td><a href=\"/pxar/runs/{RunA}\">{RunA}</a></td>", page);
        Assert.Contains("<td><time datetime=\"2026-01-01T12:00:00+00:00\">2026-01-01 12:00 UTC</time></td>", page);
        Assert.Contains("<td>Set watched in Shoko</td>", page);
    }

    [Fact]
    public async Task AnUnavailableLedgerIsExplainedNotA500()
    {
        File.WriteAllText(_tmp.File("ledger.sqlite"), new string('x', 4096));
        var r = await Send(HttpMethod.Get, "/pxar/ledger");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("The ledger file could not be opened", page);
        Assert.Contains("No run will write until it can.", page);
        Assert.DoesNotContain(_tmp.Path, page);
        Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Theory]
    [InlineData(0, 1, 100, 1, 1, 0)]
    [InlineData(5, 2, 2, 2, 3, 2)]
    [InlineData(5, 99, 2, 3, 3, 4)]
    [InlineData(5, 0, 2, 1, 3, 0)]
    [InlineData(5, 1, 0, 1, 5, 0)]
    [InlineData(5, 1, 100000, 1, 1, 0)]
    public void PagingIsComputedInOnePlace(long total, int page, int size, int expectedPage, int expectedLast, int expectedOffset)
    {
        var paging = Paging.For(total, page, size, PxarUiEndpoints.MaxPageSize);
        Assert.Equal(expectedPage, paging.Page);
        Assert.Equal(expectedLast, paging.Last);
        Assert.Equal(expectedOffset, paging.Offset);
    }

    // ---- starting a run --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("true", true, "/pxar?queued=apply")]
    [InlineData("false", false, "/pxar?queued=dry")]
    public async Task SameOriginPostQueuesARunAndRedirectsWithItsOutcome(string apply, bool expected, string location)
    {
        var r = await Post($"/pxar/run?apply={apply}");
        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal(location, r.Headers.Location!.OriginalString);
        Assert.True(_worker.TryDequeue(out var request));
        Assert.Equal(new TriggerRequest(null, expected, "web_ui"), request);
    }

    [Fact]
    public async Task ARepeatedOrRefusedRunRequestSaysSo()
    {
        await Post("/pxar/run?apply=true");
        await Post("/pxar/run?apply=false");
        Assert.Equal("/pxar?queued=already", (await Post("/pxar/run?apply=true")).Headers.Location!.OriginalString);
        Assert.Equal("/pxar?queued=already-dry", (await Post("/pxar/run?apply=false")).Headers.Location!.OriginalString);

        _worker.CompleteQueue();
        Assert.Equal("/pxar?queued=full", (await Post("/pxar/run?apply=true")).Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("queued=dry", "Dry run queued.")]
    [InlineData("queued=apply", "Apply run queued.")]
    [InlineData("queued=already", "An apply run is already waiting.")]
    [InlineData("queued=already-dry", "A dry run is already waiting.")]
    [InlineData("queued=full", "The queue is full. Try again shortly.")]
    [InlineData("unlinked=1", "The Plex token and server address were removed, and the token was signed out at plex.tv. Library choices are kept for linking again.")]
    [InlineData("unlinked=local", "The Plex token and server address were removed here, but the token could not be signed out at plex.tv. To stop it working, remove the &quot;Shoko Plex Reconciler&quot; device under authorised devices in your Plex account. Library choices are kept for linking again.")]
    [InlineData("unlinked=none", "No Plex token was stored. The server address was removed. Library choices are kept for linking again.")]
    [InlineData("saved=libraries", "Libraries saved.")]
    public async Task TheStatusPageShowsAFixedNoticeForAKnownOutcome(string query, string notice) =>
        Assert.Contains($"<p class=\"notice\" role=\"status\">{notice}</p>", await Get("/pxar?" + query));

    [Theory]
    [InlineData("queued=%3Cb%3Ehello")]
    [InlineData("queued=hello")]
    [InlineData("notice=hello")]
    [InlineData("unlinked=hello")]
    [InlineData("saved=hello")]
    public async Task TheStatusPageNeverReflectsQueryText(string query)
    {
        var page = await Get("/pxar?" + query);
        Assert.DoesNotContain("hello", page);
        Assert.DoesNotContain("role=\"status\"", page);
    }

    [Theory]
    [InlineData("http://evil.example", null)]
    [InlineData("null", null)]
    [InlineData(null, "http://evil.example/page")]
    [InlineData("http://localhost", "http://evil.example/page")]
    [InlineData("http://localhost:8111", null)]
    public async Task CrossOriginPostIsRejected(string? origin, string? referer)
    {
        var r = await Send(HttpMethod.Post, "/pxar/run?apply=true", origin: origin, referer: referer);
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.False(_worker.TryDequeue(out _));
    }

    [Fact]
    public async Task PostWithSameOriginRefererIsAllowedAndBadApplyIs400()
    {
        Assert.Equal(HttpStatusCode.SeeOther, (await Send(HttpMethod.Post, "/pxar/run?apply=false", referer: "http://localhost/pxar")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/pxar/run?apply=maybe")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/pxar/run")).StatusCode);
    }

    [Fact]
    public async Task EveryPostRouteRefusesACrossOriginRequest()
    {
        await Post("/pxar/link/start");
        _oauth.PollToken = "attacker-approved-token";
        var before = StateFingerprint();

        var posts = MappedRoutes().Where(r => r.Method == "POST").ToList();
        Assert.NotEmpty(posts);
        foreach (var (_, pattern, _) in posts)
        {
            // The webhook has no admin branch: only its token counts, so the admin identity is simply not enough.
            var refusal = pattern == "/pxar/webhook/plex" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            foreach (var (header, value) in new[] { ("Origin", "http://evil.example"), ("Referer", "http://evil.example/page"), ("Sec-Fetch-Site", "cross-site") })
            {
                var crossSite = new HttpRequestMessage(HttpMethod.Post, UrlOf(pattern)) { Content = Form(("pin", "99"), ("uri", "http://plex:32400"), ("section", "7"), ("user_20", "2")) };
                crossSite.Headers.Add(TestAuthHandler.Header, "admin");
                crossSite.Headers.Add(header, value);
                var response = await _client.SendAsync(crossSite, Ct);
                Assert.True(refusal == response.StatusCode, $"POST {pattern} with {header}: {(int)response.StatusCode}");
            }
            Assert.True(before == StateFingerprint(), $"POST {pattern} changed state");
        }
        Assert.Equal(PlexSecret, _config.PlexToken);
        Assert.False(_worker.TryDequeue(out _));
        Assert.Empty(_oauth.Polled);
    }

    [Fact]
    public async Task CrossOriginGuardRejectsNonHttpSchemes()
    {
        var r = await Send(HttpMethod.Post, "/pxar/run?apply=false", origin: "ftp://localhost");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
    }

    // ---- apply confirmation ----------------------------------------------------------------------------------

    [Fact]
    public async Task TheStatusPageOffersADryRunButtonAndOnlyALinkTowardsApply()
    {
        var page = await Get("/pxar");
        Assert.Contains("<form method=\"post\" action=\"/pxar/run?apply=false\"><button type=\"submit\" class=\"primary\">Dry run (changes nothing)</button></form>", page);
        Assert.Contains("<a href=\"/pxar/run/apply\">Apply changes…</a>", page);
        Assert.DoesNotContain("action=\"/pxar/run?apply=true\"", page);
        Assert.DoesNotContain("Run Plan", page);
        Assert.DoesNotContain("Run Apply", page);
    }

    [Fact]
    public async Task TheApplyConfirmationSaysWhatApplyDoesAndQueuesNothing()
    {
        _config.MaxWrites = 123;
        var page = await Get("/pxar/run/apply");
        Assert.Contains("Apply marks episodes played in Plex and sets watch dates in Shoko and AniDB, up to 123 writes.", page);
        Assert.Contains("Nothing is ever marked unwatched.", page);
        Assert.Contains("Apply plans again when it starts, so what it changes can differ from the dry run.", page);
        Assert.Contains("There is no full dry run yet.", page);
        Assert.Contains("<form method=\"post\" action=\"/pxar/run?apply=true\"><button type=\"submit\" class=\"primary\">Apply now</button></form>", page);
        Assert.Contains("<a href=\"/pxar\">Cancel</a>", page);
        Assert.False(_worker.TryDequeue(out _));
    }

    [Fact]
    public async Task TheApplyConfirmationNamesResumePositionsOnlyWhenTheyAreCopied()
    {
        const string Copies = "<p>It also copies resume positions between Plex and Shoko, within the same limit.</p>";
        Assert.DoesNotContain("resume positions", await Get("/pxar/run/apply"));

        _config.SyncResumePositions = true;

        Assert.Contains(Copies, await Get("/pxar/run/apply"));
    }

    [Fact]
    public async Task TheApplyConfirmationNamesTheNewestFullDryRunAndItsWriteCount()
    {
        PublishAs(RunA, "plan", "web_ui",
            new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed), Status.DryRun),
            new Outcome(Act(Rule.R2, "new_watch", "rk2", ActionKind.SetFileWatched), Status.DryRun),
            new Outcome(Act(Rule.R4, "no_shoko_match", "rk3"), Status.Reported));
        PublishAs(RunB, "apply", "poll", new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed), Status.Applied));
        Publish(RunC, false, "ok", new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk9", ActionKind.MarkPlexPlayed), Status.DryRun));
        var page = await Get("/pxar/run/apply");
        Assert.Contains($"<a href=\"/pxar/runs/{RunA}\">{RunA}</a>", page);
        Assert.Contains("would make 2 writes", page);
        Assert.DoesNotContain(RunC, page);
    }

    private const string CountsHeldFilms =
        "Films of a movie library that is not confirmed are counted there, but apply does not write them until you save the libraries.";

    [Fact]
    public async Task TheApplyConfirmationSaysWhenTheDryRunCountedFilmsThatAreNotWritten()
    {
        _rules.PlexSections = [4, 7];
        _rules.ConfirmedServer = _config.PlexUrl;
        PublishAs(RunA, "plan", "web_ui",
            LibraryRow(Reasons.LibraryNotConfirmed),
            new Outcome(Act(Rule.R2, "new_watch", "rk2", ActionKind.SetFileWatched), Status.DryRun));

        Assert.Contains(CountsHeldFilms + " <a href=\"/pxar/link/sections\">Choose libraries</a>", await Get("/pxar/run/apply"));

        // Saved since that dry run: apply does write them now.
        _rules.ConfirmedSections = [4, 7];
        Assert.DoesNotContain("not confirmed", await Get("/pxar/run/apply"));
    }

    [Fact]
    public async Task TheApplyConfirmationDoesNotMentionFilmsWhenTheNewestDryRunHeldNoneBack()
    {
        _rules.PlexSections = [4, 7];
        PublishAs(RunA, "plan", "web_ui", LibraryRow(Reasons.LibraryNotConfirmed));
        PublishAs(RunB, "plan", "web_ui", LibraryRow(Reasons.LibraryWithoutMatch));

        Assert.DoesNotContain("not confirmed", await Get("/pxar/run/apply"));
    }

    [Fact]
    public async Task TheApplyConfirmationHasNoApplyButtonWhileSettingsAreMissing()
    {
        _rules.PlexSections = [];
        var page = await Get("/pxar/run/apply");
        Assert.Contains("Apply cannot start yet", page);
        Assert.DoesNotContain("Apply now", page);
    }

    // ---- status: worker --------------------------------------------------------------------------------------

    [Fact]
    public async Task AnIdleWorkerShowsIdleTheRunControlsAndNoRefresh()
    {
        _worker.Update(s => s with { NextPollAt = Start.AddMinutes(15), EffectivePollMinutes = 15 });
        _config.PollMinutes = 15;
        var page = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Now</th><td>Idle</td>", page);
        Assert.Contains("<th scope=\"row\">Waiting</th><td>0 requests</td>", page);
        Assert.Contains("<th scope=\"row\">Next automatic apply run</th><td><time datetime=\"2026-03-01T12:15:00+00:00\">2026-03-01 12:15 UTC</time></td>", page);
        Assert.DoesNotContain("http-equiv", page);
        Assert.DoesNotContain("Next scheduled run", page);
    }

    [Fact]
    public async Task AnActiveRunIsNamedThePageRefreshesAndTheRunControlsAreHidden()
    {
        _worker.Update(s => s with { RunStartedAt = Start, ActiveApply = true, ActiveSource = "web_ui", QueuedRequests = 2 });
        var page = await Get("/pxar?queued=apply");
        Assert.Contains("Running: apply (web UI), started <time datetime=\"2026-03-01T12:00:00+00:00\">2026-03-01 12:00 UTC</time>", page);
        Assert.Contains("<td>2 requests</td>", page);
        Assert.Contains(Refresh, page);
        Assert.DoesNotContain("action=\"/pxar/run", page);
        Assert.DoesNotContain("href=\"/pxar/run/apply\"", page);

        _worker.Update(s => s with { ActiveApply = false, ActiveSource = "poll" });
        Assert.Contains("Running: dry run (automatic poll), started", await Get("/pxar"));

        _worker.Update(s => s with { ActiveApply = true, ActiveSource = RunSources.QuickAction });
        Assert.Contains("Running: apply (Shoko quick action), started", await Get("/pxar"));
    }

    [Fact]
    public async Task AStoppedWorkerWithWaitingRequestsSaysSoAndDoesNotReload()
    {
        await Post("/pxar/run?apply=false");
        _worker.Update(s => s with { LoopRunning = false, LastStatus = "error:InvalidOperationException", LastError = Script });

        var page = await Get("/pxar");

        Assert.DoesNotContain("http-equiv", page);
        Assert.DoesNotContain("This page reloads", page);
        Assert.Contains("The background worker is not running, so runs do not start. 1 request is waiting. Restart Shoko to start it again.", page);
        Assert.Contains("Last error: " + WebUtility.HtmlEncode(Script), page);
        Assert.DoesNotContain(Script, page);
        Assert.DoesNotContain("action=\"/pxar/run", page);
        Assert.Contains("<th scope=\"row\">Background loop</th><td><span class=\"bad\">stopped</span></td>", page);
    }

    [Fact]
    public async Task AStoppedIdleWorkerSaysSoWithoutALastError()
    {
        _worker.Update(s => s with { LoopRunning = false });

        var page = await Get("/pxar");

        Assert.Contains("The background worker is not running, so runs do not start. Restart Shoko to start it again.", page);
        Assert.DoesNotContain("Last error:", page);
        Assert.DoesNotContain("http-equiv", page);
        Assert.DoesNotContain("action=\"/pxar/run", page);
    }

    [Fact]
    public async Task ARunningWorkerShowsNoStoppedWarning()
    {
        var page = await Get("/pxar");
        Assert.DoesNotContain("The background worker is not running", page);
        Assert.Contains("<th scope=\"row\">Background loop</th><td>running</td>", page);
    }

    [Fact]
    public async Task AWaitingRequestAlsoRefreshesAndHidesTheRunControls()
    {
        await Post("/pxar/run?apply=false");
        var page = await Get("/pxar");
        Assert.Contains("<td>1 request</td>", page);
        Assert.Contains(Refresh, page);
        Assert.DoesNotContain("action=\"/pxar/run", page);
    }

    [Fact]
    public async Task OnlyTheStatusPageRefreshes()
    {
        _worker.Update(s => s with { RunStartedAt = Start, ActiveApply = true, ActiveSource = "web_ui" });
        foreach (var url in new[] { "/pxar/runs", "/pxar/reported", "/pxar/ledger", "/pxar/run/apply" })
            Assert.DoesNotContain("http-equiv", await Get(url));
    }

    [Theory]
    [InlineData("error:PlexException", "Plex GET /library/sections/4/all returned HTTP 401", PlexFailureKind.TokenRejected, "Plex rejected the stored token. Unlink and link with Plex again.")]
    [InlineData("error:PlexException", "Plex GET /library/sections/4/all timed out", PlexFailureKind.NoAnswer, "Plex did not answer at http://plex:32400.")]
    [InlineData("error:PlexException", "Plex GET /library/sections/4/all returned HTTP 301", PlexFailureKind.Redirect, "The Plex URL http://plex:32400 redirects to another address.")]
    [InlineData("error:PlexException", "Plex GET /library/sections/4/all returned HTTP 500", PlexFailureKind.Other, "Plex answered with an error: Plex GET /library/sections/4/all returned HTTP 500")]
    [InlineData("error:PlexException", "Plex GET /library/sections/4/all returned HTTP 401", null, "Plex answered with an error: Plex GET /library/sections/4/all returned HTTP 401")]
    [InlineData("error:LedgerUnavailableException", "the ledger is unavailable: corrupt (SQLite error 26)", null, "The ledger file could not be opened (the ledger is unavailable: corrupt (SQLite error 26)). No run will write until it can.")]
    [InlineData("error:InvalidOperationException", "InvalidOperationException", null, "The run stopped on an unexpected error (InvalidOperationException). Shoko's log has the details.")]
    public async Task AFailedRunIsExplainedAndShowsNoStaleCounts(string status, string error, PlexFailureKind? kind, string expected)
    {
        _worker.Update(s => s with { LastRunAt = Start, LastStatus = status, LastError = error, LastPlexFailure = kind, LastRun = null, ConsecutiveFailures = 1 });
        var page = await Get("/pxar");
        Assert.Contains(WebUtility.HtmlEncode(expected), page);
        Assert.Contains("<th scope=\"row\">Last run counts</th><td>none (run failed)</td>", page);
        Assert.Contains("<th scope=\"row\">Last result</th><td><span class=\"bad\">Failed</span>", page);
    }

    [Fact]
    public async Task AChangedPlexServerIsExplainedInTheRunsPanelAndLeavesPlexNormal()
    {
        const string message = "The Plex address or token changed <while> the run was reading.";
        _worker.Update(s => s with { LastRunAt = Start, LastStatus = "error:PlexException", LastError = message, LastPlexFailure = PlexFailureKind.ServerChanged, ConsecutiveFailures = 1 });

        var page = await Get("/pxar");

        var shown = $"<div class=\"problem\">{WebUtility.HtmlEncode(message)}</div>"; // no prefix, encoded
        var plex = page[page.IndexOf("<h2 id=\"panel-plex\">", StringComparison.Ordinal)..page.IndexOf("<h2 id=\"panel-anidb-mylist\">", StringComparison.Ordinal)];
        Assert.DoesNotContain("class=\"problem\"", plex);
        Assert.Contains(shown, page[page.IndexOf("<h2 id=\"panel-runs\">", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("needs attention", page);
        Assert.DoesNotContain("Plex answered with an error", page);
        Assert.Contains("<th scope=\"row\">Last run counts</th><td>none (run failed)</td>", page);
    }

    [Fact]
    public async Task APlexFailureIsShownInThePlexSectionWithItsNextStep()
    {
        _worker.Update(s => s with { LastRunAt = Start, LastStatus = "error:PlexException", LastError = "Plex GET /x returned HTTP 401", LastPlexFailure = PlexFailureKind.TokenRejected });
        var page = await Get("/pxar");
        var plex = page[page.IndexOf("<h2 id=\"panel-plex\">", StringComparison.Ordinal)..page.IndexOf("<h2 id=\"panel-anidb-mylist\">", StringComparison.Ordinal)];
        Assert.Contains("Plex rejected the stored token.", plex);
        Assert.Contains("href=\"/pxar/link/unlink\"", plex);

        _worker.Update(s => s with { LastError = "Plex GET /x timed out", LastPlexFailure = PlexFailureKind.NoAnswer });
        page = await Get("/pxar");
        plex = page[page.IndexOf("<h2 id=\"panel-plex\">", StringComparison.Ordinal)..page.IndexOf("<h2 id=\"panel-anidb-mylist\">", StringComparison.Ordinal)];
        Assert.Contains("Plex did not answer at http://plex:32400.", plex);
        Assert.Contains("href=\"/pxar/link/servers\"", plex);

        _worker.Update(s => s with { LastError = "Plex GET /x returned HTTP 301: redirects", LastPlexFailure = PlexFailureKind.Redirect });
        page = await Get("/pxar");
        plex = page[page.IndexOf("<h2 id=\"panel-plex\">", StringComparison.Ordinal)..page.IndexOf("<h2 id=\"panel-anidb-mylist\">", StringComparison.Ordinal)];
        Assert.Contains("The Plex URL http://plex:32400 redirects to another address.", plex);
        Assert.Contains("<a href=\"/pxar/link/servers\">Choose a server</a>", plex);
    }

    [Fact]
    public async Task WaitingForShokoIsShownAsWaitingNotAsAFailure()
    {
        _worker.Update(s => s with { LoopRunning = true, Heartbeat = Start, LastStatus = WorkerStatus.Waiting });
        var page = await Get("/pxar");
        Assert.Contains("Waiting for Shoko to start", page);
        Assert.DoesNotContain(">Failed</span>", page);
        Assert.DoesNotContain("unexpected error", page);
    }

    [Fact]
    public async Task ARunThatDidNotStartNamesTheMissingSettingsWithLinks()
    {
        _config.PlexUrl = "";
        _rules.PlexSections = [];
        _worker.Update(s => s with { LastRunAt = Start, LastStatus = WorkerStatus.NotConfigured, LastError = "Not configured: missing Plex URL, Plex libraries" });
        var page = await Get("/pxar");
        Assert.Contains("The last run did not start.", page);
        Assert.Contains("No Plex server chosen. <a href=\"/pxar/link/servers\">Choose a server</a>", page);
        Assert.Contains("No Plex libraries selected.", page);
        Assert.Contains("<th scope=\"row\">Last run counts</th><td>none (run did not start)</td>", page);

        _config.PlexToken = "";
        var unlinked = await Get("/pxar");
        Assert.Contains("No Plex token stored.", unlinked);
        Assert.Contains("Link with Plex", unlinked);
    }

    [Fact]
    public async Task FailedWritesLinkToTheRunAndACleanRunSaysNothingToChange()
    {
        _worker.Update(s => s with
        {
            LastRunAt = Start,
            LastStatus = WorkerStatus.Failed,
            LastError = "2 write(s) failed; the run report has the details",
            LastRun = Result(RunA, SnapshotState.Ok, ("failed", 2), ("applied", 1)),
        });
        var page = await Get("/pxar");
        Assert.Contains("2 write(s) failed; the run report has the details", page);
        Assert.Contains($"<a href=\"/pxar/runs/{RunA}\">{RunA}</a>: ", page);
        Assert.Contains("Applied: 1", page);
        Assert.Contains("Failed: 2", page);

        _worker.Update(s => s with { LastStatus = WorkerStatus.Ok, LastError = null, LastRun = Result(RunB) });
        var clean = await Get("/pxar");
        Assert.Contains($"<a href=\"/pxar/runs/{RunB}\">{RunB}</a>: Nothing to change.", clean);
        Assert.Contains("<span class=\"ok\">OK</span>", clean);
        Assert.DoesNotContain("no actions", clean);
    }

    [Fact]
    public async Task WithNothingInMemoryTheNewestReportIsShownAsTheLastRun()
    {
        var never = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Last run</th><td>never</td>", never);
        Assert.Contains("<th scope=\"row\">Last run counts</th><td>none yet</td>", never);

        PublishAs(RunA, "apply", "poll", new Outcome(Act(Rule.R4, "no_shoko_match"), Status.Reported));
        PublishAs(RunB, "plan", "web_ui",
            new Outcome(Act(Rule.R1, "anidb_episode_watched", "rk1", ActionKind.MarkPlexPlayed), Status.DryRun));
        var page = await Get("/pxar");
        Assert.Contains("<time datetime=\"2026-01-02T00:00:00+00:00\">2026-01-02 00:00 UTC</time> (from the run history)", page);
        Assert.Contains($"<a href=\"/pxar/runs/{RunB}\">{RunB}</a>: ", page);
        Assert.Contains("Dry run: 1", page);
        Assert.Contains("MyList at last run: <span class=\"ok\">ok</span>", page);

        _worker.Update(s => s with { LastRunAt = Start, LastStatus = WorkerStatus.Ok, LastRun = Result(RunC) });
        Assert.DoesNotContain("from the run history", await Get("/pxar"));
    }

    [Fact]
    public async Task ThePollIntervalShownIsTheOneInUseAndAChangeNeedsARestart()
    {
        _config.PollMinutes = 30;
        _worker.Update(s => s with { EffectivePollMinutes = 15 });
        var changed = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Poll interval</th><td>every 15 minutes", changed);
        Assert.Contains("Poll interval changed: restart Shoko to apply.", changed);

        _config.PollMinutes = 15;
        var same = await Get("/pxar");
        Assert.DoesNotContain("restart Shoko", same);

        _worker.Update(s => s with { EffectivePollMinutes = 0 });
        _config.PollMinutes = 0;
        var off = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Poll interval</th><td>off</td>", off);
        Assert.Contains("<th scope=\"row\">Next automatic apply run</th><td>polling is off</td>", off);
    }

    // ---- status: Plex, MyList and settings -------------------------------------------------------------------

    [Fact]
    public async Task ThePlexAccountRowSaysATokenIsStoredNotThatItWorks()
    {
        var page = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Plex account</th><td>token stored</td>", page);
        Assert.Contains("<th scope=\"row\">Webhook token</th><td>set</td>", page);
        Assert.DoesNotContain(">linked<", page);
        Assert.DoesNotContain("Plex token</th>", page);
        Assert.Contains("href=\"/pxar/link/unlink\"", page);
        Assert.DoesNotContain("action=\"/pxar/link/unlink\"", page);

        _config.PlexUrl = "";
        Assert.Contains("<a href=\"/pxar/link/servers\">Next step: choose a server</a>", await Get("/pxar"));
    }

    [Fact]
    public async Task AnUnlinkedAccountWithKeptChoicesSaysTheyAreKept()
    {
        // Unlinking removes the server address with the token, so only the libraries are left to keep.
        _config.PlexToken = "";
        _config.PlexUrl = "";
        var page = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Plex account</th><td><span class=\"bad\">not linked</span>", page);
        Assert.Contains("The libraries below are kept for linking again.", page);
        Assert.DoesNotContain("The server and libraries", page);
        Assert.Contains("<form method=\"post\" action=\"/pxar/link/start\"><button type=\"submit\" class=\"primary\">Link with Plex</button></form>", page);

        _rules.PlexSections = [];
        Assert.DoesNotContain("kept for linking again", await Get("/pxar"));
    }

    [Fact]
    public async Task NoSelectedLibraryIsAWarningNotAll()
    {
        _rules.PlexSections = [];
        var page = await Get("/pxar");
        Assert.Contains("<span class=\"warn\">none selected: runs will scan nothing</span>", page);
        Assert.Contains("href=\"/pxar/link/sections\"", page);
        Assert.DoesNotContain("(all)", page);

        _rules.PlexSections = [4, 7];
        Assert.Contains("<th scope=\"row\">Libraries</th><td>4, 7</td>", await Get("/pxar"));
    }

    // ---- library notes -------------------------------------------------------------------------------------

    private static Outcome LibraryRow(string reason) => LibraryReading.Row(new LibraryNote(7, Script, reason));

    /// <summary>The "Library notes" row of the Status page for these reasons, in this order.</summary>
    private static string LibraryNotesRow(params string[] reasons) =>
        "<th scope=\"row\">Library notes from the last run</th><td>"
        + string.Concat(reasons.Select(reason => $"{PxarLabels.ForReason(reason)!.Name} <small>{reason}</small><br>"))
        + "<a href=\"/pxar/link/sections\">Choose libraries</a></td>";

    [Theory]
    [InlineData(Reasons.LibraryUnavailable)]
    [InlineData(Reasons.LibraryUnsupported)]
    [InlineData(Reasons.LibraryWithoutMatch)]
    [InlineData(Reasons.LibraryNotConfirmed)]
    public async Task StatusNamesTheLibrariesThatNeedAttention(string reason)
    {
        PublishAs(RunA, "apply", RunSources.Poll, LibraryRow(reason), new Outcome(Act(Rule.R4, Reasons.NoShokoMatch), Status.Reported));

        Assert.Contains(LibraryNotesRow(reason), await Get("/pxar"));
    }

    [Fact]
    public async Task StatusNamesOnlyTheLibrariesOfTheNewestUsableReport()
    {
        PublishAs(RunA, "apply", RunSources.Poll, LibraryRow(Reasons.LibraryUnsupported), LibraryRow(Reasons.LibraryUnavailable));
        // A run without the MyList read no library, so it says nothing about them.
        Publish(RunB, true, "unavailable");
        Assert.Contains(LibraryNotesRow(Reasons.LibraryUnavailable, Reasons.LibraryUnsupported), await Get("/pxar"));

        PublishAs(RunC, "apply", RunSources.Poll, new Outcome(Act(Rule.R4, Reasons.NoShokoMatch), Status.Reported));
        Assert.DoesNotContain("Library notes", await Get("/pxar"));
    }

    [Fact]
    public async Task AConfirmedLibraryIsNoLongerNamed()
    {
        PublishAs(RunA, "apply", RunSources.Poll, LibraryRow(Reasons.LibraryNotConfirmed));
        _rules.PlexSections = [4, 7];
        _rules.ConfirmedSections = [4];
        _rules.ConfirmedServer = _config.PlexUrl;
        Assert.Contains(LibraryNotesRow(Reasons.LibraryNotConfirmed), await Get("/pxar"));

        // Only a file edited by hand can hold no list at all.
        _rules.ConfirmedSections = null!;
        Assert.Contains(LibraryNotesRow(Reasons.LibraryNotConfirmed), await Get("/pxar"));

        _rules.ConfirmedSections = [4, 7];
        Assert.DoesNotContain("Library notes", await Get("/pxar"));
    }

    [Fact]
    public async Task ARunThatReadNoLibraryIsExplainedWithALinkToThePicker()
    {
        _h.Plex.Sections = [];
        await _worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);

        var page = await Get("/pxar");

        Assert.Contains("<th scope=\"row\">Last result</th><td><span class=\"bad\">No library read</span> <small>no_library_read</small></td>", page);
        Assert.Matches("<div class=\"problem\">None of the selected Plex libraries could be read[^<]*<a href=\"/pxar/link/sections\">Choose libraries</a></div>", page);

        // Without a server the picker cannot open.
        _config.PlexUrl = "";
        Assert.Matches("<div class=\"problem\">None of the selected Plex libraries could be read[^<]*</div>", await Get("/pxar"));
    }

    [Fact]
    public async Task ARunThatReadNoLibraryStillShowsAsOneAfterARestart()
    {
        _h.Plex.Sections = [];
        await _h.Run(); // the worker has no memory of it, as after a restart

        var page = await Get("/pxar");

        Assert.Contains("(from the run history)", page);
        Assert.Contains("<th scope=\"row\">Last result</th><td><span class=\"bad\">No library read</span> <small>no_library_read</small></td>", page);
        Assert.DoesNotContain("<div class=\"problem\">", page); // a run read from the history has no error text
    }

    [Fact]
    public async Task FromTheHistoryNoLibraryReadComesBeforeFailedWrites()
    {
        _reports.Publish(
            new RunMeta(RunA, "apply", true, "ok", NoLibraryRead: true),
            [new Outcome(Act(Rule.R2, "r", kind: ActionKind.SetFileWatched), Status.Failed)]);

        Assert.Contains("<small>no_library_read</small>", await Get("/pxar"));
    }

    [Fact]
    public async Task AQuickActionReportDoesNotHideTheLibraryNotes()
    {
        PublishAs(RunA, "apply", RunSources.Poll, LibraryRow(Reasons.LibraryUnavailable));
        PublishAs(RunB, "apply", RunSources.QuickAction);

        Assert.Contains(LibraryNotesRow(Reasons.LibraryUnavailable), await Get("/pxar"));
    }

    [Fact]
    public async Task TheLibraryNotesOfferThePickerOnlyWhenItCanOpen()
    {
        PublishAs(RunA, "apply", RunSources.Poll, LibraryRow(Reasons.LibraryUnavailable));
        _config.PlexUrl = "";

        var page = await Get("/pxar");

        Assert.Contains("<th scope=\"row\">Library notes from the last run</th><td>Library not found in Plex <small>library_unavailable</small></td>", page);
        Assert.DoesNotContain("href=\"/pxar/link/sections\"", page);
    }

    [Theory]
    [InlineData(SnapshotState.Ok, "MyList at last run: <span class=\"ok\">ok</span>", null)]
    [InlineData(SnapshotState.Stale, "MyList at last run: <span class=\"warn\">stale</span>", "Stale or empty: the Plex owner&#39;s watch dates will not be written to Shoko until the MyList is available. Run &#39;Sync MyList&#39; in Shoko.")]
    [InlineData(SnapshotState.Unavailable, "MyList at last run: <span class=\"bad\">unavailable</span>", "Unavailable: Shoko could not load the AniDB MyList. Check Shoko&#39;s AniDB login and ban status.")]
    public async Task TheMyListStateComesFromTheLastRun(SnapshotState state, string expected, string? remedy)
    {
        _worker.Update(s => s with { LastRunAt = Start, LastStatus = WorkerStatus.Ok, LastRun = Result(RunA, state) });
        var page = await Get("/pxar");
        Assert.Contains(expected, page);
        if (remedy is not null)
            Assert.Contains(remedy, page);
        Assert.DoesNotContain("Last fetched", page);
        Assert.DoesNotContain("(fresh)", page);
    }

    [Fact]
    public async Task TheMyListStateIsUnknownBeforeAnyRun() =>
        Assert.Contains("MyList at last run: not known yet", await Get("/pxar"));

    [Fact]
    public async Task TheStatusPageShowsThePathMapTheShokoUserAndTheAddressesToPaste()
    {
        _rules.PathMap = [new PathMapEntry("/a", "/b"), new PathMapEntry("/c", "/d")];
        _config.ShokoUserId = 7;
        var page = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Path map</th><td>2 entries</td>", page);
        Assert.Contains("<th scope=\"row\">Shoko user</th><td>id 7</td>", page);
        Assert.Contains("<code>http://localhost/pxar/webhook/plex?token=YOUR_WEBHOOK_TOKEN</code>", page);
        Assert.Contains("<code>http://localhost/pxar/trigger</code>", page);
        Assert.DoesNotContain(WebhookSecret, page);

        _rules.PathMap = [new PathMapEntry("/a", "/b")];
        _config.ShokoUserId = null;
        _config.WebhookToken = "";
        var unset = await Get("/pxar");
        Assert.Contains("<td>1 entry</td>", unset);
        Assert.Contains("<th scope=\"row\">Shoko user</th><td>the first admin user</td>", unset);
        Assert.Contains("Webhook disabled.", unset);

        _config.WebhookToken = " \t";
        Assert.Contains("Webhook disabled.", await Get("/pxar"));
    }

    // ---- webhook token ---------------------------------------------------------------------------------------

    private static readonly System.Text.RegularExpressions.Regex Hex32 = new("^[0-9a-f]{32}$");

    [Fact]
    public async Task GeneratingATokenSavesAndShowsItOnce()
    {
        var old = _config.WebhookToken;
        var r = await Post("/pxar/webhook-token");

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Null(r.Headers.Location);
        Assert.Contains("no-store", r.Headers.GetValues("Cache-Control").Single());
        Assert.StartsWith(Csp + "; script-src 'sha256-", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("same-origin", r.Headers.GetValues("Referrer-Policy").Single());
        var token = _config.WebhookToken;
        Assert.Matches(Hex32, token);
        Assert.NotEqual(old, token);
        var page = await Body(r);
        Assert.Contains("New webhook token saved. Copy it now; it won&#39;t be shown again.", page);
        Assert.Contains($"<code id=\"new-token\" class=\"token\">{token}</code>", page);
        Assert.Contains($"<code>http://localhost/pxar/webhook/plex?token={token}</code>", page);
        Assert.Contains($"{{&quot;X-Pxar-Token&quot;: &quot;{token}&quot;}}", page);
        Assert.DoesNotContain("YOUR_WEBHOOK_TOKEN", page);
        Assert.DoesNotContain(old, page);

        var later = await Get("/pxar");
        Assert.DoesNotContain(token, later);
        Assert.Contains("YOUR_WEBHOOK_TOKEN", later);
    }

    [Fact]
    public async Task TheOneTimeTokenAnswerDoesNotReloadWhileARunIsWaiting()
    {
        await Post("/pxar/run?apply=false");
        Assert.True(_worker.Status.QueuedRequests > 0);
        Assert.Contains("http-equiv=\"refresh\"", await Get("/pxar"));

        var page = await Body(await Post("/pxar/webhook-token"));

        Assert.Contains($"<code id=\"new-token\" class=\"token\">{_config.WebhookToken}</code>", page);
        Assert.DoesNotContain("http-equiv=\"refresh\"", page);
    }

    private static readonly System.Text.RegularExpressions.Regex InlineScript =
        new("<script>(.*?)</script>", System.Text.RegularExpressions.RegexOptions.Singleline);

    [Fact]
    public async Task TheTokenAnswerAllowsOnlyItsOwnCopyScript()
    {
        var r = await Post("/pxar/webhook-token");
        var page = await Body(r);
        var token = _config.WebhookToken;

        Assert.Contains($"<code id=\"new-token\" class=\"token\">{token}</code>", page);
        Assert.Contains("<button type=\"button\" data-copy=\"new-token\" hidden>Copy</button>", page);
        Assert.Contains("<span id=\"new-token-status\" role=\"status\" aria-live=\"polite\"></span>", page);
        var script = Assert.Single(InlineScript.Matches(page)).Groups[1].Value;
        // The served script is the very text that was hashed, with LF line endings only.
        Assert.Equal(PxarHtmlRenderer.CopyScript, script);
        Assert.DoesNotContain('\r', script);
        Assert.DoesNotContain(token, script);
        Assert.Contains("navigator.clipboard", script);
        Assert.Contains("execCommand('copy')", script);
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(script)));
        Assert.Equal($"{Csp}; script-src 'sha256-{hash}'", r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Theory]
    [InlineData("/pxar")]
    [InlineData("/pxar/webhook-token")]
    public async Task OtherPagesCarryNoScriptAndTheUsualPolicy(string path)
    {
        var r = await Send(HttpMethod.Get, path);
        var page = await Body(r);

        Assert.DoesNotContain("<script", page);
        Assert.DoesNotContain("data-copy", page);
        Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public void HiddenElementsStayHiddenDespiteButtonStyles() =>
        Assert.Contains("[hidden]{display:none!important}", PxarStyle.Css);

    // Beside a long library name and a badge a flex item would otherwise be squeezed on a narrow screen.
    [Fact]
    public void ACheckboxKeepsItsSize() =>
        Assert.Contains("input[type=checkbox]{flex-shrink:0;width:1.1rem;height:1.1rem;", PxarStyle.Css);

    [Fact]
    public async Task TheTokenConfirmPageChangesNothing()
    {
        var before = StateFingerprint();
        var page = await Get("/pxar/webhook-token");

        Assert.Contains("action=\"/pxar/webhook-token\"", page);
        Assert.Contains("Generate new token", page);
        Assert.Contains("stops working at once", page);
        Assert.Contains("href=\"/pxar\">Cancel</a>", page);
        Assert.DoesNotContain(WebhookSecret, page);
        Assert.Equal(before, StateFingerprint());
        Assert.Equal(WebhookSecret, _config.WebhookToken);
    }

    [Fact]
    public async Task ACrossOriginOrAnonymousTokenPostIsRefused()
    {
        var cross = await Send(HttpMethod.Post, "/pxar/webhook-token", origin: "http://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        Assert.Equal(WebhookSecret, _config.WebhookToken);

        var anonymous = await Send(HttpMethod.Post, "/pxar/webhook-token", auth: null, origin: "http://localhost");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(WebhookSecret, _config.WebhookToken);
    }

    [Fact]
    public async Task ATokenSaveRefusedByShokoShowsTheMessageAndKeepsTheOldToken()
    {
        _settings.UpdateThrow = new ConfigurationValidationException(
            "save",
            TestConfigurationInfo.For<PlexReconcilerConfig>(Mock.Of<IConfigurationService>(), null),
            new Dictionary<string, IReadOnlyList<string>> { ["WebhookToken"] = ["not acceptable"] });

        var r = await Post("/pxar/webhook-token");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("Shoko refused the webhook token: Unable to save configuration for &quot;PlexReconcilerConfig&quot; due to 1 validation errors occurring.", await Body(r));
        Assert.Equal(WebhookSecret, _config.WebhookToken);
    }

    [Fact]
    public async Task ATokenSaveThatFailsIsLoggedWithoutTheTokenAnd500()
    {
        _settings.UpdateThrow = new InvalidOperationException("disk is read-only");

        var r = await Post("/pxar/webhook-token");

        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("See the Shoko log", page);
        Assert.DoesNotContain("disk is read-only", page);
        Assert.Equal(WebhookSecret, _config.WebhookToken);
        Assert.Contains(_logs.Lines, l => l.Contains("The webhook token could not be saved", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains(WebhookSecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEmptyTokenSaysTheWebhookIsDisabled()
    {
        _config.WebhookToken = "";
        var page = await Get("/pxar");
        Assert.Contains("Webhook disabled. <code>/pxar/trigger</code> accepts only a Shoko admin API key.", page);
    }

    [Fact]
    public async Task TheStatusPageShowsTheTautulliExamplesAndTheTestDialogNote()
    {
        var page = await Get("/pxar");
        Assert.Contains("<code>http://localhost/pxar/trigger</code>", page);
        Assert.Contains("X-Pxar-Token", page);
        Assert.Contains("<code>{&quot;rating_key&quot;: &quot;{rating_key}&quot;, &quot;account_id&quot;: &quot;{user_id}&quot;}</code>", page);
        Assert.Contains("/pxar/webhook/plex?token=YOUR_WEBHOOK_TOKEN", page);
        Assert.Contains("Test Notifications", page);
        Assert.DoesNotContain("Addresses for Plex and Tautulli", page);
    }

    [Fact]
    public async Task ANewTokenWorksAtOnceAndTheOldOneIsRejected()
    {
        var old = _config.WebhookToken;
        await Post("/pxar/webhook-token");
        var token = _config.WebhookToken;

        var accepted = await Send(HttpMethod.Post, "/pxar/trigger", auth: null, extraHeader: ("X-Pxar-Token", token));
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var rejected = await Send(HttpMethod.Post, $"/pxar/trigger?token={old}", auth: null);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public async Task TheNewTokenAppearsNowhereElse()
    {
        await Post("/pxar/webhook-token");
        var token = _config.WebhookToken;
        // The header, not the query: a token in a URL is written by the web server's own request log, which is not this plugin's.
        var trigger = await Send(HttpMethod.Post, "/pxar/trigger?rating_key=1", auth: null, extraHeader: ("X-Pxar-Token", token));
        Assert.Equal(HttpStatusCode.Accepted, trigger.StatusCode);
        await _worker.RunOneAsync(new TriggerRequest(null, false, "test"), Ct);

        foreach (var url in new[] { "/pxar/healthz", "/pxar/api/runs" })
        {
            var response = await Send(HttpMethod.Get, url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain(token, await Body(response));
            Assert.DoesNotContain(token, string.Join(' ', response.Headers.SelectMany(h => h.Value)));
        }
        Assert.DoesNotContain(_logs.Lines, l => l.Contains(token, StringComparison.Ordinal));
        var files = Directory.GetFiles(_h.ReportsPath, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
            Assert.DoesNotContain(token, await File.ReadAllTextAsync(file, Ct));
    }

    // ---- Plex link flow --------------------------------------------------------------------------------------

    [Fact]
    public async Task LinkFlowIsServerDrivenFromStartToLibraries()
    {
        _config.PlexToken = "";
        _config.PlexUrl = "";
        _rules.PlexSections = [];
        var start = await Post("/pxar/link/start");
        Assert.Equal(HttpStatusCode.SeeOther, start.StatusCode);
        Assert.Equal("/pxar/link/pending", start.Headers.Location!.OriginalString);

        var html = await Get("/pxar/link/pending");
        Assert.Contains("target=\"_blank\" rel=\"noopener noreferrer\"", html);
        Assert.Contains("https://app.plex.tv/auth", html);
        // The form names the request it checks (its id, never its code), so a stale tab cannot complete a newer one.
        Assert.Contains(
            "<form method=\"post\" action=\"/pxar/link/check\"><input type=\"hidden\" name=\"pin\" value=\"99\"><button type=\"submit\" class=\"primary\">Check link status</button></form>",
            html);
        Assert.Contains("<form method=\"post\" action=\"/pxar/link/start\"><button type=\"submit\">Start over</button></form>", html);
        Assert.Contains("Approve within 30 minutes.", html);
        Assert.Contains("This sign-in request was started <time datetime=\"2026-03-01T12:00:00+00:00\">2026-03-01 12:00 UTC</time>.", html);
        Assert.DoesNotContain("name=\"code\"", html);
        Assert.DoesNotContain("(code ", html);
        Assert.DoesNotContain(">CODE<", html);

        var waiting = await Post("/pxar/link/check", ("pin", "99"));
        Assert.Equal(HttpStatusCode.SeeOther, waiting.StatusCode);
        Assert.Equal("/pxar/link/pending?waiting=1", waiting.Headers.Location!.OriginalString);
        Assert.Contains("Not approved yet. Approve the link on plex.tv, then check again.", await Get("/pxar/link/pending?waiting=1"));
        Assert.Equal("", _config.PlexToken);

        _oauth.PollToken = "NEW-TOKEN";
        var done = await Post("/pxar/link/check", ("pin", "99"));
        Assert.Equal(HttpStatusCode.SeeOther, done.StatusCode);
        Assert.Equal("/pxar/link/servers", done.Headers.Location!.OriginalString);
        Assert.Equal("NEW-TOKEN", _config.PlexToken);

        var servers = await Get("/pxar/link/servers");
        Assert.Contains("http://plex:32400", servers);
        Assert.DoesNotContain("NEW-TOKEN", servers);
        var pick = await Post("/pxar/link/server", ("uri", "http://plex:32400"));
        Assert.Equal(HttpStatusCode.SeeOther, pick.StatusCode);
        Assert.Equal("/pxar/link/sections", pick.Headers.Location!.OriginalString);
        Assert.Equal("http://plex:32400", _config.PlexUrl);

        var sections = await Get("/pxar/link/sections");
        Assert.Contains("type=\"checkbox\" name=\"section\" value=\"4\"", sections);
        var save = await PostLibraries(("section", "7"), ("section", "4"), ("section", "4"));
        Assert.Equal(HttpStatusCode.SeeOther, save.StatusCode);
        Assert.Equal("/pxar?saved=libraries", save.Headers.Location!.OriginalString);
        Assert.Equal([4, 7], _rules.PlexSections);
    }

    [Fact]
    public async Task TheLinkCheckIsNotAGetAndIgnoresAPinFromTheQueryString()
    {
        _config.PlexToken = "";
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Send(HttpMethod.Get, "/pxar/link/check?pinId=99&code=CODE")).StatusCode);

        // No PIN was started here: an approved PIN named in the URL must not be completed.
        _oauth.PollToken = "attacker-approved-token";
        var r = await Post("/pxar/link/check?pinId=99&code=CODE", ("pin", "99"), ("code", "CODE"));
        Assert.Equal(HttpStatusCode.Gone, r.StatusCode);
        Assert.Equal("", _config.PlexToken);
        Assert.Empty(_oauth.Polled);
    }

    [Fact]
    public async Task ACheckFromAReplacedSignInRequestSaysSoAndAsksPlexNothing()
    {
        _config.PlexToken = "";
        await Post("/pxar/link/start"); // the first tab: PIN 99
        _oauth.NextPinId = 100;
        await Post("/pxar/link/start"); // a second tab or admin replaces it
        _oauth.PollToken = "token-of-the-newer-request";

        var stale = await Post("/pxar/link/check", ("pin", "99"));

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var page = await Body(stale);
        Assert.Contains("This sign-in request was replaced by a newer one. Use the newest tab or start again.", page);
        Assert.Contains("<a href=\"/pxar/link/pending\">Open the newest request</a>", page);
        Assert.Contains("<form method=\"post\" action=\"/pxar/link/start\"><button type=\"submit\">Start over</button></form>", page);
        Assert.Equal("", _config.PlexToken);
        Assert.Empty(_oauth.Polled);

        var current = await Post("/pxar/link/check", ("pin", "100"));
        Assert.Equal("/pxar/link/servers", current.Headers.Location!.OriginalString);
        Assert.Equal("token-of-the-newer-request", _config.PlexToken);
        Assert.Equal([100L], _oauth.Polled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-99")]
    [InlineData("99 ")]
    public async Task ACheckThatDoesNotNameThePendingRequestCompletesNothing(string? pin)
    {
        _config.PlexToken = "";
        await Post("/pxar/link/start");
        _oauth.PollToken = "approved-token";

        // The id in the query string is never read: only the form's hidden field counts.
        var r = pin is null ? await Post("/pxar/link/check?pin=99") : await Post("/pxar/link/check?pin=99", ("pin", pin));

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("This sign-in request was replaced by a newer one.", await Body(r));
        Assert.Equal("", _config.PlexToken);
        Assert.Empty(_oauth.Polled);
    }

    [Fact]
    public async Task ACheckOfARequestThatWasAlreadyLinkedGoesOnToTheServers()
    {
        _config.PlexToken = "";
        await Post("/pxar/link/start");
        _oauth.PollToken = "NEW-TOKEN";
        await Post("/pxar/link/check", ("pin", "99"));

        var again = await Post("/pxar/link/check", ("pin", "99")); // the same form sent twice

        Assert.Equal(HttpStatusCode.SeeOther, again.StatusCode);
        Assert.Equal("/pxar/link/servers", again.Headers.Location!.OriginalString);
        Assert.Single(_oauth.Polled);
    }

    [Fact]
    public async Task ThePendingPageSaysHowLongIsLeft()
    {
        _config.PlexToken = "";
        _oauth.ExpiresIn = TimeSpan.FromMinutes(10);
        await Post("/pxar/link/start");
        Assert.Contains("Approve within 10 minutes.", await Get("/pxar/link/pending"));
        _time.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(10));
        Assert.Contains("Approve within 1 minute.", await Get("/pxar/link/pending"));

        _time.Advance(TimeSpan.FromMinutes(2));
        var expired = await Get("/pxar/link/pending");
        Assert.Contains("The sign-in request expired or was rejected. Start again.", expired);
        Assert.Contains("<button type=\"submit\" class=\"primary\">Link with Plex</button>", expired);
    }

    [Fact]
    public async Task ThePendingPageWithNothingPendingGoesOnWhenLinked()
    {
        var r = await Send(HttpMethod.Get, "/pxar/link/pending");
        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal("/pxar/link/servers", r.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task AnExpiredPinSaysStartAgainNotThatPlexIsUnreachable()
    {
        _config.PlexToken = "";
        await Post("/pxar/link/start");
        _oauth.PinGone = true;
        var r = await Post("/pxar/link/check", ("pin", "99"));
        Assert.Equal(HttpStatusCode.Gone, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("The sign-in request expired or was rejected. Start again.", page);
        Assert.Contains("<form method=\"post\" action=\"/pxar/link/start\"><button type=\"submit\" class=\"primary\">Link with Plex</button></form>", page);
        Assert.DoesNotContain("internet access", page);
        Assert.Equal("", _config.PlexToken);
    }

    [Fact]
    public async Task PlexTvNotAnsweringIsItsOwnMessageWithARetry()
    {
        _config.PlexToken = "";
        _oauth.Fail = true;
        var start = await Post("/pxar/link/start");
        Assert.Equal(HttpStatusCode.BadGateway, start.StatusCode);
        var page = await Body(start);
        Assert.Contains("plex.tv did not respond. Check that the Shoko server has internet access, then try again.", page);
        Assert.Contains("action=\"/pxar/link/start\"", page);
        Assert.DoesNotContain(FakePlexOAuth.SecretInFailures, page);
        Assert.Equal(Csp, start.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", start.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", start.Headers.GetValues("Cache-Control").Single());

        _oauth.Fail = false;
        await Post("/pxar/link/start");
        _oauth.Fail = true;
        var check = await Post("/pxar/link/check", ("pin", "99"));
        Assert.Equal(HttpStatusCode.BadGateway, check.StatusCode);
        Assert.Contains(
            "<form method=\"post\" action=\"/pxar/link/check\"><input type=\"hidden\" name=\"pin\" value=\"99\"><button type=\"submit\">Check again</button></form>",
            await Body(check));

        _config.PlexToken = PlexSecret;
        var servers = await Send(HttpMethod.Get, "/pxar/link/servers");
        Assert.Equal(HttpStatusCode.BadGateway, servers.StatusCode);
        Assert.Contains("plex.tv did not respond.", await Body(servers));
    }

    [Fact]
    public async Task AnUnreachablePlexServerPointsAtTheServerPicker()
    {
        _plex.Throw = new PlexException("Plex GET /library/sections failed: HttpRequestException");
        foreach (var r in new[] { await Send(HttpMethod.Get, "/pxar/link/sections"), await PostLibraries(("section", "4")) })
        {
            Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
            var page = await Body(r);
            Assert.Contains("Shoko could not reach your Plex server at http://plex:32400. Pick a different address.", page);
            Assert.Contains("<a href=\"/pxar/link/servers\">Choose a server</a>", page);
            Assert.DoesNotContain("plex.tv did not respond", page);
        }

        _plex.Throw = new PlexException("Plex GET /library/sections returned HTTP 401", kind: PlexFailureKind.TokenRejected);
        Assert.Contains("Plex rejected the stored token.", await Body(await Send(HttpMethod.Get, "/pxar/link/sections")));
    }

    [Fact]
    public async Task ARedirectingPlexUrlSaysSoAndPointsAtTheServerPicker()
    {
        _plex.Throw = new PlexException("Plex GET /library/sections returned HTTP 301", kind: PlexFailureKind.Redirect, statusCode: 301);
        var r = await Send(HttpMethod.Get, "/pxar/link/sections");
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("The Plex URL http://plex:32400 redirects to another address.", page);
        Assert.Contains("<a href=\"/pxar/link/servers\">Choose a server</a>", page);

        _probe.Throw = _plex.Throw;
        var refused = await Body(await Post("/pxar/link/server", ("uri", "http://plex:32400")));
        Assert.Contains("http://plex:32400 redirects to another address.", refused);
        Assert.Contains("The address was not saved.", refused);
    }

    [Fact]
    public async Task TheServerPickerMarksTheCurrentAddressAndCanBeCancelled()
    {
        _oauth.Servers =
        [
            new PlexServer("Home", [new PlexServerConnection("http://plex:32400", true), new PlexServerConnection("https://remote.example:443", false)]),
        ];
        var page = await Get("/pxar/link/servers");
        Assert.Contains("<td>http://plex:32400 <strong>(current)</strong></td>", page);
        Assert.Contains("<td>https://remote.example:443</td>", page);
        Assert.Contains("<th scope=\"col\">Action</th>", page);
        Assert.Contains("<a href=\"/pxar\">Cancel</a>", page);
        Assert.Contains("Use this address", page);
    }

    private const string UseThisAddress = "<button type=\"submit\" class=\"primary\">Use this address</button>";

    private static string ServerForm(string uri) =>
        $"<form method=\"post\" action=\"/pxar/link/server\"><input type=\"hidden\" name=\"uri\" value=\"{uri}\">{UseThisAddress}</form>";

    [Fact]
    public async Task TheServerPickerMarksPlainHttpAddressesAndOffersOnlyLocalOnes()
    {
        _oauth.Servers =
        [
            new PlexServer("Home",
            [
                new PlexServerConnection("http://plex:32400", true),
                new PlexServerConnection("http://203.0.113.7:32400", false),
                new PlexServerConnection("https://remote.example:443", false),
            ]),
        ];

        var page = await Get("/pxar/link/servers");

        Assert.Contains("<td>local network, <span class=\"warn\">not encrypted</span></td><td>" + ServerForm("http://plex:32400") + "</td>", page);
        Assert.Contains(
            "<td>remote, <span class=\"warn\">not encrypted</span></td>"
            + "<td>Not offered: the Plex token would be sent unencrypted outside the local network. "
            + "If this address is really wanted, type it into Plex URL in the Shoko settings.</td>",
            page);
        Assert.DoesNotContain(ServerForm("http://203.0.113.7:32400"), page);
        Assert.Contains("<td>remote</td><td>" + ServerForm("https://remote.example:443") + "</td>", page);
    }

    [Fact]
    public async Task APlainHttpAddressThatIsNotLocalIsRefusedWithoutBeingContacted()
    {
        _oauth.Servers = [new PlexServer("Home", [new PlexServerConnection("http://203.0.113.7:32400", false)])];

        var refused = await Post("/pxar/link/server", ("uri", "http://203.0.113.7:32400"));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var page = await Body(refused);
        Assert.Contains("is not encrypted and not on the local network", page);
        Assert.Contains("type it into Plex URL in the Shoko settings", page);
        Assert.Contains("href=\"/pxar/link/servers\"", page);
        Assert.Empty(_probe.Probed);
        Assert.Equal("http://plex:32400", _config.PlexUrl);
    }

    [Fact]
    public async Task AServerAddressIsTestedBeforeItIsSaved()
    {
        _config.PlexUrl = "http://old:32400";
        _probe.Throw = new PlexException("Plex GET /library/sections timed out");
        var refused = await Post("/pxar/link/server", ("uri", "http://plex:32400"));
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        var page = await Body(refused);
        Assert.Contains("Shoko could not reach http://plex:32400.", page);
        Assert.Contains("href=\"/pxar/link/servers\"", page);
        Assert.Equal("http://old:32400", _config.PlexUrl);
        Assert.Equal(["http://plex:32400"], _probe.Probed);

        _probe.Throw = null;
        Assert.Equal(HttpStatusCode.SeeOther, (await Post("/pxar/link/server", ("uri", "http://plex:32400"))).StatusCode);
        Assert.Equal("http://plex:32400", _config.PlexUrl);
    }

    [Fact]
    public async Task AnAddressPlexDidNotReturnIsRefusedWithoutBeingContacted()
    {
        var unknown = await Post("/pxar/link/server", ("uri", "http://evil:1"));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Empty(_probe.Probed);
        Assert.Equal("http://plex:32400", _config.PlexUrl);
    }

    [Fact]
    public async Task TheLibraryPickerSaysLibrariesAndGroupsItsCheckboxes()
    {
        _rules.PlexSections = [7];
        var page = await Get("/pxar/link/sections");
        Assert.Contains("<fieldset><legend>Libraries that hold anime</legend>", page);
        Assert.Contains("<input type=\"checkbox\" name=\"section\" value=\"7\" checked>", page);
        Assert.Contains("<button type=\"submit\" class=\"primary\">Save libraries</button>", page);
        Assert.Contains("<a href=\"/pxar\">Cancel</a>", page);
        Assert.DoesNotContain("sections", page.Replace("/pxar/link/sections", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);

        _plex.Sections = [];
        Assert.Contains("No libraries found on this server.", await Get("/pxar/link/sections"));
    }

    private const string ConfirmsFilms =
        "Saving also confirms the movie libraries you ticked: the next apply run writes their past plays. Do a dry run first if you haven't.";

    private static string Checkbox(int id, bool ticked) =>
        $"<input type=\"checkbox\" name=\"section\" value=\"{id}\"{(ticked ? " checked" : "")}>";

    private void OfferEveryType() => _plex.Sections =
    [
        new PlexSection(4, "Anime", "show"), new PlexSection(7, "Films", "movie"),
        new PlexSection(8, "Music", "artist"), new PlexSection(9, "Photos", "photo"),
    ];

    [Fact]
    public async Task ThePickerOffersTvAndMovieLibrariesOnly()
    {
        OfferEveryType();
        _rules.PlexSections = [4];

        var page = await Get("/pxar/link/sections");

        Assert.Contains(Checkbox(4, ticked: true), page);
        Assert.Contains(Checkbox(7, ticked: false), page);
        Assert.DoesNotContain("value=\"8\"", page);
        Assert.DoesNotContain("value=\"9\"", page);
        Assert.DoesNotContain("not supported", page);
        Assert.Contains("2 other libraries are not listed: only TV and movie libraries can be synced.", page);

        _plex.Sections = [.. _plex.Sections.Take(3)];
        Assert.Contains("1 other library is not listed: only TV and movie libraries can be synced.", await Get("/pxar/link/sections"));

        _plex.Sections = [.. _plex.Sections.Take(2)];
        Assert.DoesNotContain("not listed", await Get("/pxar/link/sections"));
    }

    [Fact]
    public async Task ASavedLibraryOfAnotherTypeStaysUntilItIsUnticked()
    {
        OfferEveryType();
        _rules.PlexSections = [4, 8];

        var page = await Get("/pxar/link/sections");
        Assert.Contains(
            $"{Checkbox(8, ticked: true)} Music <span class=\"note\">(artist, id 8)</span> <span class=\"warn\">not supported</span>", page);
        Assert.Contains("1 other library is not listed", page);

        var kept = await PostLibraries(("section", "4"), ("section", "8"));
        Assert.Equal(HttpStatusCode.SeeOther, kept.StatusCode);
        Assert.Equal([4, 8], _rules.PlexSections);

        var dropped = await PostLibraries(("section", "4"));
        Assert.Equal(HttpStatusCode.SeeOther, dropped.StatusCode);
        Assert.Equal([4], _rules.PlexSections);
        Assert.DoesNotContain("value=\"8\"", await Get("/pxar/link/sections"));
    }

    [Fact]
    public async Task AnUnsupportedLibraryThatIsNotSavedIsRefused()
    {
        OfferEveryType();
        _rules.PlexSections = [4];

        var r = await PostLibraries(("section", "4"), ("section", "8"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("Unknown library.", await Body(r));
        Assert.Equal([4], _rules.PlexSections);
        Assert.Empty(_rules.ConfirmedSections);
    }

    [Fact]
    public async Task SavingThePickerConfirmsTheLibraries()
    {
        OfferEveryType();
        _rules.PlexSections = [4];

        _settings.UpdateRulesThrow = Refused<ReconcileRules>("PlexSections");
        Assert.Equal(HttpStatusCode.BadRequest, (await PostLibraries(("section", "4"), ("section", "7"))).StatusCode);
        Assert.Equal([4], _rules.PlexSections);
        Assert.Empty(_rules.ConfirmedSections);

        _settings.UpdateRulesThrow = null;
        Assert.Equal(HttpStatusCode.SeeOther, (await PostLibraries(("section", "4"), ("section", "7"))).StatusCode);
        Assert.Equal([4, 7], _rules.PlexSections);
        Assert.Equal([4, 7], _rules.ConfirmedSections);
    }

    [Fact]
    public async Task ThePickerConfirmsForTheServerItAskedForTheLibraries()
    {
        OfferEveryType();
        _rules.ConfirmedServer = "http://old:32400";
        _settings.UpdateRulesThrow = Refused<ReconcileRules>("PlexSections");
        await PostLibraries(("section", "7"));
        Assert.Equal("http://old:32400", _rules.ConfirmedServer);

        // The address changes right before the save: the ids are not known to be the new server's.
        _settings.UpdateRulesThrow = null;
        _settings.OnUpdateRules = () => _config.PlexUrl = "http://other:32400";
        await PostLibraries(("section", "7"));
        Assert.Equal([7], _rules.ConfirmedSections);
        Assert.Equal("http://plex:32400", _rules.ConfirmedServer);
    }

    [Theory]
    [InlineData(7, "http://other:32400")]
    [InlineData(7, "http://PLEX:32400")] // compared exactly, like the confirmation
    [InlineData(99, "http://other:32400")] // an id the new server does not have: the changed address is still the reason
    public async Task AServerChangedWhileTheLibrariesAreCheckedIsRefusedAndSavesNothing(int id, string address)
    {
        OfferEveryType();
        _rules.PlexSections = [4];
        _plex.OnSections = () => _config.PlexUrl = address;

        var r = await PostLibraries(("section", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("This page was opened for another Plex server or an earlier version. Open the library list again.", page);
        Assert.Contains("<a href=\"/pxar/link/sections\">Back to the library list</a>", page);
        Assert.Equal([4], _rules.PlexSections);
        Assert.Empty(_rules.ConfirmedSections);
        Assert.Equal("", _rules.ConfirmedServer);
    }

    [Theory]
    [InlineData("http://old:32400")]
    [InlineData("http://PLEX:32400")] // compared exactly, like the confirmation
    [InlineData("")]
    [InlineData(null)]
    public async Task APickerPageOfAnotherServerIsRefusedAndSavesNothing(string? server)
    {
        OfferEveryType();
        _rules.PlexSections = [4];
        var asked = 0;
        _plex.OnSections = () => asked++;

        var r = server is null
            ? await Post("/pxar/link/sections", ("section", "7"))
            : await Post("/pxar/link/sections", ("server", server), ("section", "7"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("This page was opened for another Plex server or an earlier version. Open the library list again.", page);
        Assert.Contains("<a href=\"/pxar/link/sections\">Back to the library list</a>", page);
        Assert.Equal(0, asked);
        Assert.Equal([4], _rules.PlexSections);
        Assert.Empty(_rules.ConfirmedSections);
        Assert.Equal("", _rules.ConfirmedServer);
    }

    [Fact]
    public async Task ThePickerPageNamesTheServerItAsked()
    {
        const string Address = "http://plex:32400/\"<b>";
        _config.PlexUrl = Address;
        // The address changes while Plex is asked: the page still belongs to the one before.
        _plex.OnSections = () => _config.PlexUrl = "http://other:32400";

        var page = await Get("/pxar/link/sections");

        Assert.Contains($"<input type=\"hidden\" name=\"server\" value=\"{Markup.Encode(Address)}\">", page);
        Assert.DoesNotContain("<b>", page);
        Assert.DoesNotContain("http://other:32400", page);

        // Sent back as a browser would, it saves while the address is that one.
        _plex.OnSections = null;
        _config.PlexUrl = Address;
        var field = System.Text.RegularExpressions.Regex.Match(page, "name=\"server\" value=\"([^\"]*)\"").Groups[1].Value;
        var save = await Post("/pxar/link/sections", ("server", WebUtility.HtmlDecode(field)), ("section", "7"));
        Assert.Equal(HttpStatusCode.SeeOther, save.StatusCode);
        Assert.Equal([7], _rules.ConfirmedSections);
        Assert.Equal(Address, _rules.ConfirmedServer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherServerHoldsFilmsBackUntilThePickerIsSavedAgain(bool unlinkFirst)
    {
        _plex.Sections = _h.Plex.Sections = [new PlexSection(7, "Films", "movie")];
        _rules.PlexSections = [7];
        _h.Shoko.MyList.Add(RunnerHarness.Ml(1011, 111));
        _h.AddFile(11, 1011, 111, "/shoko/films/f1.mkv");
        _h.Plex.Items.Add(new PlexItem("film1", 7, new[] { "/plex/films/f1.mkv" }, 1, Start, "Film (1988)", IsFilm: true));
        Assert.Equal(HttpStatusCode.SeeOther, (await PostLibraries(("section", "7"))).StatusCode);

        if (unlinkFirst)
        {
            Assert.Equal(HttpStatusCode.SeeOther, (await Post("/pxar/link/unlink")).StatusCode);
            Assert.Equal("", _config.PlexUrl);
            _config.PlexToken = PlexSecret;
        }
        _config.PlexUrl = "http://other:32400";
        await _worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);

        Assert.Empty(_h.Shoko.Writes);
        Assert.Contains(LibraryNotesRow(Reasons.LibraryNotConfirmed), await Get("/pxar"));

        Assert.Equal(HttpStatusCode.SeeOther, (await PostLibraries(("section", "7"))).StatusCode);
        Assert.DoesNotContain("Library notes", await Get("/pxar"));
        await _worker.RunOneAsync(new TriggerRequest(null, true, RunSources.Poll), Ct);
        Assert.Equal(11, Assert.Single(_h.Shoko.Writes).FileId);
    }

    [Fact]
    public void TheNotConfirmedTextNamesBothCauses()
    {
        var text = PxarLabels.ForReason(Reasons.LibraryNotConfirmed)!.Description;
        Assert.Contains("before this plugin synced movies", text);
        Assert.Contains("the Plex URL has changed", text);
        Assert.Contains("An episode of a TV library with this reason", text);
    }

    [Fact]
    public async Task ThePickerSaysThatSavingStartsTheSyncOfFilms()
    {
        OfferEveryType();
        Assert.Contains(Markup.Encode(ConfirmsFilms), await Get("/pxar/link/sections"));

        _plex.Sections = [.. _plex.Sections.Where(s => s.Type != "movie")];
        Assert.DoesNotContain("Saving also confirms", await Get("/pxar/link/sections"));
    }

    [Fact]
    public async Task AServerWithoutTvOrMovieLibrariesSaysSo()
    {
        _plex.Sections = [new PlexSection(8, "Music", "artist")];
        _rules.PlexSections = [];

        var page = await Get("/pxar/link/sections");

        Assert.Contains("No TV or movie libraries found on this server.", page);
        Assert.DoesNotContain("<form", page);

        _plex.Sections = [];
        Assert.Contains("No libraries found on this server.", await Get("/pxar/link/sections"));
    }

    [Fact]
    public async Task SavingNoLibraryIsRefused()
    {
        _rules.PlexSections = [4];
        foreach (var r in new[] { await PostLibraries(("other", "x")), await PostLibraries(("section", "")) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            var page = await Body(r);
            Assert.Contains("Select at least one library.", page);
            Assert.Contains("href=\"/pxar/link/sections\"", page);
        }
        Assert.Equal([4], _rules.PlexSections);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("99")]
    public async Task SavingAnInvalidOrUnknownLibraryIsRefused(string id)
    {
        var r = await PostLibraries(("section", "4"), ("section", id));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal([4], _rules.PlexSections);
    }

    // ---- rules: path map and re-watch rule -------------------------------------------------------------------

    [Fact]
    public async Task Rules_ShowsCurrentPathMapAndPolicy()
    {
        _rules.PathMap = [new PathMapEntry("/plex/a", "/shoko/a"), new PathMapEntry("/plex/<b>", "/shoko/b")];
        _rules.R2bPolicy = R2bPolicy.Ignore;
        var page = await Get("/pxar");

        Assert.Contains("<h2 id=\"panel-rules\">Rules</h2>", page);
        Assert.Contains("<form method=\"post\" action=\"/pxar/rules\">", page);
        Assert.Contains("name=\"plex_prefix[0]\" value=\"/plex/a\"", page);
        Assert.Contains("name=\"shoko_prefix[0]\" value=\"/shoko/a\"", page);
        Assert.Contains("name=\"plex_prefix[1]\" value=\"/plex/&lt;b&gt;\"", page);
        // one empty row to add another entry
        Assert.Contains("name=\"plex_prefix[2]\" value=\"\"", page);
        Assert.Contains("name=\"shoko_prefix[2]\" value=\"\"", page);
        Assert.DoesNotContain("plex_prefix[3]", page);
        Assert.Contains("<option value=\"Ignore\" selected>", page);
        Assert.DoesNotContain("<option value=\"Record\" selected>", page);
        Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Rules_SavesRowsAndPolicy()
    {
        var r = await Post(
            "/pxar/rules",
            ("r2b", "Ignore"),
            ("plex_prefix[0]", "  /plex/a "), ("shoko_prefix[0]", " /shoko/a  "),
            ("plex_prefix[1]", "/plex/b"), ("shoko_prefix[1]", ""),
            ("plex_prefix[2]", ""), ("shoko_prefix[2]", "/shoko/only"));

        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal("/pxar?saved=rules", r.Headers.Location!.OriginalString);
        Assert.Equal(R2bPolicy.Ignore, _rules.R2bPolicy);
        Assert.Equal(
            [new PathMapEntry("/plex/a", "/shoko/a"), new PathMapEntry("/plex/b", ""), new PathMapEntry("", "/shoko/only")],
            _rules.PathMap);
        Assert.Contains("Rules saved.", await Get("/pxar?saved=rules"));
    }

    [Fact]
    public async Task Rules_DropsRowsWithBothPrefixesEmpty()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        var r = await Post(
            "/pxar/rules",
            ("r2b", "Record"),
            ("plex_prefix[0]", ""), ("shoko_prefix[0]", ""),
            ("plex_prefix[1]", "  "), ("shoko_prefix[1]", " "),
            ("plex_prefix[2]", "/p"), ("shoko_prefix[2]", "/s"));

        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal([new PathMapEntry("/p", "/s")], _rules.PathMap);

        var cleared = await Post("/pxar/rules", ("r2b", "Record"), ("plex_prefix[0]", ""), ("shoko_prefix[0]", ""));
        Assert.Equal(HttpStatusCode.SeeOther, cleared.StatusCode);
        Assert.Empty(_rules.PathMap);
    }

    [Fact]
    public async Task Rules_RejectsUnknownPolicy()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        _rules.R2bPolicy = R2bPolicy.Record;
        foreach (var bad in new[] { "Maybe", "1", "record", "" })
        {
            var r = await Post("/pxar/rules", ("r2b", bad), ("plex_prefix[0]", "/<typed>"), ("shoko_prefix[0]", "/there"));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            var page = await Body(r);
            Assert.Contains("Re-watch rule must be Record or Ignore.", page);
            Assert.Contains("name=\"plex_prefix[0]\" value=\"/&lt;typed&gt;\"", page);
            Assert.Contains("name=\"shoko_prefix[0]\" value=\"/there\"", page);
            Assert.Equal([new PathMapEntry("/old", "/older")], _rules.PathMap);
            Assert.Equal(R2bPolicy.Record, _rules.R2bPolicy);
        }
    }

    [Fact]
    public async Task Rules_RejectsTwoRowsWithTheSamePlexPrefix()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        var r = await Post(
            "/pxar/rules",
            ("r2b", "Ignore"),
            ("plex_prefix[0]", "/same"), ("shoko_prefix[0]", "/a"),
            ("plex_prefix[1]", " /same "), ("shoko_prefix[1]", "/b"),
            ("plex_prefix[2]", "/other"), ("shoko_prefix[2]", "/c"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("Each Plex prefix may appear only once.", page);
        // The form comes back as posted (trimmed), with the chosen rule, and an empty row after it.
        Assert.Contains("name=\"plex_prefix[0]\" value=\"/same\"", page);
        Assert.Contains("name=\"shoko_prefix[0]\" value=\"/a\"", page);
        Assert.Contains("name=\"plex_prefix[1]\" value=\"/same\"", page);
        Assert.Contains("name=\"shoko_prefix[1]\" value=\"/b\"", page);
        Assert.Contains("name=\"plex_prefix[2]\" value=\"/other\"", page);
        Assert.Contains("name=\"shoko_prefix[2]\" value=\"/c\"", page);
        Assert.Contains("name=\"plex_prefix[3]\" value=\"\"", page);
        Assert.Contains("<option value=\"Ignore\" selected>", page);
        Assert.DoesNotContain("<option value=\"Record\" selected>", page);
        Assert.Equal([new PathMapEntry("/old", "/older")], _rules.PathMap);
        Assert.Equal(R2bPolicy.Record, _rules.R2bPolicy);
    }

    [Fact]
    public async Task Rules_KeepsSeveralRowsWithOnlyOnePrefix()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        var r = await Post(
            "/pxar/rules",
            ("r2b", "Record"),
            ("plex_prefix[0]", ""), ("shoko_prefix[0]", "/a"),
            ("plex_prefix[1]", ""), ("shoko_prefix[1]", "/b"),
            ("plex_prefix[2]", "/p"), ("shoko_prefix[2]", ""),
            ("plex_prefix[3]", "/p"), ("shoko_prefix[3]", "/s"));

        // A run ignores a row with one prefix, so such rows never clash with each other or with a full row.
        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal(
            [new PathMapEntry("", "/a"), new PathMapEntry("", "/b"), new PathMapEntry("/p", ""), new PathMapEntry("/p", "/s")],
            _rules.PathMap);
    }

    [Fact]
    public async Task Rules_RejectsTwoRowsForTheRootPlexPrefix()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        var r = await Post(
            "/pxar/rules",
            ("r2b", "Record"),
            ("plex_prefix[0]", "/"), ("shoko_prefix[0]", "/a"),
            ("plex_prefix[1]", "//"), ("shoko_prefix[1]", "/b"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("Each Plex prefix may appear only once.", await Body(r));
        Assert.Equal([new PathMapEntry("/old", "/older")], _rules.PathMap);
    }

    [Fact]
    public async Task Rules_RejectsPrefixesThatDifferOnlyInSeparators()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        var r = await Post(
            "/pxar/rules",
            ("r2b", "Record"),
            ("plex_prefix[0]", "/plex/a"), ("shoko_prefix[0]", "/a"),
            ("plex_prefix[1]", "\\plex\\a\\"), ("shoko_prefix[1]", "/b"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("Each Plex prefix may appear only once.", await Body(r));
        Assert.Equal([new PathMapEntry("/old", "/older")], _rules.PathMap);
    }

    [Fact]
    public async Task Rules_ShowsAnErrorWhenTheSaveFails()
    {
        _settings.UpdateRulesThrow = new InvalidOperationException("disk is read-only");
        var r = await Post("/pxar/rules", ("r2b", "Ignore"), ("plex_prefix[0]", "/typed"), ("shoko_prefix[0]", "/there"));

        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("The rules could not be saved. See the Shoko log for details.", page);
        Assert.Contains("name=\"plex_prefix[0]\" value=\"/typed\"", page);
        Assert.Contains("<option value=\"Ignore\" selected>", page);
        Assert.DoesNotContain("disk is read-only", page);
    }

    [Fact]
    public async Task Rules_ShowsWhyShokoRefusedTheRules()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        _settings.UpdateRulesThrow = new ConfigurationValidationException(
            "save",
            TestConfigurationInfo.For<ReconcileRules>(Mock.Of<IConfigurationService>(), null),
            new Dictionary<string, IReadOnlyList<string>> { ["PathMap"] = ["bad row"] });

        var r = await Post("/pxar/rules", ("r2b", "Ignore"), ("plex_prefix[0]", "/typed"), ("shoko_prefix[0]", "/there"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("Shoko refused the rules: Unable to save configuration for &quot;ReconcileRules&quot; due to 1 validation errors occurring.", page);
        Assert.Contains("name=\"plex_prefix[0]\" value=\"/typed\"", page);
        Assert.Contains("<option value=\"Ignore\" selected>", page);
        Assert.Equal([new PathMapEntry("/old", "/older")], _rules.PathMap);
    }

    // With the stored settings unreadable, the answer to a failed save must not fail again on reading them.
    [Fact]
    public async Task Rules_AnswersAFailedSaveWhenTheSettingsCannotBeRead()
    {
        _settings.Throw = new InvalidOperationException("stored rules are corrupt");
        _settings.UpdateRulesThrow = new InvalidOperationException("stored rules are corrupt");

        var r = await Post("/pxar/rules", ("r2b", "Ignore"), ("plex_prefix[0]", "/typed"), ("shoko_prefix[0]", "/there"));

        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("The rules could not be saved. See the Shoko log for details.", page);
        Assert.Contains(ReconcileWorker.SettingsNotLoaded, page);
        Assert.Contains("name=\"plex_prefix[0]\" value=\"/typed\"", page);
        Assert.Contains("<option value=\"Ignore\" selected>", page);
        Assert.DoesNotContain("corrupt", page);
    }

    [Fact]
    public async Task Rules_AnswersARefusedFormWhenTheSettingsCannotBeRead()
    {
        _settings.Throw = new InvalidOperationException("stored rules are corrupt");

        var r = await Post("/pxar/rules", ("r2b", "Maybe"), ("plex_prefix[0]", "/typed"), ("shoko_prefix[0]", "/there"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("Re-watch rule must be Record or Ignore.", page);
        Assert.Contains("name=\"plex_prefix[0]\" value=\"/typed\"", page);
        Assert.DoesNotContain("corrupt", page);
    }

    // A reload would throw away what the admin typed and the reason it was refused.
    [Fact]
    public async Task Rules_ARefusedFormDoesNotReloadWhileARunIsActive()
    {
        _worker.Update(s => s with { RunStartedAt = Start, ActiveApply = true, ActiveSource = "web_ui" });
        Assert.Contains(Refresh, await Get("/pxar"));

        var r = await Post("/pxar/rules", ("r2b", "Maybe"), ("plex_prefix[0]", "/typed"), ("shoko_prefix[0]", "/there"));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var page = await Body(r);
        Assert.Contains("Re-watch rule must be Record or Ignore.", page);
        Assert.DoesNotContain("http-equiv", page);
        Assert.DoesNotContain("This page reloads every", page);
    }

    [Fact]
    public async Task Rules_PanelSaysThePageReloadsDuringRuns()
    {
        var page = await Get("/pxar");
        Assert.Contains("While a run is active or waiting, this page reloads every 10 seconds and changes not yet saved here are lost.", page);
    }

    [Fact]
    public async Task Rules_RefusesCrossOriginPost()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        var r = await Send(
            HttpMethod.Post, "/pxar/rules", origin: "http://evil.example",
            content: Form(("r2b", "Ignore"), ("plex_prefix[0]", "/x"), ("shoko_prefix[0]", "/y")));

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal([new PathMapEntry("/old", "/older")], _rules.PathMap);
        Assert.Equal(R2bPolicy.Record, _rules.R2bPolicy);
    }

    [Fact]
    public async Task Rules_RequiresAdmin()
    {
        _rules.PathMap = [new PathMapEntry("/old", "/older")];
        var form = () => Form(("r2b", "Ignore"), ("plex_prefix[0]", "/x"), ("shoko_prefix[0]", "/y"));
        var anonymous = await Send(HttpMethod.Post, "/pxar/rules", auth: null, origin: "http://localhost", content: form());
        var user = await Send(HttpMethod.Post, "/pxar/rules", auth: "apikey", origin: "http://localhost", content: form());

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
        Assert.Equal([new PathMapEntry("/old", "/older")], _rules.PathMap);
        Assert.Equal(R2bPolicy.Record, _rules.R2bPolicy);
    }

    [Fact]
    public async Task Rules_NeedsAFormBody()
    {
        var r = await Post("/pxar/rules");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task UnlinkAsksFirstRemovesTheServerAddressAndKeepsTheLibraries()
    {
        var confirm = await Get("/pxar/link/unlink");
        Assert.Contains("Remove the stored Plex token and server address? Library choices are kept.", confirm);
        Assert.Contains("<form method=\"post\" action=\"/pxar/link/unlink\"><button type=\"submit\" class=\"danger\">Remove the token</button></form>", confirm);
        Assert.Contains("<a href=\"/pxar\">Cancel</a>", confirm);
        Assert.Contains(
            "<p>The token is also signed out at plex.tv, so a copy of it stops working. A token typed in by hand, for example one "
            + "copied from a browser, is signed out as well: that browser has to sign in to Plex again.</p>",
            confirm);
        Assert.Equal(PlexSecret, _config.PlexToken);
        Assert.Empty(_oauth.SignOuts);

        var unlink = await Post("/pxar/link/unlink");
        Assert.Equal(HttpStatusCode.SeeOther, unlink.StatusCode);
        Assert.Equal("/pxar?unlinked=1", unlink.Headers.Location!.OriginalString);
        Assert.Equal("", _config.PlexToken);
        Assert.Equal("", _config.PlexUrl);
        Assert.Equal([4], _rules.PlexSections);
        Assert.Equal((PlexSecret, _config.PlexClientIdentifier), Assert.Single(_oauth.SignOuts));
    }

    // G-X1: the unlink stands when plex.tv cannot sign the token out, and the Status page says what is left to do.
    [Fact]
    public async Task AnUnlinkWhoseTokenCannotBeSignedOutStillUnlinksAndSaysSo()
    {
        _oauth.SignOutFail = true;

        var unlink = await Post("/pxar/link/unlink");

        Assert.Equal(HttpStatusCode.SeeOther, unlink.StatusCode);
        Assert.Equal("/pxar?unlinked=local", unlink.Headers.Location!.OriginalString);
        Assert.Equal(("", ""), (_config.PlexToken, _config.PlexUrl));
        Assert.Equal(PlexSecret, Assert.Single(_oauth.SignOuts).Token);
        var status = await Get(unlink.Headers.Location.OriginalString);
        Assert.Contains("could not be signed out at plex.tv", status);
        Assert.Contains("remove the &quot;Shoko Plex Reconciler&quot; device", status);
        Assert.DoesNotContain(PlexSecret, status);
        Assert.DoesNotContain(FakePlexOAuth.SecretInFailures, status);
        // The log names the failure by its type alone: the fake's failure text quotes the token.
        Assert.Contains(_logs.Lines, l => l.Contains("could not be signed out at plex.tv (PlexException)", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains(PlexSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains(FakePlexOAuth.SecretInFailures, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnlinkWithNoTokenStoredAsksPlexNothingAndSaysSo()
    {
        _config.PlexToken = "";

        var unlink = await Post("/pxar/link/unlink");

        Assert.Equal("/pxar?unlinked=none", unlink.Headers.Location!.OriginalString);
        Assert.Equal("", _config.PlexUrl);
        Assert.Empty(_oauth.SignOuts);
    }

    // G-X1: only an unlink signs a token out. A token a new link replaces is dropped without a plex.tv call, so
    // the link completes whatever plex.tv would have answered.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATokenReplacedByANewLinkIsNotSignedOutAndNeverShown(bool plexFails)
    {
        await Post("/pxar/link/start");
        _oauth.PollToken = "NEW-TOKEN";
        _oauth.SignOutFail = plexFails;

        var check = await Post("/pxar/link/check", (PxarUiEndpoints.PinField, "99"));

        Assert.Equal(HttpStatusCode.SeeOther, check.StatusCode);
        Assert.Equal("/pxar/link/servers", check.Headers.Location!.OriginalString);
        Assert.Equal("NEW-TOKEN", _config.PlexToken);
        Assert.Empty(_oauth.SignOuts);
        Assert.DoesNotContain(_logs.Lines, l => l.Contains(PlexSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains("NEW-TOKEN", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains("could not be signed out", StringComparison.Ordinal));
    }

    // ---- settings saves that fail ----------------------------------------------------------------------------

    private void FailEverySave(Exception failure)
    {
        _settings.UpdateThrow = failure;
        _settings.UpdateRulesThrow = failure;
    }

    private static ConfigurationValidationException Refused<T>(string field) =>
        new(
            "save",
            TestConfigurationInfo.For<T>(Mock.Of<IConfigurationService>(), null),
            new Dictionary<string, IReadOnlyList<string>> { [field] = ["not acceptable"] });

    [Theory]
    [InlineData("/pxar/link/server", "uri", "http://plex:32400", "Shoko could not save the Plex server address.")]
    [InlineData("/pxar/link/sections", "section", "7", "Shoko could not save the libraries.")]
    [InlineData("/pxar/link/unlink", "confirm", "1", "Shoko could not save the removal of the Plex link.")]
    public async Task ASettingsSaveThatFailsIsAnErrorPageAndChangesNothing(string url, string field, string value, string message)
    {
        _config.PlexUrl = "http://old:32400";
        _oauth.Servers = [new PlexServer("Home", [new PlexServerConnection("http://plex:32400", true)])];
        FailEverySave(new InvalidOperationException("disk is read-only"));

        var r = await Post(url, (field, value), ("server", _config.PlexUrl));

        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
        var page = await Body(r);
        Assert.Contains(message + " See the Shoko log for details.", page);
        Assert.Contains("<a href=\"/pxar\">", page);
        Assert.DoesNotContain("disk is read-only", page);
        Assert.DoesNotContain(PlexSecret, page);
        Assert.Equal((PlexSecret, "http://old:32400"), (_config.PlexToken, _config.PlexUrl));
        Assert.Equal([4], _rules.PlexSections);
        // Nothing changed here, so plex.tv is not asked to sign the token out.
        Assert.Empty(_oauth.SignOuts);
        // The log names the failure by its type alone: the text of a save failure may quote stored values.
        Assert.Contains(_logs.Lines, l => l.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains("disk is read-only", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains(PlexSecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASettingsSaveShokoRefusesShowsWhy()
    {
        _settings.UpdateThrow = Refused<PlexReconcilerConfig>("PlexUrl");
        _settings.UpdateRulesThrow = Refused<ReconcileRules>("PlexSections");

        var server = await Post("/pxar/link/server", ("uri", "http://plex:32400"));
        var libraries = await PostLibraries(("section", "7"));
        var unlink = await Post("/pxar/link/unlink");

        Assert.Equal(HttpStatusCode.BadRequest, server.StatusCode);
        Assert.Contains("Shoko refused the Plex server address: Unable to save configuration", await Body(server));
        Assert.Equal(HttpStatusCode.BadRequest, libraries.StatusCode);
        Assert.Contains("Shoko refused the libraries: Unable to save configuration", await Body(libraries));
        Assert.Equal(HttpStatusCode.BadRequest, unlink.StatusCode);
        Assert.Contains("Shoko refused the removal of the Plex link: Unable to save configuration", await Body(unlink));
        Assert.Equal(PlexSecret, _config.PlexToken);
    }

    [Fact]
    public async Task ALinkWhoseTokenCannotBeSavedIsAnErrorPageAndCanBeCheckedAgain()
    {
        _config.PlexToken = "";
        await Post("/pxar/link/start");
        _oauth.PollToken = "NEW-TOKEN";
        _settings.UpdateThrow = new InvalidOperationException("disk is read-only");

        var failed = await Post("/pxar/link/check", ("pin", "99"));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(Csp, failed.Headers.GetValues("Content-Security-Policy").Single());
        var page = await Body(failed);
        Assert.Contains("Shoko could not save the Plex token. See the Shoko log for details.", page);
        Assert.Contains("<form method=\"post\" action=\"/pxar/link/check\"><input type=\"hidden\" name=\"pin\" value=\"99\">", page);
        Assert.DoesNotContain("disk is read-only", page);
        Assert.DoesNotContain("NEW-TOKEN", page);
        Assert.Equal("", _config.PlexToken);
        Assert.DoesNotContain(_logs.Lines, l => l.Contains("NEW-TOKEN", StringComparison.Ordinal));

        _settings.UpdateThrow = null;
        var again = await Post("/pxar/link/check", ("pin", "99"));
        Assert.Equal("/pxar/link/servers", again.Headers.Location!.OriginalString);
        Assert.Equal("NEW-TOKEN", _config.PlexToken);
    }

    [Fact]
    public async Task NonFormPostToServerAndSectionsReturns400WithSecurityHeaders()
    {
        foreach (var url in new[] { "/pxar/link/server", "/pxar/link/sections" })
        {
            var r = await Post(url);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Contains("no-store", r.Headers.GetValues("Cache-Control").Single());
        }
    }

    [Theory]
    [InlineData("GET", "/pxar/link/servers")]
    [InlineData("GET", "/pxar/link/sections")]
    [InlineData("GET", "/pxar/link/unlink")]
    [InlineData("POST", "/pxar/link/server")]
    [InlineData("POST", "/pxar/link/sections")]
    public async Task ThePickersGoBackToStatusWhenNotLinked(string method, string url)
    {
        _config.PlexToken = "";
        var r = await Send(new HttpMethod(method), url, origin: "http://localhost", content: method == "POST" ? Form(("section", "4"), ("uri", "http://plex:32400")) : null);
        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        Assert.Equal("/pxar", r.Headers.Location!.OriginalString);
        Assert.Empty(_probe.Probed);
    }

    // ---- the JSON routes next to the pages -------------------------------------------------------------------

    [Fact]
    public async Task Phase3RoutesAreUnaffectedByUiGroup()
    {
        var health = await Send(HttpMethod.Get, "/pxar/healthz", auth: null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        Assert.False(health.Headers.Contains("Content-Security-Policy"));

        var trigger = await Send(HttpMethod.Post, $"/pxar/trigger?token={WebhookSecret}&rating_key=42", auth: null);
        Assert.Equal(HttpStatusCode.Accepted, trigger.StatusCode);
        Assert.False(trigger.Headers.Contains("Content-Security-Policy"));

        var form = new MultipartFormDataContent();
        form.Add(new StringContent("{\"event\":\"media.scrobble\",\"Metadata\":{\"ratingKey\":\"77\",\"librarySectionID\":4}}"), "payload");
        var hook = await Send(HttpMethod.Post, $"/pxar/webhook/plex?token={WebhookSecret}", auth: null, content: form);
        Assert.Equal(HttpStatusCode.Accepted, hook.StatusCode);
        Assert.False(hook.Headers.Contains("Content-Security-Policy"));

        var authStart = await Send(HttpMethod.Post, "/pxar/auth/plex/start", auth: "admin");
        Assert.Equal(HttpStatusCode.OK, authStart.StatusCode);
        Assert.False(authStart.Headers.Contains("Content-Security-Policy"));
    }
}
