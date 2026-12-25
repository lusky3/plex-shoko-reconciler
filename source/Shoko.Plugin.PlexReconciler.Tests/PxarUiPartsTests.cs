using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Web;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>The small types behind the admin pages, without a host.</summary>
public sealed class PxarUiPartsTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<string> Names { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- the copy script -------------------------------------------------------------------------------------

    // The script text comes from a source file, whose line endings depend on how it was checked out. A browser
    // hashes the bytes it is served, so the text that is hashed for the policy has to be the text in the page.
    [Theory]
    [InlineData("a\r\nb\r\n", "a\nb\n")]
    [InlineData("a\rb\r\rc", "a\nb\n\nc")]
    [InlineData("a\nb\n", "a\nb\n")]
    [InlineData("a\r\n\nb\n\r\n", "a\n\nb\n\n")]
    public void ScriptTextIsNormalisedToLfWhateverLineEndingsTheSourceFileHas(string checkedOut, string expected) =>
        Assert.Equal(expected, PxarHtmlRenderer.LfOnly(checkedOut));

    [Fact]
    public void TheCopyScriptIsLfOnlyAndItsPolicySourceIsTheHashOfThatText()
    {
        var script = PxarHtmlRenderer.CopyScript;

        Assert.DoesNotContain('\r', script);
        Assert.Contains('\n', script);
        Assert.Equal(PxarHtmlRenderer.LfOnly(script), script);
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        Assert.Equal($"'sha256-{hash}'", PxarHtmlRenderer.CopyScriptSource);
        Assert.EndsWith("; script-src " + PxarHtmlRenderer.CopyScriptSource, PxarUiEndpoints.TokenAnswerContentSecurityPolicy);
    }

    // ---- Markup --------------------------------------------------------------------------------------------

    [Fact]
    public void AStringBecomesMarkupOnlyByBeingEncoded()
    {
        Markup fromString = "<b>&\"'";
        Assert.Equal("&lt;b&gt;&amp;&quot;&#39;", fromString.Html);
        Assert.Equal("&lt;b&gt;", Markup.Text("<b>").Html);
        Assert.Equal("<b>", Markup.Trusted("<b>").Html);
        Assert.Equal("", default(Markup).Html);
        Assert.Equal("", ((Markup)(string?)null).Html);
    }

    [Fact]
    public void JoiningMarkupEncodesThePlainTextSide()
    {
        var joined = Markup.Trusted("<a>") + "<x>" + Markup.Text(5);
        Assert.Equal("<a>&lt;x&gt;5", joined.Html);
        Assert.Equal(joined.Html, joined.ToString());
    }

    [Fact]
    public void NumbersAreFormattedWithTheInvariantCulture() => Assert.Equal("1.5", Markup.Encode(1.5));

    // ---- time and run ids ----------------------------------------------------------------------------------

    [Fact]
    public void TimesAreShortInTextAndExactInTheAttribute()
    {
        var value = new DateTimeOffset(2026, 12, 7, 20, 4, 11, 123, TimeSpan.FromHours(2)).AddTicks(4560);
        Assert.Equal(
            "<time datetime=\"2026-12-07T18:04:11.123456+00:00\">2026-12-07 18:04 UTC</time>",
            PxarHtmlRenderer.Time(value).Html);
    }

