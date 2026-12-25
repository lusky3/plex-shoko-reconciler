using Microsoft.Data.Sqlite;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>The position last seen on each side and the last copy of each item (specs/resume-position.md, W-3 to W-5, U-3).</summary>
public sealed class PositionStoreTests : IDisposable
{
    private static readonly PositionScope Scope = new("server-a", 1);
    private static readonly PositionScope AnotherServer = new("server-b", 1);
    private static readonly PositionScope AnotherUser = new("server-a", 2);

    private static readonly DateTimeOffset T = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _tmp = new();
    private readonly Clock _clock = new() { Now = T };
    private readonly LedgerStore _ledger;
    private readonly PositionStore _store;

    public PositionStoreTests()
    {
        _ledger = new LedgerStore(_tmp.File("l.sqlite"));
        _store = new PositionStore(_ledger, _clock);
    }

    public void Dispose()
    {
        _ledger.Dispose();
        _tmp.Dispose();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private void Copy(string ratingKey, int fileId = 7, PositionScope? scope = null, bool applied = true) =>
        _store.Copied(ratingKey, fileId, scope ?? Scope, 100_000, 100_000, PositionRow.ToShoko, 70_000, 100_000, applied);

    [Fact]
    public void ASeenPositionIsReadBack()
    {
        Assert.Null(_store.Get("rk1", Scope));

        _store.Seen("rk1", 7, Scope, 100_000, 90_000);

        var row = new PositionRow("rk1", 7, 100_000, 90_000, null, null, null, null, null);
        Assert.Equal(row, _store.Get("rk1", Scope));
        Assert.Equal(row, Assert.Single(_store.All(Scope)).Value);
        Assert.Equal(new StoredPosition(100_000, 90_000), row.StoredFor(7));
    }

    [Theory]
    [InlineData("server-b", 1)]
    [InlineData("server-a", 2)]
    public void AnotherServersOrUsersRowIsNotStored(string server, int user)
    {
        _store.Seen("rk1", 7, new PositionScope(server, user), 100_000, 90_000);

        Assert.Null(_store.Get("rk1", Scope));
        Assert.Empty(_store.All(Scope));
    }

    [Fact]
    public void AnotherFileForTheSameItemIsNotStored()
    {
        _store.Seen("rk1", 7, Scope, 100_000, 90_000);

        Assert.Null(_store.Get("rk1", Scope)!.StoredFor(8));
    }

    [Theory]
    [InlineData("server-a", 1, 8, "seen")]
    [InlineData("server-a", 1, 8, "conflict")]
    [InlineData("server-a", 1, 8, "copied")]
    [InlineData("server-b", 1, 7, "seen")]
    [InlineData("server-b", 1, 7, "conflict")]
    [InlineData("server-b", 1, 7, "copied")]
    [InlineData("server-a", 2, 7, "seen")]
    [InlineData("server-a", 2, 7, "conflict")]
    [InlineData("server-a", 2, 7, "copied")]
    public void NothingOfAnotherServersUsersOrFilesRowSurvivesAWrite(string server, int user, int fileId, string write)
    {
        var scope = new PositionScope(server, user);
        Copy("rk1");
        _clock.Now = T.AddHours(1);

        PositionRow expected;
        switch (write)
        {
            case "seen":
                _store.Seen("rk1", fileId, scope, 200_000, 210_000);
                expected = new("rk1", fileId, 200_000, 210_000, null, null, null, null, null);
                break;
            case "conflict":
                _store.Conflict("rk1", fileId, scope, 200_000, 210_000);
                expected = new("rk1", fileId, 200_000, 210_000, PositionRow.Conflict, null, null, null, _clock.Now);
                break;
            default:
                _store.Copied("rk1", fileId, scope, 200_000, 210_000, PositionRow.ToPlex, 200_000, 210_000, applied: false);
                expected = new("rk1", fileId, 200_000, 210_000, PositionRow.Failed, PositionRow.ToPlex, 200_000, 210_000, _clock.Now);
                break;
        }

        Assert.Equal(expected, _store.Get("rk1", scope));
        Assert.Single(_store.All(scope));
    }

    [Theory]
    [InlineData(true, "applied")]
    [InlineData(false, "failed")]
    public void ACopyIsStoredWithWhatItReplaced(bool applied, string result)
    {
        _store.Copied("rk1", 7, Scope, 100_000, 90_000, PositionRow.ToPlex, 80_000, 90_000, applied);

        Assert.Equal(
            new PositionRow("rk1", 7, 100_000, 90_000, result, PositionRow.ToPlex, 80_000, 90_000, T),
            _store.Get("rk1", Scope));
    }

    [Fact]
    public void SeeingAPositionKeepsTheResultOfTheLastCopy()
    {
        Copy("rk1");
        _clock.Now = T.AddHours(1);

        _store.Seen("rk1", 7, Scope, 200_000, 210_000);

        Assert.Equal(
            new PositionRow("rk1", 7, 200_000, 210_000, PositionRow.Applied, PositionRow.ToShoko, 70_000, 100_000, T),
            _store.Get("rk1", Scope));
    }

    [Fact]
    public void AConflictIsStoredWithBothPositionsAndItsMark()
    {
        Copy("rk1");
        _clock.Now = T.AddHours(1);

        _store.Conflict("rk1", 7, Scope, 200_000, 300_000);

        var row = _store.Get("rk1", Scope)!;
        Assert.Equal(
            new PositionRow("rk1", 7, 200_000, 300_000, PositionRow.Conflict, null, null, null, T.AddHours(1)), row);
        Assert.Equal(new StoredPosition(200_000, 300_000, InConflict: true), row.StoredFor(7));
    }

    [Theory]
    [InlineData(200_000, 300_000, 0)]
    [InlineData(200_001, 300_000, 1)]
    [InlineData(200_000, 300_001, 1)]
    public void AConflictKeepsItsTimeWhileThePositionsStayTheSame(long plexMs, long shokoMs, int hours)
    {
        _store.Conflict("rk1", 7, Scope, 200_000, 300_000);
        _clock.Now = T.AddHours(1);

        _store.Conflict("rk1", 7, Scope, plexMs, shokoMs);

        Assert.Equal(T.AddHours(hours), _store.Get("rk1", Scope)!.ResultAt);
    }

    [Fact]
    public void AConflictAfterACopyOfTheSamePositionsGetsItsOwnTime()
    {
        Copy("rk1");
        _clock.Now = T.AddHours(1);

        _store.Conflict("rk1", 7, Scope, 100_000, 100_000);

        Assert.Equal(T.AddHours(1), _store.Get("rk1", Scope)!.ResultAt);
    }

    [Fact]
    public void AgreeingClearsTheConflict()
    {
        _store.Conflict("rk1", 7, Scope, 200_000, 300_000);

        _store.Seen("rk1", 7, Scope, 300_000, 300_000);

        Assert.Equal(new PositionRow("rk1", 7, 300_000, 300_000, null, null, null, null, null), _store.Get("rk1", Scope));
        Assert.Equal(0, _store.Conflicts(Scope));
    }

    [Fact]
    public void ACopyClearsTheConflict()
    {
        _store.Conflict("rk1", 7, Scope, 200_000, 300_000);

        Copy("rk1");

        Assert.Equal(PositionRow.Applied, _store.Get("rk1", Scope)!.Result);
        Assert.Equal(0, _store.Conflicts(Scope));
    }

    [Fact]
    public void ConflictsCountsTheOpenOnesOfOneServerAndUser()
    {
        _store.Conflict("rk1", 7, Scope, 200_000, 300_000);
        _store.Conflict("rk2", 8, Scope, 200_000, 300_000);
        _store.Conflict("rk3", 9, AnotherServer, 200_000, 300_000);
        _store.Conflict("rk5", 9, AnotherUser, 200_000, 300_000);
        Copy("rk4");

        Assert.Equal(2, _store.Conflicts(Scope));
    }

    [Fact]
    public void LatestIsTheNewestResultsOfOneServerAndUserWithTiesByRatingKey()
    {
        Copy("old");
        _clock.Now = T.AddSeconds(0.5);
        Copy("tie-b");
        Copy("tie-a");
        _store.Seen("never-copied", 7, Scope, 100_000, 100_000);
        _clock.Now = T.AddHours(1);
        _store.Conflict("new", 7, Scope, 200_000, 300_000);
        Copy("elsewhere", scope: AnotherServer);
        Copy("of-another-user", scope: AnotherUser);

        Assert.Equal(["new", "tie-a", "tie-b", "old"], _store.Latest(Scope, 10).Select(r => r.RatingKey));
        Assert.Equal(["new", "tie-a"], _store.Latest(Scope, 2).Select(r => r.RatingKey));
        Assert.Empty(_store.Latest(Scope, -1));
    }

    // The same positions found again for another user are a conflict of that user's, found just now.
    [Fact]
    public void AConflictOfAnotherUserGetsItsOwnTime()
    {
        _store.Conflict("rk1", 7, Scope, 200_000, 300_000);
        _clock.Now = T.AddHours(1);

        _store.Conflict("rk1", 7, AnotherUser, 200_000, 300_000);

        Assert.Equal(T.AddHours(1), _store.Get("rk1", AnotherUser)!.ResultAt);
    }

    [Fact]
    public void OnlyAConflictOfTheSameServerAndUserIsClosed()
    {
        _store.Conflict("rk1", 7, Scope, 200_000, 300_000);

        _store.CloseConflict("rk1", AnotherServer);
        _store.CloseConflict("rk1", AnotherUser);
        Assert.Equal(1, _store.Conflicts(Scope));

        _store.CloseConflict("rk1", Scope);
        Assert.Equal(new PositionRow("rk1", 7, 200_000, 300_000, null, null, null, null, null), _store.Get("rk1", Scope));
    }

    [Fact]
    public void AnItemKeepsOneRow()
    {
        for (var i = 0; i < 100; i++)
        {
            if (i % 3 == 0)
                _store.Seen("rk1", 7, Scope, i, i);
            else if (i % 3 == 1)
                _store.Conflict("rk1", 7, Scope, i, i);
            else
                Copy("rk1", fileId: i);
        }

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _tmp.File("l.sqlite"), Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM positions";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public void AnUnavailableLedgerThrowsLedgerUnavailable()
    {
        var path = _tmp.File("garbage.sqlite");
        File.WriteAllText(path, new string('x', 4096));
        using var ledger = new LedgerStore(path);
        var store = new PositionStore(ledger);
        Action[] operations =
        [
            () => store.All(Scope),
            () => store.Get("rk1", Scope),
            () => store.Seen("rk1", 7, Scope, 1, 1),
            () => store.Conflict("rk1", 7, Scope, 1, 2),
            () => store.Copied("rk1", 7, Scope, 1, 1, PositionRow.ToPlex, 0, 1, applied: true),
            () => store.Latest(Scope, 1),
            () => store.Conflicts(Scope),
            () => store.CloseConflict("rk1", Scope),
        ];

        foreach (var operation in operations)
            Assert.Equal(LedgerUnavailableException.Corrupt, Assert.Throws<LedgerUnavailableException>(operation).Cause);
    }

    private sealed class PausedLedger(string path) : LedgerStore(path)
    {
        public ManualResetEventSlim Writing { get; } = new();

        public ManualResetEventSlim Resume { get; } = new();

        protected internal override object? ExecuteInsert(SqliteCommand command)
        {
            Writing.Set();
            Resume.Wait(TimeSpan.FromSeconds(30));
            return base.ExecuteInsert(command);
        }
    }

    // Threads of their own: a busy thread pool could start the read late, and a read that has not started looks
    // like one that waits.
    [Fact]
    public void APositionReadWaitsForALedgerWriteOnTheSharedConnection()
    {
        using var ledger = new PausedLedger(_tmp.File("paused.sqlite"));
        var store = new PositionStore(ledger);
        var action = new ReconcileAction(ActionKind.MarkPlexPlayed, Rule.R1, "rk1", null, null, [], null, "r");
        var cancel = TestContext.Current.CancellationToken;
        Exception? writeError = null, readError = null;
        var write = new Thread(() => writeError = Record.Exception(() => ledger.Start("run", action)));
        write.Start();
        Assert.True(ledger.Writing.Wait(TimeSpan.FromSeconds(30), cancel));

        var read = new Thread(() => readError = Record.Exception(() => store.Get("rk1", Scope)));
        read.Start();
        // Until the read waits or is over, so that one that takes no lock cannot pass by being slow.
        Assert.True(SpinWait.SpinUntil(
            () => (read.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0, TimeSpan.FromSeconds(30)));
        var early = read.Join(TimeSpan.FromMilliseconds(300));
        ledger.Resume.Set();

        Assert.True(write.Join(TimeSpan.FromSeconds(30)));
        Assert.True(read.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(writeError);
        Assert.Null(readError);
        Assert.False(early);
    }
}
