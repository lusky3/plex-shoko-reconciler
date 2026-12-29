using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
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

/// <summary>The page that pairs Plex accounts with Shoko users, and what the Status page says about the pairs.</summary>
public sealed class UsersPageTests : IAsyncDisposable
{
    private const string Url = "/pxar/users";
    private const string PlexSecret = "PLEX-SECRET-TOKEN-123";
    private const string NewestRun = "20260102T000000Z-bbbbbb";
    private const string NotOffered =
        "Shoko's AniDB user and the user the Plex owner syncs with cannot be chosen, because another person's watches would then count as the owner's.";

    private const string OutOfDate = "The pairs were changed since this page was opened. Open the page again and repeat your changes.";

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
    private readonly Mock<IPlexClient> _plex = new(MockBehavior.Strict);
    private readonly List<PlexAccount> _accounts = [new(1, "alex"), new(20, "partner"), new(30, "kid")];
    private readonly HashSet<long> _played = [20, 30];
    private readonly List<long> _asked = [];
    private readonly FakeSettings _settings;
    private readonly ReconcileRules _rules;
    private readonly FakeShoko _shoko;
    private readonly ReconcileWorker _worker;
    private readonly ReportWriter _reports;
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    /// <summary>Runs when Plex is asked for its accounts.</summary>
    private Action? _onAccounts;