    [Theory]
    [InlineData("20261207T180411Z-ab12cd", "2026-12-07T18:04:11+00:00")]
    [InlineData("20261399T180411Z-ab12cd", null)]
    [InlineData("not-a-run", null)]
    public void TheStartOfARunIsReadFromItsId(string runId, string? expected) =>
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), PxarHtmlRenderer.RunStarted(runId));

    // ---- failures ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null, ProblemKind.None)]
    [InlineData("ok", null, ProblemKind.None)]
    [InlineData("not_configured", "Not configured: missing Plex token", ProblemKind.NotConfigured)]
    [InlineData("snapshot_unavailable", "MyList unavailable", ProblemKind.SnapshotUnavailable)]
    [InlineData("failed", "1 write(s) failed", ProblemKind.FailedWrites)]
    [InlineData("ledger_unreadable", "Ledger row 1 cannot be read", ProblemKind.LedgerUnreadable)]
    [InlineData("no_library_read", "None of the selected Plex libraries could be read", ProblemKind.NoLibraryRead)]
    [InlineData("error:PlexException", "any text", ProblemKind.PlexError)]
    [InlineData("error:LedgerUnavailableException", "the ledger is unavailable: locked (SQLite error 5)", ProblemKind.LedgerUnavailable)]
    [InlineData("error:InvalidOperationException", "InvalidOperationException", ProblemKind.Unexpected)]
    public void TheLastStatusIsSortedIntoAProblemThePageCanExplain(string? status, string? error, ProblemKind expected) =>
        Assert.Equal(expected, RunProblem.From(status, error).Kind);

    [Fact]
    public void AChangedPlexServerIsAProblemOfTheRunNotOfPlex()
    {
        var problem = RunProblem.From("error:PlexException", "any text", PlexFailureKind.ServerChanged);

        Assert.Equal(new RunProblem(ProblemKind.PlexServerChanged, "any text"), problem);
        Assert.False(problem.IsPlex);
    }

    // The kind comes from the exception, never from its text: the text below would read as a timeout.
    [Theory]
    [InlineData(PlexFailureKind.TokenRejected, ProblemKind.PlexTokenRejected)]
    [InlineData(PlexFailureKind.NoAnswer, ProblemKind.PlexUnreachable)]
    [InlineData(PlexFailureKind.Redirect, ProblemKind.PlexRedirect)]
    [InlineData(PlexFailureKind.Other, ProblemKind.PlexError)]
    [InlineData(null, ProblemKind.PlexError)]
    public void APlexFailureIsSortedByItsKindNotItsText(PlexFailureKind? kind, ProblemKind expected)
    {
        var problem = RunProblem.From("error:PlexException", "Plex GET /x returned HTTP 401 timed out", kind);
        Assert.Equal(expected, problem.Kind);
        Assert.True(problem.IsPlex);
    }

    [Fact]
    public void AnUnexpectedFailureWithoutTextShowsItsStatus() =>
        Assert.Equal("error:Boom", RunProblem.From("error:Boom", null).Detail);

    [Fact]
    public void AMappedUsersLedgerKindReadsLikeAnyWatchSetInShoko() =>
        Assert.Equal("Set watched in Shoko", PxarLabels.ForKind("set_user_file_watched"));

    // ---- labels --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("deferred_not_played_yet")]
    [InlineData("recheck_gave_up")]
    public void TheRecheckReasonsHaveAPlainLabelWithoutEmDashes(string reason)
    {
        var label = PxarLabels.ForReason(reason);
        Assert.NotNull(label);
        Assert.False(string.IsNullOrWhiteSpace(label.Name));
        Assert.False(string.IsNullOrWhiteSpace(label.Description));
        Assert.DoesNotContain('\u2014', label.Name + label.Description);
    }

    [Fact]
    public void EveryStatusAndPlannerReasonHasALabel()
    {
        foreach (var status in Enum.GetValues<Domain.Status>().Where(s => s != Domain.Status.Pending))
            Assert.NotNull(PxarLabels.ForStatus(Domain.Wire.Value(status)));
        var reasons = typeof(Domain.Reasons).GetFields().Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.NotEmpty(reasons);
        foreach (var reason in reasons)
            Assert.False(string.IsNullOrWhiteSpace(PxarLabels.ForReason(reason)?.Description), reason);
    }

    [Fact]
    public void TheLabelsThatPointAtASettingNameIt()
    {
        Assert.Contains("Path map", PxarLabels.ForReason(Domain.Reasons.NoShokoMatch)!.Description);
        Assert.Contains("Max writes per run", PxarLabels.ForStatus("capped")!.Description);
        Assert.Equal("Needs your attention. Nothing was changed.", PxarLabels.ForStatus("reported")!.Description);
    }

    [Theory]
    [InlineData("position_not_saved", "Plex accepted the request but still shows the old position, for this item or for two others before it. The next run tries again.")]
    [InlineData("position_plex_unknown", "Plex did not answer what is being played or where the item is, so this position was not copied. The next run tries again.")]
    public void ThePositionLabelsCoverTheItemsLeftOutAfterAFailure(string reason, string description) =>
        Assert.Equal(description, PxarLabels.ForReason(reason)!.Description);

    [Fact]
    public void TheStaleMyListLabelIsAboutThePlexOwner() =>
        Assert.Equal(
            "The Plex owner's watch date is held back until the MyList is available. Run 'Sync MyList' in Shoko.",
            PxarLabels.ForReason(Domain.Reasons.StaleSnapshot)!.Description);

    [Fact]
    public void ThePartlyHeldMultiEpisodeFileLabelSaysNothingWasWrittenAndAFreshReadSettlesIt()
    {
        var label = PxarLabels.ForReason("snapshot_incomplete_multi_episode");
        Assert.NotNull(label);
        Assert.Equal("Snapshot incomplete", label.Name);
        Assert.Equal(
            "AniDB's list is missing an episode of a multi-episode file, so nothing is written for it. "
            + "The next fresh read of the AniDB list should settle it. "
            + "If it stays after a fresh read, AniDB and Shoko disagree about the file's episodes.",
            label.Description);
    }

    [Fact]
    public void UnknownWireValuesAreShownAsTheyAre()
    {
        Assert.Null(PxarLabels.ForStatus("new_status"));
        Assert.Null(PxarLabels.ForReason("new_reason"));
        Assert.Equal("new_key", PxarLabels.ForCount("new_key"));
        Assert.Equal("new_kind", PxarLabels.ForKind("new_kind"));
        Assert.Equal("new_source", PxarLabels.ForSource("new_source"));
        Assert.Equal("Dry run", PxarLabels.ForMode("plan"));
        Assert.Equal("Apply", PxarLabels.ForMode("apply"));
    }

    [Fact]
    public void NoLabelUsesAnEmDash()
    {
        var texts = PxarLabels.Statuses.SelectMany(s => new[] { s.Label.Name, s.Label.Description })
            .Concat(PxarLabels.Rules.Select(r => r.Description))
            .Concat(typeof(Domain.Reasons).GetFields().Select(f => PxarLabels.ForReason((string)f.GetRawConstantValue()!)!.Description));
        Assert.DoesNotContain(texts, t => t.Contains('—'));
    }

    // ---- notices and the library form ----------------------------------------------------------------------

    [Fact]
    public void ANoticeIsOnlyEverOneOfTheFixedSentences()
    {
        static string? For(string key, string value) =>
            PxarUiEndpoints.Notice(new QueryCollection(new Dictionary<string, StringValues> { [key] = value }));

        Assert.Equal("Dry run queued.", For("queued", "dry"));
        Assert.StartsWith("Users saved.", For("saved", "users"));
        Assert.Null(For("queued", "DRY"));
        Assert.Null(For("queued", "<script>"));
        Assert.Null(For("unlinked", "true"));
        Assert.Null(For("other", "dry"));
    }

    [Fact]
    public void TheLibraryFormGivesSortedDistinctIdsOrAReason()
    {
        static (IReadOnlyList<int>? Ids, string? Error) Parse(params string[] values) =>
            PxarUiEndpoints.ParseLibraryIds(new FormCollection(new Dictionary<string, StringValues> { ["section"] = values }));

        Assert.Equal([2, 4, 7], Parse("7", "4", "2", "4").Ids);
        Assert.Equal("Select at least one library.", Parse().Error);
        Assert.Equal("Select at least one library.", Parse("").Error);
        Assert.Equal("Library ids must be whole numbers of at least 1.", Parse("4", "0").Error);
        Assert.Equal("Library ids must be whole numbers of at least 1.", Parse("4", " 5").Error);
        Assert.Null(Parse("4", "x").Ids);
    }

    // ---- the server probe ----------------------------------------------------------------------------------

    private static PlexServerProbe Probe(StubHandler handler, out SingleClientFactory factory)
    {
        var config = new PlexReconcilerConfig { PlexUrl = "http://saved:32400", PlexToken = "stored-token", PlexClientIdentifier = "cid" };
        factory = new SingleClientFactory(handler);
        return new PlexServerProbe(factory, new FakeSettings(config));
    }

    [Fact]
    public async Task TheProbeAsksTheCandidateAddressWithTheStoredToken()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"MediaContainer":{"Directory":[]}}""", Encoding.UTF8, "application/json"),
        });

        await Probe(handler, out var factory).ProbeAsync("http://candidate:32400", Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("candidate", request.RequestUri!.Host);
        Assert.Equal("/library/sections", request.RequestUri.AbsolutePath);
        Assert.Equal("stored-token", request.Headers.GetValues("X-Plex-Token").Single());
        Assert.Equal([PlexClient.HttpClientName], factory.Names);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task TheProbeFailsWhenTheServerDoesNotAccept(HttpStatusCode status)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status));
        await Assert.ThrowsAsync<PlexException>(() => Probe(handler, out _).ProbeAsync("http://candidate:32400", Ct));
    }

    [Fact]
    public async Task TheProbeFailsWhenNothingAnswers()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("connection refused"));
        var ex = await Assert.ThrowsAsync<PlexException>(() => Probe(handler, out _).ProbeAsync("http://candidate:32400", Ct));
        Assert.Equal(PlexFailureKind.NoAnswer, ex.Kind);
    }

    [Fact]
    public void TheMissingSettingNamesAreTheOnesTheWorkerReports()
    {
        var missing = ReconcileWorker.MissingSettings(
            new PlexReconcilerConfig { PlexToken = "", PlexUrl = "" }, new ReconcileRules { PlexSections = [] });
        Assert.Equal(
            [ReconcileWorker.MissingPlexToken, ReconcileWorker.MissingPlexUrl, ReconcileWorker.MissingPlexLibraries],
            missing);
    }
}
