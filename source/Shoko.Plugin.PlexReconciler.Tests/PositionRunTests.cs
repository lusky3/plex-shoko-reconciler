using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;
using static Shoko.Plugin.PlexReconciler.Tests.RunnerHarness;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>Resume positions in whole runs (specs/resume-position.md). Every item is 24 minutes long.</summary>
public sealed class PositionRunTests : IDisposable
{
    private const string Server = "http://plex:32400";
    private const long Minute = 60_000;

    /// <summary>What the stored positions belong to, unless a test changes the server or the owner's user.</summary>
    private static readonly PositionScope Scope = new(Server, 1);

    private readonly RunnerHarness _h = new();

    public PositionRunTests()
    {
        _h.Config.SyncResumePositions = true;
        _h.Config.PlexUrl = Server;
        _h.Config.PlexToken = "secret-token";
    }

    public void Dispose() => _h.Dispose();

    private FakePositions Positions => _h.Positions;

    /// <summary>Item <c>rk{n}</c> with Shoko file n. A position of 0 minutes is none; the times are hours before now.</summary>
    private void Add(int n, double plex, double shoko, double? viewed = null, double? updated = null)
    {
        _h.Shoko.MyList.Add(Ml(1000 + n, 50 + n));
        _h.AddFile(n, 1000 + n, 50 + n, $"/shoko/a/e{n}.mkv");
        _h.Plex.Items.Add(new PlexItem(
            $"rk{n}", 4, new[] { $"/plex/a/e{n}.mkv" }, 0, HoursAgo(viewed), $"Secret title {n}", ViewOffsetMs: Ms(plex), DurationMs: 24 * Minute));
        if (shoko > 0 || updated is not null)
            Positions.Shoko[n] = new ShokoPosition(Ms(shoko), HoursAgo(updated), false, false);
    }

    /// <summary>A read Plex gave no answer to, as a server that hangs fails.</summary>
    private static PlexException NoAnswer() => new("item failed", kind: PlexFailureKind.NoAnswer);

    private static DateTimeOffset? HoursAgo(double? hours) => hours is { } h ? Now.AddHours(-h) : null;

    private static long Ms(double minutes) => (long)(minutes * Minute);

    /// <summary>The item is played further, or from the start, in Plex.</summary>
    private void MovePlex(int n, double minutes)
    {
        _h.Clock.Now += TimeSpan.FromMinutes(10);
        Change(n, item => item with { ViewOffsetMs = Ms(minutes), LastViewedAt = _h.Clock.Now });
    }

    private void MoveShoko(int n, double minutes)
    {
        _h.Clock.Now += TimeSpan.FromMinutes(10);
        Positions.Shoko[n] = new ShokoPosition(Ms(minutes), _h.Clock.Now, false, false);
    }

    private void Change(int n, Func<PlexItem, PlexItem> change)
    {
        var index = _h.Plex.Items.FindIndex(item => item.RatingKey == $"rk{n}");
        _h.Plex.Items[index] = change(_h.Plex.Items[index]);
    }

    /// <summary>Does something once, right before both sides are read again.</summary>
    private void BeforeTheWrite(Action change) => Positions.OnGetItem = () =>
    {
        Positions.OnGetItem = null;
        change();
    };

    /// <summary>What a run hands to the position sync, with the changes the plugin saw in Shoko.</summary>
    private async Task<List<Outcome>> Sync(DateTimeOffset? shokoChanged = null, int budget = 500, CancellationToken? stop = null)
    {
        foreach (var (file, position) in shokoChanged is null ? [] : Positions.Shoko)
        {
            _h.Seen.Observe(1, file, position.PositionMs + Ms(10), Now.AddDays(-1), own: false);
            _h.Seen.Observe(1, file, position.PositionMs, shokoChanged!.Value, own: false);
        }
        var outcomes = new List<Outcome>();
        await _h.PositionSync.RunAsync(
            new PositionRun(
                [.. _h.Plex.Items],
                new HashSet<string>(),
                new HashSet<string>(),
                new PathMatcher(_h.Shoko.Files.Values, _h.Rules.PathMap),
                new PlexListing(ListingSource.Of(Server, _h.Rules), _h.Plex.Items),
                Apply: true,
                budget,
                () => _h.Config.PlexUrl != Server,
                _ => false),
            outcomes,
            stop ?? TestContext.Current.CancellationToken);
        return outcomes;
    }

    private static List<(string Key, string Status, string Reason, string Detail)> PositionRows(RunResult result) =>
        [.. Rows(result).Where(r => r["rule"] == "R5").Select(r => (r["rating_key"], r["status"], r["reason"], r["detail"]))];

    private StoredPosition? Stored(int n = 1) => _h.PositionStore.Get($"rk{n}", Scope)?.StoredFor(n);

    private void ClearCalls()
    {
        Positions.Calls.Clear();
        Positions.PlexWrites.Clear();
        Positions.ShokoWrites.Clear();
    }

    private void AssertNothingWritten()
    {
        Assert.Empty(Positions.PlexWrites);
        Assert.Empty(Positions.ShokoWrites);
    }

    // ---- what is copied ------------------------------------------------------------------------------------

    [Fact]
    public async Task WithTheSettingOffNothingIsAsked()
    {
        _h.Config.SyncResumePositions = false;
        Add(1, plex: 10, shoko: 0);

        var result = await _h.Run();

        Assert.Empty(Positions.Calls);
        Assert.Empty(PositionRows(result));
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Fact]
    public async Task APlexPositionGoesToShoko()
    {
        Add(1, plex: 10, shoko: 5, viewed: 1, updated: 2);

        var result = await _h.Run();

        Assert.Equal([(1, Ms(10))], Positions.ShokoWrites);
        Assert.Empty(Positions.PlexWrites);
        Assert.Equal([("rk1", "applied", "position_plex_newer", "Plex 0:10:00, Shoko 0:05:00")], PositionRows(result));
        var row = Assert.Single(Rows(result));
        Assert.Equal(("copy_position", "1", "1001", "/shoko/a/e1.mkv"), (row["kind"], row["file_id"], row["fid"], row["path"]));
        Assert.Equal(
            new PositionRow("rk1", 1, Ms(10), Ms(10), PositionRow.Applied, PositionRow.ToShoko, Ms(5), Ms(10), Now),
            _h.PositionStore.Get("rk1", Scope));
        Assert.Empty(_h.LedgerRows()); // a position is no row of the list of writes
        Assert.Empty(_h.Shoko.Writes);
        Assert.Empty(_h.Plex.Scrobbles);
    }