    public UsersPageTests()
    {
        _h.Config.PlexToken = PlexSecret;
        _h.Config.PlexUrl = "http://plex:32400";
        _rules = _h.Rules;
        _settings = new FakeSettings(_h.Config, _rules);
        _shoko = _h.Shoko;
        _shoko.OwnerId = 1;
        _shoko.Users.AddRange(
        [
            new ShokoUserInfo(1, "admin", false), new ShokoUserInfo(2, "anidb-sync", true),
            new ShokoUserInfo(3, "shoko-partner", false), new ShokoUserInfo(4, "shoko-kid", false),
        ]);
        _plex.Setup(p => p.GetAccountsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _onAccounts?.Invoke();
            return _accounts;
        });
        _plex.Setup(p => p.HasPlaysAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync((long id, CancellationToken _) =>
        {
            _asked.Add(id);
            return _played.Contains(id);
        });
        _worker = new ReconcileWorker(_h.Runner, _settings, NullLogger<ReconcileWorker>.Instance, _h.Plex);
        _reports = new ReportWriter(_h.ReportsPath);
        _app = PxarTestHost.Start(
            services =>
            {
                services.AddSingleton<ILoggerProvider>(_logs);
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton<IReconcileSettings>(_settings);
                services.AddSingleton(_plex.Object);
                services.AddSingleton<IShokoUserReader>(_shoko);
                services.AddSingleton(_worker);
                services.AddSingleton(_reports);
                services.AddSingleton<ReportReader>();
            },
            app => app.MapPxarUiEndpoints());
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, HttpContent? content = null, string origin = "http://localhost")
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Add(TestAuthHandler.Header, "admin");
        request.Headers.Add("Origin", origin);
        return _client.SendAsync(request, Ct);
    }

    private static FormUrlEncodedContent Form((string Name, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));

    private Task<HttpResponseMessage> Save(params (string Name, string Value)[] fields) => Send(HttpMethod.Post, Url, Form(fields));

    private async Task<string> Get(string url = Url)
    {
        var response = await Send(HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await Body(response);
    }

    private static Task<string> Body(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);

    private void Pair(params UserMapping[] pairs) => _rules.UserMappings = [.. pairs];

    /// <summary>The dropdown of one account, from its opening tag to its closing tag.</summary>
    private static string Dropdown(string page, long account) =>
        Assert.Single(Regex.Matches(page, $"<select name=\"user_{account}\".*?</select>", RegexOptions.Singleline)).Value;

    private static string[] Options(string dropdown) =>
        [.. Regex.Matches(dropdown, "<option value=\"([^\"]*)\"").Select(m => m.Groups[1].Value)];

    private static string SelectedOption(string dropdown) =>
        Assert.Single(Regex.Matches(dropdown, "<option value=\"[^\"]*\" selected>([^<]*)</option>")).Groups[1].Value;

    /// <summary>What a browser sends for the page as it is, with the given fields changed by the admin.</summary>
    private static (string Name, string Value)[] Submit(string page, params (string Name, string Value)[] changes)
    {
        var hidden = Regex.Matches(page, "<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")
            .Select(m => (Name: m.Groups[1].Value, Value: m.Groups[2].Value));
        var selects = Regex.Matches(page, "<select name=\"([^\"]*)\".*?</select>", RegexOptions.Singleline)
            .Select(m => (Name: m.Groups[1].Value, Value: Regex.Match(m.Value, "<option value=\"([^\"]*)\" selected>").Groups[1].Value));
        return [.. hidden.Concat(selects).Select(f => changes.FirstOrDefault(c => c.Name == f.Name) is { Name: not null } change ? change : f)];
    }

    private async Task AssertRefused(HttpResponseMessage response, string reason, params UserMapping[] stored)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var page = await Body(response);
        Assert.Contains(Markup.Encode(reason), page);
        Assert.Contains("<a href=\"/pxar/users\">Back to users</a>", page);
        Assert.Equal(stored, _rules.UserMappings);
    }

    private static async Task AssertSaved(HttpResponseMessage response)
    {
        Assert.True(HttpStatusCode.SeeOther == response.StatusCode, await Body(response));
        Assert.Equal("/pxar?saved=users", response.Headers.Location!.OriginalString);
    }

    // ---- listing -------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheOwnerComesFirstAndHasNoInput()
    {
        _accounts.Reverse();

        var page = await Get();

        Assert.Contains("<tbody><tr><td>alex <small>Plex owner</small></td><td>admin</td><td>both ways</td></tr>", page);
        Assert.DoesNotContain("user_1\"", page);
        Assert.DoesNotContain(1L, _asked);
    }

    [Fact]
    public async Task NamedAccountsWithPlaysAreOfferedAndEachIsAskedAboutOnce()
    {
        _accounts.Add(new PlexAccount(40, "idle"));

        var page = await Get();

        Assert.Equal("not synced", SelectedOption(Dropdown(page, 20)));
        Assert.Contains("aria-label=\"Shoko user for partner, id 20\"", Dropdown(page, 20));
        Assert.DoesNotContain("idle", page);
        Assert.DoesNotContain("user_40", page);
        Assert.Equal([20, 30, 40], _asked);
    }

    [Fact]
    public async Task APairedAccountIsShownWithoutAskingForItsPlays()
    {
        _played.Clear();
        Pair(new UserMapping(20, "partner", 3));

        var page = await Get();

        Assert.Equal("shoko-partner", SelectedOption(Dropdown(page, 20)));
        Assert.Contains("<td>Plex to Shoko</td>", page);
        Assert.DoesNotContain("user_30", page);
        Assert.Equal([30], _asked);
    }

    [Fact]
    public async Task AccountsWithoutANameAreCountedButNotShownOrAskedAbout()
    {
        _accounts.AddRange([new PlexAccount(31, ""), new PlexAccount(32, " ")]);

        var page = await Get();

        Assert.Contains("2 accounts without a name are not shown.", page);
        Assert.DoesNotContain("user_31", page);
        Assert.Equal([20, 30], _asked);

        // One that is paired is shown, by the name it was paired under or its id.
        Pair(new UserMapping(31, "", 3));
        var paired = await Get();
        Assert.Contains("1 account without a name is not shown.", paired);
        Assert.Contains("aria-label=\"Shoko user for Plex account 31\"", Dropdown(paired, 31));

        _accounts.RemoveAll(a => a.Id > 30);
        Assert.DoesNotContain("without a name", await Get());
    }

    [Fact]
    public async Task AnAccountIdThatCannotBePairedIsNotOffered()
    {
        _accounts.Add(new PlexAccount(0, "local"));

        Assert.DoesNotContain("user_0", await Get());
        Assert.DoesNotContain(0L, _asked);
    }

    [Fact]
    public async Task APairedAccountPlexNoLongerListsIsStillShown()
    {
        _accounts.RemoveAll(a => a.Id == 20);
        Pair(new UserMapping(20, "partner", 3));

        Assert.Equal("shoko-partner", SelectedOption(Dropdown(await Get(), 20)));
    }

    [Fact]
    public async Task TheOwnersAndTheAniDbUserAreNotOfferedAndThePageSaysWhy()
    {
        var page = await Get();

        Assert.Equal(["", "3", "4"], Options(Dropdown(page, 20)));
        Assert.Contains(NotOffered, page);
    }

    [Theory]
    [InlineData(9, "Shoko user 9 (not available)", "The Shoko user no longer exists.")]
    [InlineData(1, "admin (not available)", "The Shoko user is the one the Plex owner syncs with.")]
    [InlineData(2, "anidb-sync (not available)", "The Shoko user is Shoko's AniDB user.")]
    public async Task APairWhoseShokoUserCannotBeUsedShowsItAsNotAvailable(int user, string option, string reason)
    {
        Pair(new UserMapping(20, "partner", user));

        var page = await Get();

        Assert.Equal(option, SelectedOption(Dropdown(page, 20)));
        // The reason is in the dropdown's own cell, so a narrow screen shows it, and is read out with the dropdown.
        Assert.Contains(" aria-describedby=\"problem_20\"", Dropdown(page, 20));
        Assert.Contains($"</select><div id=\"problem_20\"><span class=\"warn\">left out</span> {Markup.Encode(reason)}</div></td><td>-</td>", page);
        Assert.DoesNotContain("aria-describedby", Dropdown(page, 30));
        Assert.DoesNotContain("not available", Dropdown(page, 30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePageOpensAndSavesWithoutAStoredListOrWithNullEntries(bool noList)
    {
        _rules.UserMappings = noList ? null! : [null!];

        Assert.Equal("not synced", SelectedOption(Dropdown(await Get(), 20)));
        Assert.Contains("<td>1 (the Plex owner)</td>", await Get("/pxar"));
        await AssertSaved(await Save(("user_20", "3")));
        Assert.Equal([new UserMapping(20, "partner", 3)], _rules.UserMappings);
    }

    [Fact]
    public async Task WithOnlyTheOwnerThereIsNoForm()
    {
        _accounts.RemoveAll(a => a.Id != 1);

        var page = await Get();

        Assert.Contains("alex", page);
        Assert.Contains("There is no other account to pair.", page);
        Assert.DoesNotContain("<form", page);
    }

    [Fact]
    public async Task WithoutAShokoUserToChooseThePageSaysSo()
    {
        const string text = "Shoko has no user to choose. Add one in Shoko first.";
        Assert.DoesNotContain(text, await Get());

        _shoko.Users.RemoveAll(u => u.Id > 2);
        Assert.Contains(text, await Get());
    }

    // ---- saving --------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASavedPairTakesItsNameFromPlexAndTheNoticeAsksForADryRun()
    {
        await AssertSaved(await Save(("user_20", "3"), ("user_30", ""), ("name_20", "forged")));

        Assert.Equal([new UserMapping(20, "partner", 3)], _rules.UserMappings);
        Assert.Contains(
            "<p class=\"notice\" role=\"status\">Users saved. The first apply run also saves the past plays of a newly paired account, so do a dry run first.</p>",
            await Get("/pxar?saved=users"));
    }

    [Fact]
    public async Task NotSyncedRemovesThePairAndTheOrderIsKeptWithNewPairsLast()
    {
        _shoko.Users.AddRange([new ShokoUserInfo(5, "five", false), new ShokoUserInfo(6, "six", false)]);
        _accounts.AddRange([new PlexAccount(40, "guest"), new PlexAccount(50, "friend")]);
        Pair(new UserMapping(50, "friend", 6), new UserMapping(30, "kid", 4), new UserMapping(20, "partner", 3));

        await AssertSaved(await Save(("user_20", "3"), ("user_30", ""), ("user_40", "4"), ("user_50", "5")));

        Assert.Equal(
            [new UserMapping(50, "friend", 5), new UserMapping(20, "partner", 3), new UserMapping(40, "guest", 4)],
            _rules.UserMappings);
    }

    [Fact]
    public async Task APairedAccountPlexDoesNotNameKeepsItsStoredName()
    {
        _accounts.RemoveAll(a => a.Id == 20);
        _accounts.Add(new PlexAccount(40, ""));
        Pair(new UserMapping(20, "partner", 3), new UserMapping(40, "guest", 4));

        await AssertSaved(await Save(("user_20", "4"), ("user_40", "3")));

        Assert.Equal([new UserMapping(20, "partner", 4), new UserMapping(40, "guest", 3)], _rules.UserMappings);
    }

    [Fact]
    public async Task APairTheFormDidNotContainIsKept()
    {
        Pair(new UserMapping(30, "kid", 4));

        await AssertSaved(await Save(("user_20", "3")));

        Assert.Equal([new UserMapping(30, "kid", 4), new UserMapping(20, "partner", 3)], _rules.UserMappings);
    }

    [Fact]
    public async Task APairSavedWhileTheFormWasOpenIsKept()
    {
        var open = await Get();
        var kid = new UserMapping(30, "kid", 4);
        Pair(kid);

        await AssertRefused(await Save(Submit(open, ("user_20", "3"))), OutOfDate, kid);
        Assert.Equal([4], _rules.PlexSections);
    }

    [Fact]
    public async Task AnOldTabThatLeavesAnAccountUnpairedDoesNotReportThatAsSaved()
    {
        var oldTab = await Get();
        await AssertSaved(await Save(Submit(await Get(), ("user_20", "3"))));

        await AssertRefused(await Save(Submit(oldTab)), OutOfDate, new UserMapping(20, "partner", 3));
    }

    [Theory]
    [InlineData("4")]
    [InlineData("")]
    public async Task AChoiceMadeOnAnOldPageIsRefusedWhenThePairChanged(string choice)
    {
        _shoko.Users.Add(new ShokoUserInfo(5, "five", false));
        Pair(new UserMapping(20, "partner", 3));
        var open = await Get();
        Pair(new UserMapping(20, "partner", 5));

        await AssertRefused(await Save(Submit(open, ("user_20", choice))), OutOfDate, new UserMapping(20, "partner", 5));
    }

    [Fact]
    public async Task AFormThatShowsAPairThatWasRemovedIsRefused()
    {
        Pair(new UserMapping(20, "partner", 3));
        var open = await Get();
        Pair();

        await AssertRefused(await Save(Submit(open)), OutOfDate);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("")]
    public async Task SendingTheSameFormTwiceIsSavedBothTimes(string choice)
    {
        Pair(new UserMapping(20, "partner", 3));
        var form = Submit(await Get(), ("user_20", choice));
        UserMapping[] expected = choice.Length == 0 ? [] : [new UserMapping(20, "partner", 4)];

        await AssertSaved(await Save(form));
        await AssertSaved(await Save(form));

        Assert.Equal(expected, _rules.UserMappings);
    }

    [Fact]
    public async Task ARepeatedFormIsRefusedWhenAnotherPairItShowedChanged()
    {
        var form = Submit(await Get(), ("user_20", "3"));
        await AssertSaved(await Save(form));
        UserMapping[] stored = [new(20, "partner", 3), new(30, "kid", 4)];
        Pair(stored);

        await AssertRefused(await Save(form), OutOfDate, stored);
    }

    [Fact]
    public async Task AShownPairWithoutAChoiceIsStillComparedWithTheStoredOne() =>
        await AssertRefused(await Save(("shown_30", "4"), ("user_20", "3")), OutOfDate);

    [Fact]
    public async Task RemovingAnAccountPlexNoLongerListsCanBeRepeated()
    {
        _accounts.RemoveAll(a => a.Id == 20);
        Pair(new UserMapping(20, "partner", 3), new UserMapping(30, "kid", 4));
        var form = Submit(await Get(), ("user_20", ""));

        await AssertSaved(await Save(form));
        await AssertSaved(await Save(form));

        Assert.Equal([new UserMapping(30, "kid", 4)], _rules.UserMappings);
    }

    [Fact]
    public async Task AnOpenFormIsComparedWithThePairsAtTheMomentOfSaving()
    {
        var open = await Get();
        var kid = new UserMapping(30, "kid", 4);
        _onAccounts = () => Pair(kid);

        await AssertRefused(await Save(Submit(open, ("user_20", "3"))), OutOfDate, kid);
    }

    [Fact]
    public async Task ASaveTakesOverTheNamesPlexGivesNow()
    {
        Pair(new UserMapping(20, "old name", 3), new UserMapping(30, "kid", 4), new UserMapping(40, "gone", 5));
        _shoko.Users.AddRange([new ShokoUserInfo(5, "five", false), new ShokoUserInfo(6, "six", false)]);
        _accounts[2] = new PlexAccount(30, " ");
        _accounts.Add(new PlexAccount(50, "friend"));

        // Accounts 20, 30 and 40 are not in the form at all.
        await AssertSaved(await Save(("user_50", "6")));
        Assert.Equal(
            [new UserMapping(20, "partner", 3), new UserMapping(30, "kid", 4), new UserMapping(40, "gone", 5), new UserMapping(50, "friend", 6)],
            _rules.UserMappings);

        _accounts[1] = new PlexAccount(20, "newer name");
        await AssertSaved(await Save(Submit(await Get())));
        Assert.Equal("newer name", _rules.UserMappings[0].PlexAccountName);
    }

    [Fact]
    public async Task ARefusalOverOneShokoUserNamesTheAccountsThatClash()
    {
        _accounts[1] = new PlexAccount(20, "<b>partner");
        _accounts.AddRange([new PlexAccount(31, ""), new PlexAccount(40, "guest")]);

        await AssertRefused(
            await Save(("user_20", "3"), ("user_30", "3"), ("user_31", "3"), ("user_40", "4")),
            "<b>partner (id 20), kid (id 30), Plex account 31: A Shoko user can be paired only once.");
    }

    [Fact]
    public async Task APairChangedFromTheOpenFormIsSavedOrRemoved()
    {
        Pair(new UserMapping(20, "partner", 3), new UserMapping(30, "kid", 4));

        await AssertSaved(await Save(Submit(await Get(), ("user_20", ""))));
        Assert.Equal([new UserMapping(30, "kid", 4)], _rules.UserMappings);

        await AssertSaved(await Save(Submit(await Get(), ("user_30", "3"))));
        Assert.Equal([new UserMapping(30, "kid", 3)], _rules.UserMappings);
    }

    [Fact]
    public async Task ThePairsAreCheckedAsTheyAreStoredAtTheMomentOfSaving()
    {
        // Another admin gives the same Shoko user away while this save waits for Plex.
        _onAccounts = () => Pair(new UserMapping(30, "kid", 3));

        await AssertRefused(await Save(("user_20", "3")), "kid (id 30), partner (id 20): A Shoko user can be paired only once.", new UserMapping(30, "kid", 3));
    }

    [Fact]
    public async Task TheShokoUsersAreCheckedAsTheyAreAtTheMomentOfSaving()
    {
        _onAccounts = () => _shoko.OwnerId = 3;

        await AssertRefused(await Save(("user_20", "3")), "partner: The Shoko user is the one the Plex owner syncs with.");
    }

    [Theory]
    [InlineData("user_1", "3", "Every paired Plex account id must be at least 2 (id 1 is the Plex owner).")]
    [InlineData("user_0", "", "Every paired Plex account id must be at least 2 (id 1 is the Plex owner).")]
    [InlineData("user_99", "3", "Plex does not list account 99 and it is not paired.")]
    [InlineData("user_20", "9", "partner: The Shoko user no longer exists.")]
    [InlineData("user_20", "1", "partner: The Shoko user is the one the Plex owner syncs with.")]
    [InlineData("user_20", "2", "partner: The Shoko user is Shoko's AniDB user.")]
    [InlineData("user_20", "4", "kid (id 30), partner (id 20): A Shoko user can be paired only once.")]
    [InlineData("user_20", "x", "The Shoko user of a Plex account must be a whole number.")]
    [InlineData("user_20", "-3", "The Shoko user of a Plex account must be a whole number.")]
    [InlineData("user_20", " ", "The Shoko user of a Plex account must be a whole number.")]
    [InlineData("user_20", "99999999999", "The Shoko user of a Plex account must be a whole number.")]
    [InlineData("user_", "3", "The form names a Plex account that is not a number.")]
    [InlineData("user_x", "3", "The form names a Plex account that is not a number.")]
    [InlineData("user_020", "3", "The form names a Plex account that is not a number.")]
    [InlineData("User_20", "3", "The form names a Plex account that is not a number.")]
    [InlineData("user_20[0]", "3", "The form names a Plex account that is not a number.")]
    [InlineData("user_99999999999999999999", "3", "The form names a Plex account that is not a number.")]
    [InlineData("other", "3", "The form names no Plex account.")]
    public async Task ARefusedFormShowsItsReasonAndChangesNothing(string field, string value, string reason)
    {
        var stored = new UserMapping(30, "kid", 4);
        Pair(stored);

        await AssertRefused(await Save((field, value)), reason, stored);
    }

    [Theory]
    [InlineData("user_20")]
    [InlineData("USER_20")]
    public async Task AFormThatNamesAnAccountTwiceIsRefused(string second)
    {
        var response = await Save(("user_20", "3"), (second, "4"));

        await AssertRefused(response, "A Plex account can be paired only once.");
    }

    [Fact]
    public async Task ABodyThatIsNoFormIsRefused()
    {
        var response = await Send(HttpMethod.Post, Url, new StringContent("{}"));

        await AssertRefused(response, "Form body required.");
    }

    [Fact]
    public async Task ASaveThatFailsIsAnErrorPageAndLogsNoName()
    {
        _settings.UpdateRulesThrow = new InvalidOperationException("partner cannot be written");

        var response = await Save(("user_20", "3"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var page = await Body(response);
        Assert.Contains("Shoko could not save the user pairs. See the Shoko log for details.", page);
        Assert.Contains("<a href=\"/pxar/users\">Back to users</a>", page);
        Assert.Contains(_logs.Lines, l => l.Contains("InvalidOperationException", StringComparison.Ordinal));
        AssertNothingPersonalWasLogged();
    }

    [Fact]
    public async Task ASaveShokoRefusesShowsWhy()
    {
        _settings.UpdateRulesThrow = new ConfigurationValidationException(
            "save",
            TestConfigurationInfo.For<ReconcileRules>(Mock.Of<IConfigurationService>(), null),
            new Dictionary<string, IReadOnlyList<string>> { ["UserMappings"] = ["not acceptable"] });

        await AssertRefused(await Save(("user_20", "3")), "Shoko refused the user pairs: Unable to save configuration");
    }

    private void AssertNothingPersonalWasLogged()
    {
        foreach (var secret in new[] { "partner", "kid", "alex", nameof(UserMapping) + " {", nameof(SyncUser) + " {", PlexSecret })
            Assert.DoesNotContain(_logs.Lines, l => l.Contains(secret, StringComparison.Ordinal));
    }

    // ---- when Plex or Shoko cannot be read -----------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutPlexTheSavedPairsAreShownWithoutAForm(bool accountsFail)
    {
        Pair(new UserMapping(20, "partner", 3), new UserMapping(30, "", 9));
        var failure = new PlexException("Plex GET failed: " + PlexSecret, null, PlexFailureKind.NoAnswer);
        if (accountsFail)
        {
            _plex.Setup(p => p.GetAccountsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        }
        else
        {
            _accounts.Add(new PlexAccount(40, "guest"));
            _plex.Setup(p => p.HasPlaysAsync(40, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        }

        var page = await Get();

        Assert.Contains("Plex could not be reached", page);
        Assert.Contains("<td>partner <small>id 20</small></td><td>shoko-partner</td><td>Plex to Shoko</td>", page);
        Assert.Contains("<td>Plex account 30</td><td>Shoko user 9<div><span class=\"warn\">left out</span> The Shoko user no longer exists.</div></td><td>-</td>", page);
        Assert.DoesNotContain("<form", page);
        Assert.DoesNotContain("guest", page);
        Assert.DoesNotContain(PlexSecret, page);
        AssertNothingPersonalWasLogged();
    }

    [Theory]
    [InlineData(PlexFailureKind.NoAnswer, "Plex server not reachable")]
    [InlineData(PlexFailureKind.TokenRejected, "Plex rejected the token")]
    [InlineData(PlexFailureKind.Redirect, "Plex URL redirects")]
    public async Task ASaveWithoutPlexAnswersWithThePlexFailureAndChangesNothing(PlexFailureKind kind, string title)
    {
        var stored = new UserMapping(20, "partner", 3);
        Pair(stored);
        _plex.Setup(p => p.GetAccountsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new PlexException("failed", null, kind));

        var response = await Save(("user_20", ""));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var page = await Body(response);
        Assert.Contains($"<h1>{title}</h1>", page);
        Assert.Contains("<a href=\"/pxar/users\">Back to users</a> <a href=\"/pxar\">Back to status</a>", page);
        Assert.Equal([stored], _rules.UserMappings);
    }

    [Theory]
    [InlineData(PlexFailureKind.NoAnswer)]
    [InlineData(PlexFailureKind.TokenRejected)]
    [InlineData(PlexFailureKind.Redirect)]
    public async Task APlexFailureOnTheLibraryPageDoesNotLinkToTheUsers(PlexFailureKind kind)
    {
        _plex.Setup(p => p.GetSectionsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new PlexException("failed", null, kind));

        var response = await Send(HttpMethod.Get, "/pxar/link/sections");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("/pxar/users", await Body(response));
    }

    [Fact]
    public async Task WithoutShokosUsersThePairsAreShownWithoutAFormAndASaveChangesNothing()
    {
        var stored = new UserMapping(20, "partner", 3);
        Pair(stored);
        _shoko.ThrowOnListUsers = new ShokoException("Shoko's users could not be listed (IOException)");

        var page = await Get();

        Assert.Contains("Shoko's users could not be read", page);
        Assert.Contains("<td>partner <small>id 20</small></td><td>Shoko user 3</td><td>Plex to Shoko</td>", page);
        Assert.DoesNotContain("<form", page);

        var response = await Save(("user_20", ""));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal([stored], _rules.UserMappings);
        AssertNothingPersonalWasLogged();
    }

    // ---- access and escaping -------------------------------------------------------------------------------

    [Fact]
    public async Task WithoutAServerTheUsersPageSaysToChooseOneFirst()
    {
        _h.Config.PlexUrl = "";

        var page = await Send(HttpMethod.Get, Url);
        var body = await Body(page);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("No Plex server is chosen yet. Choose one on the Status page, then come back here to pair users.", body);
        Assert.DoesNotContain("<form", body);
        _plex.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WithoutAPlexTokenThePageSaysToLinkPlexFirstAndASaveGoesBackToStatus()
    {
        _h.Config.PlexToken = "";

        var page = await Send(HttpMethod.Get, Url);
        var body = await Body(page);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<h1>Users</h1>", body);
        Assert.Contains("Plex is not linked yet. Link with Plex on the Status page, then come back here to pair users.", body);
        Assert.Contains("<a href=\"/pxar\">Back to status</a>", body);
        Assert.DoesNotContain("<form", body);

        var save = await Save(("user_20", "3"));
        Assert.Equal(HttpStatusCode.SeeOther, save.StatusCode);
        Assert.Equal("/pxar", save.Headers.Location!.OriginalString);
        Assert.Empty(_rules.UserMappings);
        Assert.DoesNotContain("href=\"/pxar/users\"", await Get("/pxar"));
    }

    [Fact]
    public async Task ACrossOriginSaveIsRefused()
    {
        var response = await Send(HttpMethod.Post, Url, Form([("user_20", "3")]), origin: "http://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_rules.UserMappings);
    }

    [Fact]
    public async Task NamesFromPlexAndShokoAreEncodedEverywhere()
    {
        const string account = "<script>";
        const string user = "\"><b>";
        _accounts[0] = new PlexAccount(1, account);
        _accounts[1] = new PlexAccount(20, account);
        _shoko.Users[0] = new ShokoUserInfo(1, user, false);
        _shoko.Users[2] = new ShokoUserInfo(3, user, false);
        Pair(new UserMapping(20, account, 3));
        _worker.Update(s => s with
        {
            LastRunAt = DateTimeOffset.UnixEpoch, LastStatus = WorkerStatus.Ok, LastRun = LeftOut(new SyncUser(20, account, 3)),
        });

        var pages = new List<string> { await Get(), await Get("/pxar"), await Body(await Save(("user_20", "9"))) };
        Assert.All(pages, page => Assert.Contains("&lt;script&gt;", page));
        Assert.Contains("&quot;&gt;&lt;b&gt;", pages[0]);
        _shoko.Users.RemoveAll(u => u.Id == 3);
        pages.Add(await Get());
        _plex.Setup(p => p.GetAccountsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new PlexException("failed"));
        pages.Add(await Get());

        Assert.All(pages, page =>
        {
            Assert.DoesNotContain("<script", page);
            Assert.DoesNotContain("<b>", page);
        });
        AssertNothingPersonalWasLogged();
        Assert.DoesNotContain(_logs.Lines, l => l.Contains(account, StringComparison.Ordinal));
    }

    // ---- status --------------------------------------------------------------------------------------------

    [Fact]
    public async Task SavedLibrariesAskToCheckThePairsOnlyWhenThereAreAny()
    {
        const string alone = "<p class=\"notice\" role=\"status\">Libraries saved.</p>";
        Assert.Contains(alone, await Get("/pxar?saved=libraries"));
        _rules.UserMappings = [null!];
        Assert.Contains(alone, await Get("/pxar?saved=libraries"));

        Pair(new UserMapping(20, "partner", 3));

        Assert.Contains(
            "<p class=\"notice\" role=\"status\">Libraries saved. If you chose another server, check the user pairs: another server may use different account ids.</p>",
            await Get("/pxar?saved=libraries"));
        Assert.DoesNotContain("user pairs", await Get("/pxar?saved=rules"));
    }

    private static RunResult LeftOut(params SyncUser[] users) =>
        new(NewestRun, new Dictionary<string, int>(), "unused", SnapshotState.Ok)
        {
            LeftOutUsers = [.. users.Select(u => new LeftOutUser(u, Reasons.UserReadFailed, "PlexException"))],
        };

    [Fact]
    public async Task StatusSaysHowManyUsersAreSyncedAndLinksToThePage()
    {
        var alone = await Get("/pxar");
        Assert.Contains("<th scope=\"row\">Synced users</th><td>1 (the Plex owner)</td>", alone);
        Assert.Contains("<a href=\"/pxar/users\">Pair users</a>", alone);
        Assert.DoesNotContain("Left out of the last run", alone);

        Pair(new UserMapping(20, "partner", 3));
        Assert.Contains("<td>2 (the Plex owner and 1 other)</td>", await Get("/pxar"));

        Pair(new UserMapping(20, "partner", 3), new UserMapping(30, "kid", 4));
        Assert.Contains("<td>3 (the Plex owner and 2 others)</td>", await Get("/pxar"));
    }

    [Fact]
    public async Task StatusNamesThePairsTheLastRunLeftOut()
    {
        _worker.Update(s => s with
        {
            LastRunAt = DateTimeOffset.UnixEpoch, LastStatus = WorkerStatus.Ok,
            LastRun = LeftOut(new SyncUser(20, "partner", 3), new SyncUser(31, "", 4)),
        });

        Assert.Contains(
            "<th scope=\"row\">Left out of the last run</th><td>partner: User left out of this run <small>user_read_failed</small>"
            + "<br>Plex account 31: User left out of this run <small>user_read_failed</small></td>",
            await Get("/pxar"));
    }

    [Fact]
    public async Task AfterARestartTheLeftOutPairsComeFromTheNewestReport()
    {
        static Outcome Row(string name, long account, string reason) => new(
            new ReconcileAction(ActionKind.Report, Rule.R4, null, null, null, EquatableArray<int>.Empty, null, reason, User: new SyncUser(account, name, 3)),
            Status.Reported,
            "detail");
        _reports.Publish(new RunMeta("20260101T000000Z-aaaaaa", "apply", true, "ok"), [Row("neighbour", 50, Reasons.UserReadFailed)]);
        _reports.Publish(
            new RunMeta(NewestRun, "apply", true, "ok"),
            [Row("partner", 20, Reasons.UserMappingInvalid), Row("kid", 30, Reasons.UserReadFailed), Row("guest", 40, Reasons.NoShokoMatch)]);

        var page = await Get("/pxar");

        Assert.Contains("partner: User pair not valid <small>user_mapping_invalid</small>", page);
        Assert.Contains("kid: User left out of this run <small>user_read_failed</small>", page);
        Assert.DoesNotContain("guest", page);
        Assert.DoesNotContain("neighbour", page);
    }
}