    [Fact]
    public async Task AShokoPositionGoesToPlex()
    {
        Add(1, plex: 0, shoko: 5);

        var result = await _h.Run();

        Assert.Equal([("rk1", Ms(5))], Positions.PlexWrites);
        Assert.Empty(Positions.ShokoWrites);
        Assert.Equal([("rk1", "applied", "position_shoko_newer", "Plex none, Shoko 0:05:00")], PositionRows(result));
        Assert.Equal([TimeSpan.FromSeconds(1)], _h.Clock.Delays);
        var row = _h.PositionStore.Get("rk1", Scope)!;
        Assert.Equal(
            (Ms(5), Ms(5), PositionRow.Applied, PositionRow.ToPlex, 0L, Ms(5)),
            (row.PlexMs, row.ShokoMs, row.Result!, row.Direction!, row.FromMs!.Value, row.ToMs!.Value));
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(0, 10)]
    public async Task TheNextRunWritesNothing(double plex, double shoko)
    {
        Add(1, plex, shoko);
        await _h.Run();
        ClearCalls();

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    // The plugin's own write moves lastViewedAt in Plex and "last updated" in Shoko.
    [Theory]
    [InlineData(10, 0)]
    [InlineData(0, 10)]
    public async Task AfterACopyAndALostLedgerTheNextRunWritesNothing(double plex, double shoko)
    {
        Add(1, plex, shoko);
        await _h.Run();
        _h.LoseLedger();
        ClearCalls();

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), Stored());
    }

    // Shoko shortens a position that is longer than its file. What it answered is what it holds.
    [Fact]
    public async Task WhatShokoAnswersIsStored()
    {
        Add(1, plex: 10, shoko: 0);
        Positions.OnSaved = () => Positions.Shoko[1] = Positions.Shoko[1] with { PositionMs = Ms(9) };

        await _h.Run();

        Assert.Equal(new StoredPosition(Ms(10), Ms(9)), Stored());
        ClearCalls();
        Assert.Empty(PositionRows(await _h.Run()));
        AssertNothingWritten();
    }

    // ---- which items ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("view count")]
    [InlineData("history")]
    [InlineData("shoko")]
    public async Task AWatchedOrEverPlayedItemIsLeftAlone(string watched)
    {
        Add(1, plex: 10, shoko: 0);
        if (watched == "view count")
            Change(1, item => item with { ViewCount = 1, LastViewedAt = HoursAgo(1) });
        else if (watched == "history")
        {
            _h.AddPlay("rk1", "2026-02-10T20:00:00+00:00");
            _h.Shoko.Fresh = false; // no watch date is planned from a stale MyList, so only the play holds the item back
        }
        else
            Positions.Shoko[1] = new ShokoPosition(0, HoursAgo(2), Watched: true, OwnTimeline: false);

        var result = await _h.Run();

        Assert.Empty(PositionRows(result));
        AssertNothingWritten();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Theory]
    [InlineData("two files")]
    [InlineData("one file unknown to Shoko")]
    [InlineData("folder match")]
    public async Task AnItemWithTwoFilesOrAFolderMatchIsLeftAlone(string paths)
    {
        Add(1, plex: 10, shoko: 0);
        _h.AddFile(2, 1002, 52, "/shoko/a/e2.mkv");
        Change(1, item => item with
        {
            Paths = paths switch
            {
                "two files" => new[] { "/plex/a/e1.mkv", "/plex/a/e2.mkv" },
                "folder match" => new[] { "/elsewhere/a/e1.mkv" },
                _ => new[] { "/plex/a/e1.mkv", "/plex/a/other.mkv" },
            },
        });

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    [Theory]
    [InlineData("/plex/a/e1.mkv")]
    [InlineData("/plex/copy/e1.mkv")] // the same Shoko file at its other place
    public async Task AFileOfTwoItemsIsLeftAlone(string otherPath)
    {
        Add(1, plex: 10, shoko: 0);
        _h.Shoko.Files[1] = _h.Shoko.Files[1] with { AbsolutePaths = new[] { "/shoko/a/e1.mkv", "/shoko/copy/e1.mkv" } };
        _h.AddItem("rk2", otherPath);

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    [Fact]
    public async Task APositionOnItsOwnTimelineIsLeftAlone()
    {
        Add(1, plex: 0, shoko: 10);
        Positions.Shoko[1] = Positions.Shoko[1] with { OwnTimeline = true };

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    [Fact]
    public async Task AnUnconfirmedFilmIsHeldBackInAnApplyRunAndListedInADryRun()
    {
        _h.Plex.Sections = [new(4, "Films", "movie")];
        Add(1, plex: 10, shoko: 5, viewed: 1, updated: 2);
        Add(2, plex: 10, shoko: 8); // a conflict
        for (var n = 1; n <= 2; n++)
            Change(n, item => item with { IsFilm = true });

        var applied = await _h.Run();
        var dry = await _h.Run(apply: false);

        Assert.Equal(
            [
                ("rk1", "skipped", "position_plex_newer", "library_not_confirmed; Plex 0:10:00, Shoko 0:05:00"),
                ("rk2", "reported", "position_conflict", "Plex 0:10:00, Shoko 0:08:00"),
            ],
            PositionRows(applied));
        Assert.Equal(["dry_run", "reported"], PositionRows(dry).Select(r => r.Status));
        AssertNothingWritten();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Fact]
    public async Task AMarkOrWatchInTheSameRunLeavesThePositionAlone()
    {
        Add(1, plex: 10, shoko: 0);
        _h.Shoko.MyList[0] = Ml(1001, 51, "2026-01-05T10:00:00+00:00"); // an R1
        _h.NewWatch(2, 1002, 52, "rk2"); // an R2
        Change(2, item => item with { ViewOffsetMs = Ms(10), DurationMs = 24 * Minute });

        var dry = await _h.Run(apply: false);
        var applied = await _h.Run();

        Assert.Equal(["R1", "R2"], Rows(dry).Select(r => r["rule"]).Order());
        Assert.Equal(["R1", "R2"], Rows(applied).Select(r => r["rule"]).Order());
        AssertNothingWritten();
    }

    [Theory]
    [InlineData("key")]
    [InlineData("episode")]
    [InlineData("rule")]
    [InlineData("file")]
    public async Task AScopedRunCopiesNoPositions(string kind)
    {
        Add(1, plex: 10, shoko: 0);

        var result = await _h.Run(scope: kind switch
        {
            "key" => new RunScope(RatingKeys: new HashSet<string> { "rk1" }),
            "episode" => new RunScope(Eids: new HashSet<int> { 51 }),
            "file" => new RunScope(FileId: 1),
            _ => new RunScope(Rules: new HashSet<Rule> { Rule.R1 }),
        });

        Assert.Empty(Positions.Calls);
        Assert.Empty(PositionRows(result));
    }

    // ---- right before a write ------------------------------------------------------------------------------

    [Theory]
    [InlineData("plex")]
    [InlineData("shoko")]
    [InlineData("watched in plex")]
    [InlineData("watched in shoko")]
    [InlineData("gone from plex")]
    [InlineData("another file in plex")]
    public async Task AChangeBeforeTheWriteDropsIt(string change)
    {
        var toPlex = change == "shoko";
        Add(1, plex: toPlex ? 0 : 10, shoko: toPlex ? 10 : 0);
        BeforeTheWrite(() =>
        {
            if (change == "plex")
                MovePlex(1, 11);
            else if (change == "shoko")
                MoveShoko(1, 11);
            else if (change == "watched in plex")
                Change(1, item => item with { ViewCount = 1 });
            else if (change == "watched in shoko")
                Positions.Shoko[1] = new ShokoPosition(0, Now, Watched: true, OwnTimeline: false);
            else if (change == "gone from plex")
                _h.Plex.Items.Clear();
            else
                Change(1, item => item with { Paths = new[] { "/plex/a/better.mkv" } });
        });

        var row = Assert.Single(PositionRows(await _h.Run()));

        Assert.Equal("skipped", row.Status);
        Assert.StartsWith("position_changed; Plex ", row.Detail, StringComparison.Ordinal);
        AssertNothingWritten();
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    // Both hold what they held, but Shoko was used after Plex by now, so Plex is no longer certainly newer.
    [Fact]
    public async Task ANewTimeBeforeTheWriteDropsItWhenItChangesTheDecision()
    {
        Add(1, plex: 10, shoko: 5, viewed: 1, updated: 2);
        BeforeTheWrite(() => MoveShoko(1, 5));

        var row = Assert.Single(PositionRows(await _h.Run()));

        Assert.StartsWith("position_changed; ", row.Detail, StringComparison.Ordinal);
        AssertNothingWritten();
    }

    [Fact]
    public async Task AnItemBeingPlayedIsNotWrittenInPlex()
    {
        Add(1, plex: 0, shoko: 10);
        Add(2, plex: 10, shoko: 0);
        Positions.Playing.UnionWith(["rk1", "rk2"]);

        var result = await _h.Run();

        Assert.Equal(
            [
                ("rk1", "skipped", "position_shoko_newer", "position_playing; Plex none, Shoko 0:10:00"),
                ("rk2", "applied", "position_plex_newer", "Plex 0:10:00, Shoko none"),
            ],
            PositionRows(result));
        Assert.Empty(Positions.PlexWrites);
    }

    [Fact]
    public async Task UnreadableSessionsStopWritesToPlexForTheRun()
    {
        Add(1, plex: 0, shoko: 10);
        Add(2, plex: 0, shoko: 10);
        Add(3, plex: 10, shoko: 0);
        Positions.ThrowOnSessions = new PlexException("sessions failed");

        var result = await _h.Run();

        Assert.Equal(
            [("rk1", "skipped"), ("rk2", "skipped"), ("rk3", "applied")], PositionRows(result).Select(r => (r.Key, r.Status)));
        Assert.All(PositionRows(result).Take(2), r => Assert.StartsWith("position_plex_unknown; ", r.Detail, StringComparison.Ordinal));
        Assert.Single(Positions.Calls, nameof(IPlexPositions.IsPlayingAsync));
        Assert.Empty(Positions.PlexWrites);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("while reading")]
    public async Task AChangeOfServerStopsPositionWritesToPlex(string moment)
    {
        Add(1, plex: 0, shoko: 10);
        Add(2, plex: 10, shoko: 0);
        if (moment == "before")
            _h.NewWatch(3, 1003, 53, "rk3");
        _h.Shoko.OnWrite = _ => _h.Config.PlexUrl = "http://other:32400";
        BeforeTheWrite(() => _h.Config.PlexUrl = "http://other:32400");

        var rows = PositionRows(await _h.Run());

        // The other direction can't be checked either: Plex would answer from the other server.
        Assert.Equal(["skipped", "skipped"], rows.Select(r => r.Status));
        Assert.All(rows, r => Assert.StartsWith("plex_server_changed; ", r.Detail, StringComparison.Ordinal));
        AssertNothingWritten();
        Assert.Empty(_h.PositionStore.All(Scope with { Server = "http://other:32400" }));
    }

    [Fact]
    public async Task AFailedCheckBeforeTheWriteIsAFailureAndTheRunGoesOn()
    {
        Add(1, plex: 10, shoko: 0);
        Add(2, plex: 0, shoko: 10);
        Positions.ThrowOnGetItem = new PlexException("item failed");
        _h.Config.MaxWrites = 1;

        var rows = PositionRows(await _h.Run());

        Assert.Equal(("failed", "item failed; Plex 0:10:00, Shoko none"), (rows[0].Status, rows[0].Detail));
        Assert.Equal("capped", rows[1].Status); // a failure uses the cap, as for every other write
        AssertNothingWritten();
    }

    [Fact]
    public async Task TwoFailedItemReadsStopEveryQuestionToPlex()
    {
        Add(1, plex: 10, shoko: 0);
        Add(2, plex: 10, shoko: 8); // a conflict
        Add(3, plex: 14, shoko: 5, viewed: 1, updated: 2);
        Add(4, plex: 0, shoko: 10);
        Add(5, plex: 10, shoko: 8);
        Positions.ThrowOnGetItem = NoAnswer();

        var rows = PositionRows(await _h.Run());

        Assert.Equal(["failed", "reported", "skipped", "skipped", "reported"], rows.Select(r => r.Status));
        Assert.Equal("position_plex_unknown; Plex 0:14:00, Shoko 0:05:00", rows[2].Detail);
        Assert.Equal("position_plex_unknown; Plex none, Shoko 0:10:00", rows[3].Detail);
        Assert.Equal(2, Positions.Calls.Count(call => call == nameof(IPlexPositions.GetItemAsync)));
        Assert.DoesNotContain(nameof(IPlexPositions.IsPlayingAsync), Positions.Calls);
        AssertNothingWritten();
        Assert.Equal(new StoredPosition(0, Ms(5)), Stored(3));
        Assert.Null(Stored(5));
    }

    // Nothing asked for the threshold before Plex was given up on. The position is still listed.
    [Fact]
    public async Task AfterTwoFailedItemReadsTheThresholdIsNotAskedForEither()
    {
        Add(1, plex: 10, shoko: 8);
        Add(2, plex: 10, shoko: 8);
        Add(3, plex: 0, shoko: 10);
        Positions.ThrowOnGetItem = NoAnswer();

        var row = PositionRows(await _h.Run())[2];

        Assert.Equal(("skipped", "position_plex_unknown; Plex none, Shoko 0:10:00"), (row.Status, row.Detail));
        Assert.DoesNotContain(nameof(IPlexPositions.GetPlayedThresholdAsync), Positions.Calls);
        AssertNothingWritten();
    }

    [Fact]
    public async Task ASuccessfulItemReadBetweenTwoFailedOnesKeepsTheRunAsking()
    {
        for (var n = 1; n <= 4; n++)
            Add(n, plex: 10, shoko: 0);
        var reads = 0;
        Positions.OnGetItem = () => Positions.ThrowOnGetItem = ++reads % 2 == 1 ? NoAnswer() : null;

        Assert.Equal(["failed", "applied", "failed", "applied"], PositionRows(await _h.Run()).Select(r => r.Status));
    }

    [Fact]
    public async Task ItemReadsThatPlexAnswersWithAnErrorKeepTheRunAsking()
    {
        for (var n = 1; n <= 3; n++)
            Add(n, plex: 10, shoko: 0);
        Positions.ThrowOnGetItem = new PlexException("item failed", statusCode: 500);

        Assert.All(PositionRows(await _h.Run()), r => Assert.Equal("failed", r.Status));
        Assert.Equal(3, Positions.Calls.Count(call => call == nameof(IPlexPositions.GetItemAsync)));
    }

    [Fact]
    public async Task AnErrorAnswerBetweenTwoUnansweredReadsStartsTheCountAgain()
    {
        for (var n = 1; n <= 4; n++)
            Add(n, plex: 10, shoko: 0);
        var reads = 0;
        Positions.OnGetItem = () => Positions.ThrowOnGetItem = ++reads switch
        {
            1 or 3 => NoAnswer(),
            2 => new PlexException("item failed", statusCode: 500),
            _ => null,
        };

        Assert.Equal(["failed", "failed", "failed", "applied"], PositionRows(await _h.Run()).Select(r => r.Status));
    }

    [Fact]
    public async Task AFailedReadOfShokoIsNoFailedItemRead()
    {
        for (var n = 1; n <= 3; n++)
            Add(n, plex: 10, shoko: 0);
        Positions.ThrowOnShokoRead = new ShokoException("read failed");

        Assert.All(PositionRows(await _h.Run()), r => Assert.Equal("failed", r.Status));
        Assert.Equal(3, Positions.Calls.Count(call => call == nameof(IPlexPositions.GetItemAsync)));
    }

    // ---- the order and the cap -----------------------------------------------------------------------------

    [Fact]
    public async Task PositionsComeAfterEveryOtherWriteAndShareTheCap()
    {
        Add(1, plex: 10, shoko: 0);
        _h.NewWatch(2, 1002, 52, "rk2");
        _h.Shoko.OnWrite = _ => Assert.Empty(Positions.Calls);
        _h.Config.MaxWrites = 1;

        var capped = await _h.Run();

        Assert.Single(_h.Shoko.Writes);
        Assert.Equal([("rk1", "capped", "position_plex_newer", "Plex 0:10:00, Shoko none")], PositionRows(capped));
        AssertNothingWritten();

        Assert.Equal("applied", Assert.Single(PositionRows(await _h.Run())).Status);
    }

    [Fact]
    public async Task ASkippedPositionLeavesTheCapToTheNext()
    {
        Add(1, plex: 0, shoko: 10);
        Add(2, plex: 10, shoko: 0);
        Add(3, plex: 10, shoko: 0);
        Positions.Playing.Add("rk1");
        _h.Config.MaxWrites = 1;

        Assert.Equal(["skipped", "applied", "capped"], PositionRows(await _h.Run()).Select(r => r.Status));
    }

    [Fact]
    public async Task ADryRunListsAndStoresNothing()
    {
        Add(1, plex: 10, shoko: 0);
        Add(2, plex: 0, shoko: 10);
        Add(3, plex: 10, shoko: 8); // a conflict
        Add(4, plex: 10, shoko: 10); // agree, never seen
        Add(5, plex: 23, shoko: 8, viewed: 1, updated: 2); // past the threshold

        var result = await _h.Run(apply: false);

        Assert.Equal(
            [("rk1", "dry_run"), ("rk2", "dry_run"), ("rk3", "reported")], PositionRows(result).Select(r => (r.Key, r.Status)));
        AssertNothingWritten();
        Assert.Empty(_h.PositionStore.All(Scope));
        Assert.DoesNotContain(nameof(IPlexPositions.IsPlayingAsync), Positions.Calls);
        Assert.DoesNotContain(nameof(IPlexPositions.GetItemAsync), Positions.Calls);
    }

    // ---- the played threshold ------------------------------------------------------------------------------

    [Theory]
    [InlineData(23, 0)]
    [InlineData(0, 23)]
    public async Task APositionPastTheThresholdIsNotCopiedAndGetsNoRow(double plex, double shoko)
    {
        Add(1, plex, shoko);

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnknownThresholdIsAskedForAndLoggedOnce(bool throws)
    {
        Add(1, plex: 0, shoko: 10);
        Add(2, plex: 0, shoko: 10);
        Add(3, plex: 10, shoko: 0);
        Positions.Threshold = null;
        Positions.ThrowOnThreshold = throws ? new PlexException("prefs failed") : null;

        var row = Assert.Single(PositionRows(await _h.Run()));

        Assert.Equal(("rk3", "applied"), (row.Key, row.Status));
        Assert.Empty(Positions.PlexWrites);
        Assert.Single(Positions.Calls, nameof(IPlexPositions.GetPlayedThresholdAsync));
        Assert.Single(_h.PositionLog.Entries);
    }

    [Fact]
    public async Task TheThresholdAndTheSessionsAreAskedForOnlyWhenNeeded()
    {
        Add(1, plex: 10, shoko: 10);
        Add(2, plex: 10, shoko: 8); // a conflict
        await _h.Run();
        Assert.DoesNotContain(nameof(IPlexPositions.GetPlayedThresholdAsync), Positions.Calls);

        Add(3, plex: 10, shoko: 0);
        await _h.Run();
        Assert.Contains(nameof(IPlexPositions.GetPlayedThresholdAsync), Positions.Calls);
        Assert.DoesNotContain(nameof(IPlexPositions.IsPlayingAsync), Positions.Calls);
    }

    // ---- the credits (I-5) ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(12.0, true)]
    [InlineData(10.0, false)] // at the marker
    [InlineData(8.0, false)]
    [InlineData(0.0, false)] // the marker could not be read
    [InlineData(null, true)]
    public async Task APositionInTheCreditsIsNotWrittenToPlex(double? credits, bool copied)
    {
        Add(1, plex: 0, shoko: 10);
        Change(1, item => item with { FirstCreditsMs = credits is { } at ? Ms(at) : null });

        var row = Assert.Single(PositionRows(await _h.Run()));

        Assert.Equal(
            copied ? ("applied", "Plex none, Shoko 0:10:00") : ("skipped", "position_in_credits; Plex none, Shoko 0:10:00"),
            (row.Status, row.Detail));
        Assert.Equal(copied ? [("rk1", Ms(10))] : [], Positions.PlexWrites);
        Assert.Empty(Positions.ShokoWrites);
    }

    [Fact]
    public async Task APositionInTheCreditsStillGoesToShoko()
    {
        Add(1, plex: 10, shoko: 0);
        Change(1, item => item with { FirstCreditsMs = Ms(8) });

        await _h.Run();

        Assert.Equal([(1, Ms(10))], Positions.ShokoWrites);
    }

    [Fact]
    public async Task APositionInTheCreditsUsesNoWriteAndIsNoFailure()
    {
        for (var n = 1; n <= 3; n++)
        {
            Add(n, plex: 0, shoko: 10);
            Change(n, item => item with { FirstCreditsMs = Ms(8) });
        }
        Add(4, plex: 0, shoko: 10);

        Assert.Equal(["skipped", "skipped", "skipped", "applied"], PositionRows(await _h.Run(limit: 1)).Select(row => row.Status));
    }

    // It counts for neither side: a write that Plex did not save before it still counts as the first of two.
    [Fact]
    public async Task APositionInTheCreditsDoesNotEndARowOfFailures()
    {
        for (var n = 1; n <= 4; n++)
            Add(n, plex: 0, shoko: 10);
        Change(2, item => item with { FirstCreditsMs = Ms(8) });
        Positions.PlexKeepsItsPosition = true;

        Assert.Equal(
            ["position_not_saved", "position_in_credits", "position_not_saved", "position_not_saved"],
            PositionRows(await _h.Run()).Select(row => row.Detail.Split(';')[0]));

        Assert.Equal(["rk1", "rk3"], Positions.PlexWrites.Select(write => write.Key));
    }

    [Fact]
    public async Task ADryRunListsAPositionInTheCreditsAsACopy()
    {
        Add(1, plex: 0, shoko: 10);
        Change(1, item => item with { FirstCreditsMs = Ms(8) });

        Assert.Equal("dry_run", Assert.Single(PositionRows(await _h.Run(apply: false))).Status);

        Assert.DoesNotContain(nameof(IPlexPositions.GetItemAsync), Positions.Calls);
    }

    [Fact]
    public async Task APositionInTheCreditsIsLookedAtAgainInTheNextRun()
    {
        await RunWithoutCopying("credits");

        Assert.StartsWith("position_in_credits; ", Assert.Single(PositionRows(await _h.Run())).Detail, StringComparison.Ordinal);

        AssertNothingWritten();
        Assert.Equal(new StoredPosition(Ms(8), 0), Stored());
    }

    // ---- what Plex shows after a write ---------------------------------------------------------------------

    /// <summary>Plex at 5 minutes and Shoko, certainly newer, at 10, with nothing stored, both at 5, or a conflict.</summary>
    private void ShokoIsNewer(string stored)
    {
        Add(1, plex: 5, shoko: 10, viewed: 3, updated: 1);
        if (stored == "same")
            _h.PositionStore.Seen("rk1", 1, Scope, Ms(5), Ms(5));
        else if (stored == "conflict")
            _h.PositionStore.Conflict("rk1", 1, Scope, Ms(5), Ms(8));
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("same")]
    [InlineData("conflict")]
    public async Task APositionPlexDidNotSaveIsTriedAgainAndNeverCopiedBack(string stored)
    {
        ShokoIsNewer(stored);
        Positions.PlexKeepsItsPosition = true;

        var outcome = Assert.Single(await Sync(HoursAgo(1)));

        Assert.Equal((Status.Failed, "position_not_saved; Plex 0:05:00, Shoko 0:10:00"), (outcome.Status, outcome.Detail));
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)], _h.Clock.Delays);
        Assert.Equal(PositionRow.Failed, _h.PositionStore.Get("rk1", Scope)!.Result);
        await AssertPlexIsTriedAgain();
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("same")]
    [InlineData("conflict")]
    public async Task AWriteToPlexThatThrewIsTriedAgainAndNeverCopiedBack(string stored)
    {
        ShokoIsNewer(stored);
        Positions.PlexKeepsItsPosition = true;
        Positions.ThrowOnPlexSave = new PlexException("save failed");

        var outcome = Assert.Single(await Sync(HoursAgo(1)));

        Assert.Equal((Status.Failed, "save failed; Plex 0:05:00, Shoko 0:10:00"), (outcome.Status, outcome.Detail));
        await AssertPlexIsTriedAgain();
    }

    /// <summary>Plex's lastViewedAt is an hour ahead by now, and still its old position must not win.</summary>
    private async Task AssertPlexIsTriedAgain()
    {
        ClearCalls();
        _h.Clock.Now += TimeSpan.FromMinutes(5);
        await _h.Run();
        Assert.Equal([("rk1", Ms(10))], Positions.PlexWrites);

        Positions.PlexKeepsItsPosition = false;
        Positions.ThrowOnPlexSave = null;
        await _h.Run();
        Assert.Equal(2, Positions.PlexWrites.Count);
        Assert.Empty(Positions.ShokoWrites);
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), Stored());
    }

    // 59 seconds count as none, so they are not the 61 that were written.
    [Fact]
    public async Task APositionJustBelowAMinuteIsNotTheOneWritten()
    {
        Add(1, plex: 59 / 60.0, shoko: 61 / 60.0);
        Add(2, plex: 61 / 60.0, shoko: 59 / 60.0);
        Positions.PlexKeepsItsPosition = true;
        Positions.ThrowOnShokoSave = new ShokoException("save failed");

        var rows = PositionRows(await _h.Run());

        Assert.Equal(["failed", "failed"], rows.Select(row => row.Status));
        Assert.StartsWith("position_not_saved; ", rows[0].Detail, StringComparison.Ordinal);
        Assert.StartsWith("save failed; ", rows[1].Detail, StringComparison.Ordinal);
        Assert.Equal(0, Stored(1)!.ShokoMs); // so both are tried again
        Assert.Equal(0, Stored(2)!.PlexMs);
    }

    [Fact]
    public async Task ASlowPlexIsReadAgain()
    {
        Add(1, plex: 0, shoko: 10);
        Positions.OnSaved = () => Positions.SlowReads = 1;

        Assert.Equal("applied", Assert.Single(PositionRows(await _h.Run())).Status);

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)], _h.Clock.Delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoUnsavedPositionsStopWritesToPlex(bool throws)
    {
        for (var n = 1; n <= 3; n++)
            Add(n, plex: 0, shoko: 10);
        Add(4, plex: 10, shoko: 0);
        Positions.PlexKeepsItsPosition = true;
        Positions.ThrowOnPlexSave = throws ? new PlexException("save failed") : null;

        var rows = PositionRows(await _h.Run());

        Assert.Equal(["failed", "failed", "skipped", "applied"], rows.Select(r => r.Status));
        Assert.Equal("position_not_saved; Plex none, Shoko 0:10:00", rows[2].Detail);
        Assert.Equal(["rk1", "rk2"], Positions.PlexWrites.Select(w => w.Key));
    }

    [Fact]
    public async Task ASavedPositionBetweenTwoUnsavedOnesKeepsWritesToPlexGoing()
    {
        for (var n = 1; n <= 4; n++)
            Add(n, plex: 0, shoko: 10);
        Positions.OnGetItem = () => Positions.PlexKeepsItsPosition = Positions.PlexWrites.Count != 1;

        Assert.Equal(["failed", "applied", "failed", "failed"], PositionRows(await _h.Run()).Select(r => r.Status));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteThatThrewButLandedCountsAsApplied(bool toPlex)
    {
        Add(1, plex: toPlex ? 5 : 10, shoko: toPlex ? 10 : 5, viewed: toPlex ? 3 : 1, updated: toPlex ? 1 : 3);
        Positions.SavesBeforeItThrows = true;
        Positions.ThrowOnPlexSave = new PlexException("save failed");
        Positions.ThrowOnShokoSave = new ShokoException("save failed");

        var outcome = Assert.Single(await Sync(toPlex ? HoursAgo(1) : null));

        Assert.Equal(Status.Applied, outcome.Status);
        Assert.StartsWith("Plex ", outcome.Detail, StringComparison.Ordinal);
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), Stored());

        // Someone goes back to where the target was: that is the new position now.
        Positions.ThrowOnPlexSave = Positions.ThrowOnShokoSave = null;
        ClearCalls();
        if (toPlex)
            MovePlex(1, 5);
        else
            MoveShoko(1, 5);
        await _h.Run();
        Assert.Equal(toPlex ? [(1, Ms(5))] : [], Positions.ShokoWrites);
        Assert.Equal(toPlex ? [] : [("rk1", Ms(5))], Positions.PlexWrites);
    }

    // ---- conflicts -----------------------------------------------------------------------------------------

    [Fact]
    public async Task AConflictIsReportedAndStaysUntilOneSideMoves()
    {
        Add(1, plex: 10, shoko: 8);
        (string, string, string, string)[] expected = [("rk1", "reported", "position_conflict", "Plex 0:10:00, Shoko 0:08:00")];

        Assert.Equal(expected, PositionRows(await _h.Run()));
        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));
        Assert.Equal(expected, PositionRows(await _h.Run()));
        Assert.Equal(expected, PositionRows(await _h.Run(apply: false)));
        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));
        AssertNothingWritten();

        MoveShoko(1, 9);
        await _h.Run();

        Assert.Equal([("rk1", Ms(9))], Positions.PlexWrites);
        Assert.Equal(0, _h.PositionStore.Conflicts(Scope));
    }

    [Fact]
    public async Task AConflictKeepsItsFirstValuesWhileASideMovesByLessThanCounts()
    {
        Add(1, plex: 10, shoko: 8);
        await _h.Run();

        MoveShoko(1, 8.05); // 3 seconds
        await _h.Run();
        Assert.Equal(new StoredPosition(Ms(10), Ms(8), InConflict: true), Stored());

        MoveShoko(1, 8.1); // 6 seconds since the conflict
        await _h.Run();
        Assert.Equal([("rk1", Ms(8.1))], Positions.PlexWrites);
    }

    [Fact]
    public async Task APositionReadBackFromAnotherServerIsNotTakenAsSaved()
    {
        Add(1, plex: 0, shoko: 10);
        Positions.OnSaved = () => _h.Config.PlexUrl = "http://other:32400";

        Assert.Equal("failed", Assert.Single(PositionRows(await _h.Run())).Status);

        Assert.Equal(new StoredPosition(0, 0), Stored());
    }

    [Fact]
    public async Task AfterAConflictGoingBackToTheStartCopiesNothing()
    {
        Add(1, plex: 10, shoko: 8);
        await _h.Run();

        MovePlex(1, 0);
        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
        Assert.Equal(new StoredPosition(0, Ms(8)), Stored());
    }

    // The conflict would otherwise be stored with a position that a side no longer has.
    [Fact]
    public async Task AConflictThatIsOverWhenReadAgainIsLeftToTheNextRun()
    {
        Add(1, plex: 10, shoko: 8, viewed: 2, updated: 2);
        BeforeTheWrite(() => MovePlex(1, 12));

        Assert.Empty(PositionRows(await _h.Run()));
        Assert.Empty(_h.PositionStore.All(Scope));
        AssertNothingWritten();

        Assert.Equal("applied", Assert.Single(PositionRows(await _h.Run())).Status);
        Assert.Equal([(1, Ms(12))], Positions.ShokoWrites);
    }

    // With 5 and 5 stored, both sides still count as changed after the reset, so the decision alone would call it a conflict.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AResetSeenWhileAConflictIsReadAgainIsRemembered(bool inPlex, bool stored)
    {
        Add(1, plex: 10, shoko: 8);
        if (stored)
            _h.PositionStore.Seen("rk1", 1, Scope, Ms(5), Ms(5));
        BeforeTheWrite(() =>
        {
            if (inPlex)
                MovePlex(1, 0);
            else
                MoveShoko(1, 0);
        });

        Assert.Empty(PositionRows(await _h.Run()));
        Assert.Equal(inPlex ? new StoredPosition(0, Ms(8)) : new StoredPosition(Ms(10), 0), Stored());
        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    [Fact]
    public async Task AResetWhileTheOtherSideMovedTooWaitsForTheNextRun()
    {
        Add(1, plex: 10, shoko: 8);
        BeforeTheWrite(() =>
        {
            MovePlex(1, 0);
            MoveShoko(1, 9);
        });

        Assert.Empty(PositionRows(await _h.Run()));

        Assert.Empty(_h.PositionStore.All(Scope));
        AssertNothingWritten();
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("other server")]
    public async Task AConflictThatCannotBeReadAgainIsReportedAndNotStored(string failure)
    {
        Add(1, plex: 10, shoko: 8);
        if (failure == "throws")
            Positions.ThrowOnGetItem = new PlexException("item failed");
        else
            BeforeTheWrite(() => _h.Config.PlexUrl = "http://other:32400");

        Assert.Equal("position_conflict", Assert.Single(PositionRows(await _h.Run())).Reason);

        Assert.Empty(_h.PositionStore.All(Scope));
    }

    // ---- a conflict that can no longer be settled (U-4) ----------------------------------------------------

    /// <summary>One item with a conflict that the run before stored.</summary>
    private async Task AConflict()
    {
        Add(1, plex: 10, shoko: 8);
        await _h.Run();
        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));
    }

    [Theory]
    [InlineData("watched in Plex")]
    [InlineData("played by history only")]
    [InlineData("watched in Shoko")]
    [InlineData("own timeline")]
    [InlineData("two files")]
    [InlineData("file used twice")]
    [InlineData("gone from Plex")]
    public async Task AConflictOfAnItemThatIsNoLongerEligibleIsClosed(string why)
    {
        await AConflict();
        switch (why)
        {
            case "watched in Plex": Change(1, item => item with { ViewCount = 1, LastViewedAt = Now }); break;
            case "played by history only": _h.Plex.History["rk1"] = [Now]; break;
            case "watched in Shoko": Positions.Shoko[1] = Positions.Shoko[1] with { Watched = true }; break;
            case "own timeline": Positions.Shoko[1] = Positions.Shoko[1] with { OwnTimeline = true }; break;
            case "two files": Change(1, item => item with { Paths = new[] { "/plex/a/e1.mkv", "/plex/a/other.mkv" } }); break;
            case "file used twice": _h.Plex.Items.Add(_h.Plex.Items[0] with { RatingKey = "rk9" }); break;
            default: _h.Plex.Items.Clear(); break;
        }

        var rows = PositionRows(await _h.Run());

        Assert.Empty(rows);
        Assert.Equal(0, _h.PositionStore.Conflicts(Scope));
        Assert.Equal(new StoredPosition(Ms(10), Ms(8)), Stored()); // the positions stay
    }

    [Theory]
    [InlineData("held back")]
    [InlineData("library not found")]
    [InlineData("dry run")]
    [InlineData("scoped run")]
    [InlineData("setting off")]
    [InlineData("Shoko not read")]
    public async Task AConflictIsKeptWhenTheRunCannotTellThatItIsOver(string why)
    {
        await AConflict();
        var apply = true;
        RunScope? scope = null;
        switch (why)
        {
            // AniDB has it as watched, so this run marks it played in Plex and its position waits.
            case "held back": _h.Shoko.MyList[0] = Ml(1001, 51, "2026-01-05T10:00:00+00:00"); break;
            case "library not found":
                _h.Rules.PlexSections = [4, 12];
                _h.Plex.Items.Clear();
                break;
            case "dry run": apply = false; _h.Plex.Items.Clear(); break;
            case "scoped run": scope = new RunScope(RatingKeys: new HashSet<string> { "rk1" }); _h.Plex.Items.Clear(); break;
            case "setting off": _h.Config.SyncResumePositions = false; _h.Plex.Items.Clear(); break;
            default: Positions.ThrowOnReadAll = new ShokoException("read failed"); _h.Plex.Items.Clear(); break;
        }

        await _h.Run(apply: apply, scope: scope);

        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));
    }

    [Fact]
    public async Task AStoppedRunClosesNoConflict()
    {
        await AConflict();
        _h.Plex.Items.Clear();
        using var stop = new CancellationTokenSource();
        Positions.OnReadAll = stop.Cancel;

        await _h.Run(ct: stop.Token);

        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));

        Positions.OnReadAll = null;
        await _h.Run();
        Assert.Equal(0, _h.PositionStore.Conflicts(Scope));
    }

    // The film is still there and unplayed; only nothing is written for it until the library is confirmed.
    [Fact]
    public async Task AConflictOfAFilmInAnUnconfirmedLibraryIsKept()
    {
        _h.Plex.Sections = [new PlexSection(4, "Films", PlexSectionTypes.Movie)];
        _h.Rules.ConfirmedSections = [4];
        _h.Rules.ConfirmedServer = Server;
        Add(1, plex: 10, shoko: 8);
        Change(1, item => item with { IsFilm = true });
        await _h.Run();
        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));
        _h.Rules.ConfirmedSections = [];

        await _h.Run();

        Assert.Equal(1, _h.PositionStore.Conflicts(Scope));
    }

    // ---- a winner that is not copied (W-5) -----------------------------------------------------------------

    /// <summary>
    /// Both sides started, nothing stored, the winner certainly newer and not copied for the given reason. Returns
    /// whether Plex is the winner.
    /// </summary>
    private async Task<bool> RunWithoutCopying(string reason)
    {
        var plexWins = reason is "past threshold in Plex" or "changed" or "capped" or "Shoko fails" or "server changed" or "shutdown";
        var position = reason.StartsWith("past threshold", StringComparison.Ordinal) ? 23 : 14;
        Add(1, plex: plexWins ? position : 8, shoko: plexWins ? 8 : position, viewed: plexWins ? 1 : 3, updated: plexWins ? 3 : 1);
        using var stop = new CancellationTokenSource();
        switch (reason)
        {
            case "threshold unreadable": Positions.ThrowOnThreshold = new PlexException("prefs failed"); break;
            case "changed": BeforeTheWrite(() => MovePlex(1, 15)); break;
            case "playing": Positions.Playing.Add("rk1"); break;
            case "credits": Change(1, item => item with { FirstCreditsMs = Ms(12) }); break;
            case "sessions unreadable": Positions.ThrowOnSessions = new PlexException("sessions failed"); break;
            case "server changed": BeforeTheWrite(() => _h.Config.PlexUrl = "http://other:32400"); break;
            case "shutdown": BeforeTheWrite(stop.Cancel); break;
            case "Plex fails": Positions.PlexKeepsItsPosition = true; break;
            case "Shoko fails": Positions.ThrowOnShokoSave = new ShokoException("save failed"); break;
        }

        var outcomes = await Sync(plexWins ? null : HoursAgo(1), reason == "capped" ? 0 : 500, stop.Token);

        Assert.DoesNotContain(outcomes, o => o.Status == Status.Applied);
        Positions.ThrowOnThreshold = Positions.ThrowOnSessions = Positions.ThrowOnShokoSave = null;
        Positions.PlexKeepsItsPosition = false;
        Positions.Playing.Clear();
        _h.Config.PlexUrl = Server;
        ClearCalls();
        return plexWins;
    }

    [Theory]
    [InlineData("past threshold in Plex")]
    [InlineData("past threshold in Shoko")]
    [InlineData("threshold unreadable")]
    [InlineData("changed")]
    [InlineData("playing")]
    [InlineData("credits")]
    [InlineData("sessions unreadable")]
    [InlineData("server changed")]
    [InlineData("shutdown")]
    [InlineData("capped")]
    [InlineData("Plex fails")]
    [InlineData("Shoko fails")]
    public async Task AWinnerThatIsNotCopiedNeverLetsTheOldPositionReturn(string reason)
    {
        var plexWins = await RunWithoutCopying(reason);
        if (plexWins)
            MovePlex(1, 0);
        else
            MoveShoko(1, 0);

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    [Theory]
    [InlineData("threshold unreadable")]
    [InlineData("changed")]
    [InlineData("playing")]
    [InlineData("sessions unreadable")]
    [InlineData("server changed")]
    [InlineData("shutdown")]
    [InlineData("capped")]
    [InlineData("Plex fails")]
    [InlineData("Shoko fails")]
    public async Task AWinnerThatIsNotCopiedIsTriedAgain(string reason)
    {
        var plexWins = await RunWithoutCopying(reason);

        Assert.Equal("applied", Assert.Single(PositionRows(await _h.Run())).Status);

        Assert.Equal(plexWins ? [(1, Ms(reason == "changed" ? 15 : 14))] : [], Positions.ShokoWrites);
        Assert.Equal(plexWins ? [] : [("rk1", Ms(14))], Positions.PlexWrites);
    }

    [Fact]
    public async Task AHeldBackWinnerEndsAConflict()
    {
        Add(1, plex: 10, shoko: 8);
        await _h.Run();
        MovePlex(1, 12);

        await _h.Run(limit: 0);

        Assert.Equal(0, _h.PositionStore.Conflicts(Scope));
        Assert.Equal(new StoredPosition(Ms(10), Ms(8)), Stored());
    }

    [Fact]
    public async Task APositionThatMovedBeforeTheWriteIsNotOverwrittenLater()
    {
        Add(1, plex: 14, shoko: 5, viewed: 1, updated: 2);
        BeforeTheWrite(() => MoveShoko(1, 8));

        Assert.StartsWith("position_changed; ", Assert.Single(PositionRows(await _h.Run())).Detail, StringComparison.Ordinal);
        await _h.Run();

        Assert.Empty(Positions.ShokoWrites);
        Assert.Equal(Ms(8), Positions.Shoko[1].PositionMs);
    }

    [Fact]
    public async Task APositionThatFellBelowAMinuteBeforeTheWriteHasChanged()
    {
        Add(1, plex: 61 / 60.0, shoko: 10, viewed: 3, updated: 1);
        BeforeTheWrite(() => Change(1, item => item with { ViewOffsetMs = 59_000 }));

        Assert.StartsWith("position_changed; ", Assert.Single(await Sync(HoursAgo(1))).Detail, StringComparison.Ordinal);

        AssertNothingWritten();
    }

    [Fact]
    public async Task AConflictWhoseSidesBothCrossedAMinuteIsStoredAgain()
    {
        Add(1, plex: 61 / 60.0, shoko: 59 / 60.0);
        _h.PositionStore.Conflict("rk1", 1, Scope, 58_000, 62_000);

        Assert.Equal("position_conflict", Assert.Single(PositionRows(await _h.Run())).Reason);

        Assert.Equal(new StoredPosition(Ms(61 / 60.0), Ms(59 / 60.0), InConflict: true), Stored());
    }

    // ---- a position Plex did not send in a readable form (I-4) ----------------------------------------------

    [Fact]
    public async Task AnUnreadablePlexPositionIsNotTakenForNone()
    {
        Add(1, plex: 0, shoko: 10);
        Change(1, item => item with { ViewOffsetMs = null });

        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
        Assert.Empty(Positions.Calls);
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    // As a real answer gives it: both sides have a position and nothing says which is newer, so a row would show both.
    [Fact]
    public async Task AnAbsurdPlexPositionDoesNotEndTheRun()
    {
        Add(1, plex: 0, shoko: 10);
        Add(2, plex: 10, shoko: 0);
        var listed = await ListedByPlex("""{"ratingKey": "1", "viewOffset": 9223372036854775807, "duration": 1440000}""");
        Change(1, item => item with { ViewOffsetMs = listed.ViewOffsetMs, DurationMs = listed.DurationMs });

        Assert.Equal([("rk2", "applied", "position_plex_newer", "Plex 0:10:00, Shoko none")], PositionRows(await _h.Run()));

        Assert.Null(Stored());
    }

    private static async Task<PlexItem> ListedByPlex(string entry)
    {
        using var http = new HttpClient(new Answer($$$"""{"MediaContainer": {"totalSize": 1, "Metadata": [{{{entry}}}]}}"""));
        var client = new PlexClient(
            http, () => new PlexConnection(Server, "token"), null, null, PlexClient.DefaultPageSize, PlexClient.DefaultMaxPages);
        return Assert.Single(await client.ListEpisodesAsync(4, TestContext.Current.CancellationToken));
    }

    private sealed class Answer(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
    }

    // The longest position Shoko can hand out: its type is a TimeSpan, so it can always be shown.
    [Fact]
    public async Task TheLongestShokoPositionCanBeListed()
    {
        Add(1, plex: 10, shoko: 0);
        Positions.Shoko[1] = new ShokoPosition((long)Math.Round(TimeSpan.MaxValue.TotalMilliseconds), null, false, false);

        var row = Assert.Single(PositionRows(await _h.Run()));

        Assert.Equal(("position_conflict", "Plex 0:10:00, Shoko 256204778:48:05"), (row.Reason, row.Detail));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunKnowsTheChangesThePluginSawInShoko(bool seen)
    {
        Add(1, plex: 5, shoko: 10, viewed: 3, updated: 1);
        if (seen)
        {
            _h.Seen.Observe(1, 1, Ms(8), Now.AddHours(-2), own: false);
            _h.Seen.Observe(1, 1, Ms(10), Now.AddHours(-1), own: false);
        }

        await _h.Run();

        Assert.Equal(seen ? [("rk1", Ms(10))] : [], Positions.PlexWrites);
    }

    [Fact]
    public async Task AnUnreadablePlexPositionDoesNotKeepTheItemFromTheWatchSync()
    {
        _h.NewWatch(1, 1001, 51, "rk1");
        Change(1, item => item with { ViewOffsetMs = null });

        Assert.Equal(1, (await _h.Run()).Count(Status.Applied));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 0)]
    public async Task APlexPositionThatIsUnreadableBeforeTheWriteDropsIt(double plex, double shoko)
    {
        Add(1, plex, shoko);
        BeforeTheWrite(() => Change(1, item => item with { ViewOffsetMs = null }));

        var row = Assert.Single(PositionRows(await _h.Run()));

        Assert.Equal("skipped", row.Status);
        Assert.StartsWith("position_changed; ", row.Detail, StringComparison.Ordinal);
        AssertNothingWritten();
    }

    [Fact]
    public async Task AnUnreadablePlexPositionDoesNotShowThatAWriteWasSaved()
    {
        Add(1, plex: 0, shoko: 10);
        Positions.OnSaved = () => Positions.OnGetItem = () => Change(1, item => item with { ViewOffsetMs = null });
        Positions.PlexKeepsItsPosition = true;

        Assert.Equal("failed", Assert.Single(PositionRows(await _h.Run())).Status);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)] // watched too, so nobody can settle it
    public async Task AConflictOfAnItemWithAnUnreadablePlexPositionStaysOpen(bool watched, int open)
    {
        await AConflict();
        Change(1, item => item with { ViewOffsetMs = null, ViewCount = watched ? 1 : 0 });

        await _h.Run();

        Assert.Equal(open, _h.PositionStore.Conflicts(Scope));
        Assert.Equal((Ms(10), Ms(8)), (Stored()!.PlexMs, Stored()!.ShokoMs));
    }

    [Fact]
    public async Task AfterADroppedWriteThePositionsAreDecidedOnAgain()
    {
        Add(1, plex: 5, shoko: 8, viewed: 1, updated: 2);
        BeforeTheWrite(() => MoveShoko(1, 5));
        Assert.StartsWith("position_changed; ", Assert.Single(PositionRows(await _h.Run())).Detail, StringComparison.Ordinal);
        Assert.Equal(new StoredPosition(Ms(5), Ms(5)), Stored());

        MovePlex(1, 0);
        Assert.Empty(PositionRows(await _h.Run()));

        AssertNothingWritten();
    }

    // ---- another server or Shoko user (W-4) ----------------------------------------------------------------

    /// <summary>A run that stored 10 minutes on both sides.</summary>
    private async Task ASyncedItem()
    {
        Add(1, plex: 10, shoko: 0);
        await _h.Run();
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), Stored());
        ClearCalls();
    }

    [Fact]
    public async Task ThePositionOfANewOwnerUserIsNotTakenForAChange()
    {
        await ASyncedItem();
        Positions.OwnerUser = 2;
        Positions.Shoko[1] = new ShokoPosition(Ms(5), Now.AddDays(-300), false, false);
        // Plex has no time, so nothing says which side is newer.
        Change(1, item => item with { LastViewedAt = null });

        Assert.Equal([("rk1", "reported", "position_conflict", "Plex 0:10:00, Shoko 0:05:00")], PositionRows(await _h.Run()));

        AssertNothingWritten();
        Assert.Null(Stored());
        Assert.Equal(
            new StoredPosition(Ms(10), Ms(5), InConflict: true), _h.PositionStore.Get("rk1", Scope with { ShokoUserId = 2 })!.StoredFor(1));
    }

    [Fact]
    public async Task ANewOwnerUserGetsPlexsPositionWhenThatIsCertainlyNewer()
    {
        await ASyncedItem();
        Positions.OwnerUser = 2;
        Positions.Shoko[1] = new ShokoPosition(Ms(5), Now.AddDays(-300), false, false);
        Change(1, item => item with { LastViewedAt = Now });

        await _h.Run();

        Assert.Empty(Positions.PlexWrites);
        Assert.Equal([(1, Ms(10))], Positions.ShokoWrites);
        Assert.Equal(Ms(10), Positions.Shoko[1].PositionMs);
    }

    [Fact]
    public async Task ThePositionsOfANewServerAreNotTakenForAChange()
    {
        await ASyncedItem();
        _h.Config.PlexUrl = "http://other:32400";
        // The same key on the other server: an old position there, and no time that says which side is newer.
        Change(1, item => item with { ViewOffsetMs = Ms(5), LastViewedAt = null });

        Assert.Equal([("rk1", "reported", "position_conflict", "Plex 0:05:00, Shoko 0:10:00")], PositionRows(await _h.Run()));

        AssertNothingWritten();
        Assert.Null(Stored());
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(0, 10)]
    public async Task AUserChangedDuringTheRunWaitsForTheNextOne(double plex, double shoko)
    {
        Add(1, plex, shoko);
        Add(2, plex, shoko);
        BeforeTheWrite(() => Positions.OwnerUser = 2);

        Assert.All(PositionRows(await _h.Run()), row => Assert.Equal("applied", row.Status));

        Assert.Empty(Positions.Shoko); // the new user's
        Assert.Equal([Ms(10), Ms(10)], Positions.ShokoOf(1).Values.Select(position => position.PositionMs));
        Assert.Equal(["rk1", "rk2"], _h.PositionStore.All(Scope).Keys.Order());
        Assert.Empty(_h.PositionStore.All(Scope with { ShokoUserId = 2 }));
    }

    [Fact]
    public async Task ARunWithoutAnOwnerUserCopiesNothing()
    {
        Add(1, plex: 10, shoko: 0);
        Positions.ThrowOnForOwner = new ShokoException("no Shoko user");

        Assert.Equal([("", "reported", "positions_unreadable", "no Shoko user")], PositionRows(await _h.Run()));

        Assert.Empty(Positions.Calls);
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    // ---- failures of the run itself ------------------------------------------------------------------------

    [Fact]
    public async Task ARunThatCannotReadTheMyListAsksForNoPosition()
    {
        Add(1, plex: 10, shoko: 0);
        _h.Shoko.Unavailable = true;

        var result = await _h.Run();

        Assert.Equal(SnapshotState.Unavailable, result.Snapshot);
        Assert.Empty(Positions.Calls);
        Assert.Empty(PositionRows(result));
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    [Fact]
    public async Task AFailedReadOfShokosPositionsKeepsTheRun()
    {
        Add(1, plex: 10, shoko: 0);
        _h.NewWatch(2, 1002, 52, "rk2");
        Positions.ThrowOnReadAll = new ShokoException("reading the positions failed (IOException)", new IOException("/secret/path"));

        var result = await _h.Run();

        Assert.Equal(1, result.Count(Status.Applied));
        Assert.Equal(SnapshotState.Ok, result.Snapshot);
        Assert.Equal(
            [("", "reported", "positions_unreadable", "reading the positions failed (IOException)")], PositionRows(result));
        Assert.Empty(_h.PositionStore.All(Scope));
    }

    private async Task<List<(string Key, string Status, string Reason, string Detail)>> RowsOfAFailedRun()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => _h.Run());
        return [.. Csv.Read(Assert.Single(Directory.GetFiles(_h.ReportsPath, "*.csv")))
            .Select(r => (r["rating_key"], r["status"], r["reason"], r["detail"]))];
    }

    [Fact]
    public async Task ACopyThatLandedBeforeTheLedgerFailedIsReportedAsApplied()
    {
        Add(1, plex: 10, shoko: 0);
        Add(2, plex: 10, shoko: 0);
        Positions.OnSaved = () => _h.Ledger.Dispose();

        Assert.Equal(
            [("rk1", "applied", "position_plex_newer", "ledger_write_failed; Plex 0:10:00, Shoko none")], await RowsOfAFailedRun());
        Assert.Single(Positions.ShokoWrites); // nothing would remember a second one
    }

    [Fact]
    public async Task ACopyThatFailedBeforeTheLedgerFailedKeepsItsOwnReason()
    {
        Add(1, plex: 10, shoko: 0);
        Positions.ThrowOnShokoSave = new ShokoException("save failed");
        Positions.OnSaved = () => _h.Ledger.Dispose();

        Assert.Equal(
            [("rk1", "failed", "position_plex_newer", "save failed; Plex 0:10:00, Shoko none")], await RowsOfAFailedRun());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopDuringAWriteStoresItsResultAndStartsNoOther(bool toPlex)
    {
        Add(1, plex: toPlex ? 0 : 10, shoko: toPlex ? 10 : 0);
        Add(2, plex: 10, shoko: 0);
        using var stop = new CancellationTokenSource();
        Positions.OnSaved = stop.Cancel;

        var result = await _h.Run(ct: (CancellationToken?)stop.Token);

        Assert.Equal(["applied", "skipped"], PositionRows(result).Select(r => r.Status));
        Assert.StartsWith("shutdown; ", PositionRows(result)[1].Detail, StringComparison.Ordinal);
        Assert.Equal(new StoredPosition(Ms(10), Ms(10)), Stored());
        Assert.Equal(PositionRow.Applied, _h.PositionStore.Get("rk1", Scope)!.Result);
        Assert.Equal(1, Positions.PlexWrites.Count + Positions.ShokoWrites.Count);
    }

    [Fact]
    public async Task AStopWhileWaitingForPlexStillReadsItOnce()
    {
        Add(1, plex: 0, shoko: 10);
        using var stop = new CancellationTokenSource();
        _h.Clock.OnDelay = stop.Cancel;

        var result = await _h.Run(ct: (CancellationToken?)stop.Token);

        Assert.Equal("applied", Assert.Single(PositionRows(result)).Status);
        Assert.Single(_h.Clock.Delays);
    }

    [Fact]
    public async Task AStopWhileCheckingIsNoFailure()
    {
        Add(1, plex: 10, shoko: 0);
        using var stop = new CancellationTokenSource();
        BeforeTheWrite(stop.Cancel);

        var row = Assert.Single(PositionRows(await _h.Run(ct: (CancellationToken?)stop.Token)));

        Assert.Equal(("skipped", "shutdown; Plex 0:10:00, Shoko none"), (row.Status, row.Detail));
        AssertNothingWritten();
    }

    [Fact]
    public async Task TheLogsNameNoTitlePathOrToken()
    {
        Add(1, plex: 0, shoko: 10);
        Add(2, plex: 10, shoko: 0);
        Positions.ThrowOnSessions = new PlexException("sessions failed");
        Positions.ThrowOnShokoSave = new ShokoException("save failed", new IOException("/shoko/a/e2.mkv"));

        await _h.Run();

        Assert.NotEmpty(_h.PositionLog.Entries);
        Assert.All(_h.PositionLog.Entries, entry =>
        {
            Assert.DoesNotContain("Secret title", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("/shoko/", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-token", entry.Message, StringComparison.Ordinal);
        });
    }
}
