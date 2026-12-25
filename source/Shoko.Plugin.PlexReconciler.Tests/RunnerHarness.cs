using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Runtime;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Tests;

internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>A clock the test moves by hand. A delay on it is over at once and moves it too.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    /// <summary>Every delay that was waited for, in order.</summary>
    public List<TimeSpan> Delays { get; } = [];

    /// <summary>Runs at the start of every delay.</summary>
    public Action? OnDelay { get; set; }

    public override DateTimeOffset GetUtcNow() => Now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Delays.Add(dueTime);
        OnDelay?.Invoke();
        Now += dueTime;
        callback(state);
        return new Elapsed();
    }

    private sealed class Elapsed : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FakeSettings(PlexReconcilerConfig config, ReconcileRules? rules = null) : IReconcileSettings
{
    private readonly ReconcileRules _rules = rules ?? new ReconcileRules();

    /// <summary>When set, reading the settings fails the way an unloadable stored configuration does.</summary>
    public Exception? Throw { get; set; }

    /// <summary>Runs on every read, before <see cref="Throw"/> is looked at.</summary>
    public Action? OnRead { get; set; }

    public PlexReconcilerConfig Current
    {
        get
        {
            OnRead?.Invoke();
            return Throw is { } failure ? throw failure : config;
        }
    }

    public ReconcileRules Rules
    {
        get
        {
            OnRead?.Invoke();
            return Throw is { } failure ? throw failure : _rules;
        }
    }

    /// <summary>When set, saving the plugin settings fails the way a refused save does.</summary>
    public Exception? UpdateThrow { get; set; }

    public void Update(Action<PlexReconcilerConfig> change)
    {
        if (UpdateThrow is { } failure)
            throw failure;
        change(config);
    }

    /// <summary>When set, saving the rules fails the way a refused save does.</summary>
    public Exception? UpdateRulesThrow { get; set; }

    /// <summary>Runs right before a change of the rules is applied.</summary>
    public Action? OnUpdateRules { get; set; }

    public void UpdateRules(Action<ReconcileRules> change)
    {
        if (UpdateRulesThrow is { } failure)
            throw failure;
        OnUpdateRules?.Invoke();
        change(_rules);
    }
}

/// <summary>Plex double: items and history in, scrobbles out. <see cref="OnScrobble"/> runs before the scrobble lands.</summary>
internal sealed class FakePlex : IPlexClient
{
    public List<PlexItem> Items { get; } = [];
    public Dictionary<string, List<DateTimeOffset>> History { get; } = [];
    public List<string> Scrobbles { get; } = [];
    public List<PlexAccount> Accounts { get; } = [];
    public Dictionary<(long Account, string Key), List<DateTimeOffset>> AccountHistory { get; } = [];

    /// <summary>Accounts whose history read throws.</summary>
    public HashSet<long> FailForAccount { get; } = [];

    /// <summary>The account of every account history read, in order.</summary>
    public List<long> AccountReads { get; } = [];

    /// <summary>Runs at the start of every account history read, with the account id.</summary>
    public Action<long>? OnAccountRead { get; set; }
    public HashSet<string> FailFor { get; } = [];
    public Dictionary<string, Exception> ThrowFor { get; } = [];
    public Action<string>? OnScrobble { get; set; }
    public int Reads { get; private set; }

    /// <summary>The server's libraries. While <c>null</c>, ids 1 to 9, all TV libraries.</summary>
    public IReadOnlyList<PlexSection>? Sections { get; set; }

    /// <summary>Runs at the start of every read of the library list.</summary>
    public Action? OnSections { get; set; }

    /// <summary>The section of every history read, the owner's and the accounts', in order.</summary>
    public List<int> HistoryReads { get; } = [];

    /// <summary>Runs at the start of every episode or film listing.</summary>
    public Action? OnList { get; set; }

    /// <summary>Runs at the start of every read of the owner's history.</summary>
    public Action? OnHistory { get; set; }

    /// <summary>
    /// When set, a scrobble changes the item the way Plex does: viewCount goes up and lastViewedAt becomes this
    /// clock's time (whole seconds), with no history row. Later runs then see the item as played.
    /// </summary>
    public TimeProvider? ScrobbleClock { get; set; }

    public Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct)
    {
        OnSections?.Invoke();
        return Task.FromResult(Sections ?? [.. Enumerable.Range(1, 9).Select(id => new PlexSection(id, $"Library {id}", PlexSectionTypes.Show))]);
    }

    public Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct) => List(section, films: false, ct);

    public Task<IReadOnlyList<PlexItem>> ListFilmsAsync(int section, CancellationToken ct) => List(section, films: true, ct);

    private Task<IReadOnlyList<PlexItem>> List(int section, bool films, CancellationToken ct)
    {
        Reads++;
        OnList?.Invoke();
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<PlexItem>>(Items.Where(i => i.Section == section && i.IsFilm == films).ToList());
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct)
    {
        HistoryReads.Add(section);
        OnHistory?.Invoke();
        var inSection = Items.Where(i => i.Section == section).Select(i => i.RatingKey).ToHashSet();
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>>(
            History.Where(kv => inSection.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => (IReadOnlyList<DateTimeOffset>)kv.Value));
    }

    public Task<IReadOnlyList<PlexAccount>> GetAccountsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PlexAccount>>(Accounts);

    public Task<bool> HasPlaysAsync(long accountId, CancellationToken ct) =>
        Task.FromResult(AccountHistory.Any(kv => kv.Key.Account == accountId && kv.Value.Count > 0));

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetAccountHistoryAsync(int section, long accountId, CancellationToken ct)
    {
        AccountReads.Add(accountId);
        HistoryReads.Add(section);
        OnAccountRead?.Invoke(accountId);
        ct.ThrowIfCancellationRequested();
        if (FailForAccount.Contains(accountId))
            throw new PlexException("history failed");
        var inSection = Items.Where(i => i.Section == section).Select(i => i.RatingKey).ToHashSet();
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>>(
            AccountHistory.Where(kv => kv.Key.Account == accountId && inSection.Contains(kv.Key.Key))
                .ToDictionary(kv => kv.Key.Key, kv => (IReadOnlyList<DateTimeOffset>)kv.Value));
    }

    public Task<IReadOnlyDictionary<string, int>> GetViewCountsAsync(IReadOnlyCollection<string> ratingKeys, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, int>>(
            Items.Where(i => ratingKeys.Contains(i.RatingKey)).GroupBy(i => i.RatingKey).ToDictionary(g => g.Key, g => g.First().ViewCount));

    public Task MarkPlayedAsync(string ratingKey, CancellationToken ct)
    {
        OnScrobble?.Invoke(ratingKey);
        if (FailFor.Contains(ratingKey))
            throw new PlexException("scrobble failed");
        if (ThrowFor.TryGetValue(ratingKey, out var unexpected))
            throw unexpected;
        Scrobbles.Add(ratingKey);
        if (ScrobbleClock is { } clock)
        {
            var index = Items.FindIndex(i => i.RatingKey == ratingKey);
            var seen = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
            Items[index] = Items[index] with { ViewCount = Items[index].ViewCount + 1, LastViewedAt = seen };
        }
        return Task.CompletedTask;
    }
}

/// <summary>Shoko double: the snapshot the run reads, the live videos the pre-write check reads, and the user stats.</summary>
internal sealed class FakeShoko : IShokoSnapshotReader, IShokoWatchWriter, IShokoUserReader, IShokoGenericSync
{
    public Dictionary<int, ShokoVideoEntry> Files { get; } = [];
    public Dictionary<int, ShokoVideoEntry> Live { get; } = [];
    public List<MyListSnapshotEntry> MyList { get; set; } = [];
    public bool Fresh { get; set; } = true;
    public bool Unavailable { get; set; }

    /// <summary>When set, the snapshot read throws it.</summary>
    public Exception? ThrowOnRead { get; set; }
    public Dictionary<int, ShokoUserStats> Stats { get; } = [];

    /// <summary>The owner's writes only; a mapped user's go to <see cref="UserWrites"/>.</summary>
    public List<(int FileId, DateTimeOffset When)> Writes { get; } = [];

    public List<ShokoUserInfo> Users { get; } = [];
    public int OwnerId { get; set; } = 1;
    public Dictionary<(int User, int File), ShokoUserStats> UserStats { get; } = [];
    public Dictionary<int, List<EpisodeWatch>> UserEpisodes { get; } = [];

    /// <summary>The users whose watches cannot be read.</summary>
    public HashSet<int> FailForUser { get; } = [];
    public Exception? ThrowOnListUsers { get; set; }

    /// <summary>How often a user's watches were read.</summary>
    public int UserReads { get; private set; }

    /// <summary>How often the users were listed.</summary>
    public int UserListReads { get; private set; }
    public List<(int User, int FileId, DateTimeOffset When)> UserWrites { get; } = [];

    /// <summary>Mapped users' writes that throw, by Shoko user and file.</summary>
    public HashSet<(int User, int FileId)> FailUserWrites { get; } = [];
    public Action<int>? OnWrite { get; set; }

    /// <summary>Awaited inside the write, so a test can hold a run there.</summary>
    public Func<int, Task>? OnWriteAsync { get; set; }
    public HashSet<int> GoneAfterRead { get; } = [];

    /// <summary>Per file id: an exception the named call throws in place of its normal result.</summary>
    public Dictionary<int, Exception> ThrowOnGetVideo { get; } = [];
    public Dictionary<int, Exception> ThrowOnReadStats { get; } = [];
    public Dictionary<int, Exception> ThrowOnWrite { get; } = [];

    /// <summary>The video ids the generic-entry sync was asked to run for.</summary>
    public List<int> Syncs { get; } = [];

    /// <summary>The token each generic-entry sync was given.</summary>
    public List<CancellationToken> SyncTokens { get; } = [];
    public string SyncResult { get; set; } = Reasons.AnidbGenericQueued;

    /// <summary>When not empty, the answers of the next generic-entry syncs in order; then <see cref="SyncResult"/> again.</summary>
    public Queue<string> SyncResults { get; } = new();

    /// <summary>Whether each generic-entry sync was allowed to wait and retry on a busy Shoko.</summary>
    public List<bool> SyncRetries { get; } = [];
    public bool ThrowOnSync { get; set; }

    public Task<string> SyncAsync(int videoId, CancellationToken cancellationToken, bool retryWhenBusy = true)
    {
        Syncs.Add(videoId);
        SyncRetries.Add(retryWhenBusy);
        SyncTokens.Add(cancellationToken);
        if (ThrowOnSync)
            throw new InvalidOperationException("sync blew up");
        return Task.FromResult(SyncResults.TryDequeue(out var next) ? next : SyncResult);
    }

    public Task<ShokoSnapshot> ReadAsync(CancellationToken ct)
    {
        if (ThrowOnRead is { } failure)
            throw failure;
        if (Unavailable)
            throw new ShokoException("MyList unavailable");
        return Task.FromResult(new ShokoSnapshot([.. Files.Values], new MyListIndex(MyList), DateTimeOffset.UtcNow, Fresh));
    }

    public ShokoVideoEntry? GetVideo(int videoId)
    {
        if (ThrowOnGetVideo.TryGetValue(videoId, out var unexpected))
            throw unexpected;
        return GoneAfterRead.Contains(videoId) ? null : Live.TryGetValue(videoId, out var v) ? v : Files.GetValueOrDefault(videoId);
    }

    public ShokoUserList ListUsers()
    {
        UserListReads++;
        return ThrowOnListUsers is { } failure ? throw failure : new ShokoUserList([.. Users], OwnerId);
    }

    /// <summary>Runs at the start of every read of a user's watches, with the Shoko user id.</summary>
    public Action<int>? OnReadWatches { get; set; }

    public ShokoUserWatches ReadWatches(int shokoUserId)
    {
        UserReads++;
        OnReadWatches?.Invoke(shokoUserId);
        if (FailForUser.Contains(shokoUserId))
            throw new ShokoException("Shoko's watch data could not be read");
        return new ShokoUserWatches(
            UserStats.Where(s => s.Key.User == shokoUserId).ToDictionary(s => s.Key.File, s => s.Value),
            UserEpisodes.GetValueOrDefault(shokoUserId) ?? []);
    }

    public ShokoUserStats ReadStats(int videoId, int? shokoUserId = null)
    {
        if (ThrowOnReadStats.TryGetValue(videoId, out var unexpected))
            throw unexpected;
        var stats = shokoUserId is { } user ? UserStats.GetValueOrDefault((user, videoId)) : Stats.GetValueOrDefault(videoId);
        return stats ?? new ShokoUserStats(0, null);
    }

    public async Task WriteWatchedAsync(int videoId, DateTimeOffset when, CancellationToken ct, int? shokoUserId = null)
    {
        OnWrite?.Invoke(videoId);
        if (OnWriteAsync is { } hold)
            await hold(videoId);
        if (ThrowOnWrite.TryGetValue(videoId, out var unexpected))
            throw unexpected;
        if (shokoUserId is { } failing && FailUserWrites.Contains((failing, videoId)))
            throw new ShokoException("saving watch data failed");
        if (shokoUserId is { } user)
            UserWrites.Add((user, videoId, ShokoWatchWriter.TruncateToSeconds(when)));
        else
            Writes.Add((videoId, ShokoWatchWriter.TruncateToSeconds(when)));
    }
}

/// <summary>
/// Both sides' resume positions. Plex's are those of <see cref="FakePlex.Items"/>; a save moves the times the way Plex
/// and Shoko do.
/// </summary>
internal sealed class FakePositions(FakePlex plex, TimeProvider clock) : IPlexPositions, IShokoPositions
{
    /// <summary>Every request, in order, by the name of its method.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>The Shoko user the settings name for the owner.</summary>
    public int OwnerUser { get; set; } = 1;

    /// <summary>The positions of <see cref="OwnerUser"/>, by Shoko file id.</summary>
    public Dictionary<int, ShokoPosition> Shoko => ShokoOf(OwnerUser);

    private readonly Dictionary<int, Dictionary<int, ShokoPosition>> _shoko = [];

    public Dictionary<int, ShokoPosition> ShokoOf(int user)
    {
        if (!_shoko.TryGetValue(user, out var positions))
            _shoko[user] = positions = [];
        return positions;
    }

    public List<(string Key, long Ms)> PlexWrites { get; } = [];
    public List<(int FileId, long Ms)> ShokoWrites { get; } = [];
    public int? Threshold { get; set; } = 90;
    public HashSet<string> Playing { get; } = [];

    public Exception? ThrowOnThreshold { get; set; }
    public Exception? ThrowOnSessions { get; set; }
    public Exception? ThrowOnForOwner { get; set; }
    public Exception? ThrowOnReadAll { get; set; }
    public Exception? ThrowOnGetItem { get; set; }
    public Exception? ThrowOnShokoRead { get; set; }

    /// <summary>Thrown by a save. The position is saved all the same when <see cref="SavesBeforeItThrows"/> is set.</summary>
    public Exception? ThrowOnPlexSave { get; set; }
    public Exception? ThrowOnShokoSave { get; set; }
    public bool SavesBeforeItThrows { get; set; }

    /// <summary>Plex takes a save and keeps the old position, but moves <c>lastViewedAt</c> an hour ahead.</summary>
    public bool PlexKeepsItsPosition { get; set; }

    /// <summary>How many reads of the item after a save still show the old position.</summary>
    public int SlowReads { get; set; }

    /// <summary>Runs at the start of every read of one item.</summary>
    public Action? OnGetItem { get; set; }

    /// <summary>Runs once all of Shoko's positions are read.</summary>
    public Action? OnReadAll { get; set; }

    /// <summary>Runs once a save has reached Plex or Shoko.</summary>
    public Action? OnSaved { get; set; }

    private Action? _pending;

    public Task<PlexItem?> GetItemAsync(string ratingKey, CancellationToken ct = default)
    {
        Calls.Add(nameof(GetItemAsync));
        OnGetItem?.Invoke();
        ct.ThrowIfCancellationRequested();
        if (ThrowOnGetItem is { } failure)
            throw failure;
        if (_pending is { } save && SlowReads-- <= 0)
        {
            save();
            _pending = null;
        }
        return Task.FromResult(plex.Items.Find(item => item.RatingKey == ratingKey));
    }

    /// <summary>Whether the account's history has a play of the item. While <c>null</c>, asking fails the test.</summary>
    public Func<string, long, bool>? HasPlay { get; set; }

    public Task<bool> HasPlayOfAsync(string ratingKey, long accountId, CancellationToken ct = default)
    {
        Calls.Add(nameof(HasPlayOfAsync));
        return HasPlay is { } answer
            ? Task.FromResult(answer(ratingKey, accountId))
            : throw new NotSupportedException("a run has the whole history");
    }

    public Task<bool> IsPlayingAsync(string ratingKey, CancellationToken ct = default)
    {
        Calls.Add(nameof(IsPlayingAsync));
        ct.ThrowIfCancellationRequested();
        return ThrowOnSessions is { } failure ? throw failure : Task.FromResult(Playing.Contains(ratingKey));
    }

    public Task<int?> GetPlayedThresholdAsync(CancellationToken ct = default)
    {
        Calls.Add(nameof(GetPlayedThresholdAsync));
        ct.ThrowIfCancellationRequested();
        return ThrowOnThreshold is { } failure ? throw failure : Task.FromResult(Threshold);
    }

    public Task SavePositionAsync(string ratingKey, long positionMs, long durationMs, CancellationToken ct = default)
    {
        Calls.Add(nameof(SavePositionAsync));
        PlexWrites.Add((ratingKey, positionMs));
        var now = clock.GetUtcNow();
        if (PlexKeepsItsPosition)
            Set(item => item with { LastViewedAt = now.AddHours(1) });
        else if (ThrowOnPlexSave is null || SavesBeforeItThrows)
            _pending = () => Set(item => item with { ViewOffsetMs = positionMs, LastViewedAt = now });
        OnSaved?.Invoke();
        return ThrowOnPlexSave is { } failure ? throw failure : Task.CompletedTask;

        void Set(Func<PlexItem, PlexItem> change)
        {
            var index = plex.Items.FindIndex(item => item.RatingKey == ratingKey);
            plex.Items[index] = change(plex.Items[index]);
        }
    }

    public IOwnerPositions ForOwner() => ThrowOnForOwner is { } failure ? throw failure : new Owner(this, OwnerUser);

    public ShokoPosition Read(int videoId, int shokoUserId) => throw new NotSupportedException("a run copies the owner's only");

    public Task<ShokoPosition> SaveAsync(int videoId, long positionMs, int shokoUserId) =>
        throw new NotSupportedException("a run copies the owner's only");

    /// <summary>One user's positions, whoever <see cref="OwnerUser"/> is later.</summary>
    private sealed class Owner(FakePositions all, int user) : IOwnerPositions
    {
        public int UserId => user;

        public IReadOnlyDictionary<int, ShokoPosition> ReadAll()
        {
            all.Calls.Add(nameof(ReadAll));
            if (all.ThrowOnReadAll is { } failure)
                throw failure;
            all.OnReadAll?.Invoke();
            return new Dictionary<int, ShokoPosition>(all.ShokoOf(user));
        }

        public ShokoPosition Read(int videoId)
        {
            all.Calls.Add(nameof(Read));
            if (all.ThrowOnShokoRead is { } failure)
                throw failure;
            return all.ShokoOf(user).GetValueOrDefault(videoId) ?? new ShokoPosition(0, null, false, false);
        }

        public Task<ShokoPosition> SaveAsync(int videoId, long positionMs)
        {
            all.Calls.Add(nameof(SaveAsync));
            all.ShokoWrites.Add((videoId, positionMs));
            if (all.ThrowOnShokoSave is null || all.SavesBeforeItThrows)
                all.ShokoOf(user)[videoId] = new ShokoPosition(positionMs, all.Now, false, false);
            all.OnSaved?.Invoke();
            return all.ThrowOnShokoSave is { } failure ? throw failure : Task.FromResult(all.ShokoOf(user)[videoId]);
        }
    }

    private DateTimeOffset Now => clock.GetUtcNow();

    public ShokoVideoEntry? GetFile(int videoId) => throw new NotSupportedException("a run reads every file at once");

    public int? FileAtPath(string shokoPath) => throw new NotSupportedException("a run matches through PathMatcher");
}

internal sealed class RunnerHarness : IDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _tmp = new();

    private readonly IShokoPositions _shokoPositions;

    /// <param name="shokoPositions">Makes the Shoko side of the positions; <see cref="Positions"/> without it.</param>
    public RunnerHarness(Func<FakeSettings, IShokoPositions>? shokoPositions = null)
    {
        Config = new PlexReconcilerConfig();
        Rules = new ReconcileRules
        {
            PlexSections = [4],
            PathMap = [new PathMapEntry("/plex", "/shoko")],
        };
        LedgerPath = _tmp.File("ledger.sqlite");
        ReportsPath = _tmp.File("reports");
        Settings = new FakeSettings(Config, Rules);
        Positions = new FakePositions(Plex, Clock);
        _shokoPositions = shokoPositions?.Invoke(Settings) ?? Positions;
        Open();
    }

    public PlexReconcilerConfig Config { get; }
    public ReconcileRules Rules { get; }

    /// <summary>The settings the runner reads: <see cref="Config"/> and <see cref="Rules"/>, with the double's hooks.</summary>
    public FakeSettings Settings { get; }
    public FakePlex Plex { get; } = new();
    public FakeShoko Shoko { get; } = new();
    public ManualTime Clock { get; } = new(Now);

    public FakePositions Positions { get; }

    /// <summary>What the runner logs.</summary>
    public CapturingLogger<ReconcileRunner> Log { get; } = new();

    /// <summary>What the runner's position sync logs.</summary>
    public CapturingLogger<PositionSync> PositionLog { get; } = new();
    public string LedgerPath { get; }
    public string ReportsPath { get; }
    public LedgerStore Ledger { get; private set; }
    public PositionStore PositionStore { get; private set; }
    public PositionSync PositionSync { get; private set; }

    /// <summary>The changes of Shoko's positions the plugin saw. A restart loses them.</summary>
    public SeenShokoPositions Seen { get; private set; }

    /// <summary>The copies for paired users. A restart loses them.</summary>
    public PairedCopies PairedCopies { get; private set; }
    public ReconcileRunner Runner { get; private set; }

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(Ledger), nameof(PositionStore), nameof(PositionSync), nameof(Seen), nameof(PairedCopies), nameof(Runner))]
    private void Open()
    {
        Ledger = new LedgerStore(LedgerPath);
        PositionStore = new PositionStore(Ledger, Clock);
        Seen = new SeenShokoPositions();
        PairedCopies = new PairedCopies();
        PositionSync = new PositionSync(
            Positions,
            _shokoPositions,
            Shoko,
            PositionStore,
            new PositionLookup(Plex, Positions, _shokoPositions, Clock),
            Seen,
            new PairedPositions(Positions, _shokoPositions, PairedCopies, Clock, PositionLog),
            Settings,
            Clock,
            PositionLog);
        Runner = new ReconcileRunner(
            Plex,
            Shoko,
            Shoko,
            Shoko,
            Shoko,
            Ledger,
            new ReportWriter(ReportsPath),
            Settings,
            Clock,
            Log,
            positions: PositionSync);
    }

    /// <summary>The ledger file is lost (a wiped data directory): later runs start from an empty one.</summary>
    public void LoseLedger()
    {
        Ledger.Dispose();
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(LedgerPath)!, Path.GetFileName(LedgerPath) + "*"))
            File.Delete(file);
        Open();
    }

    /// <summary>Raw (kind, status, before, after) ledger columns, in write order.</summary>
    public List<(string Kind, string Status, string? Before, string? After)> LedgerRows()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = LedgerPath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT kind, status, before, after FROM actions ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string?, string?)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    /// <summary>Changes the ledger file behind the store's back, the way a hand edit or a carried-over file would.</summary>
    public void ExecLedger(string sql)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = LedgerPath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static DateTimeOffset Ts(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    public static MyListSnapshotEntry Ml(int fid, int eid, string? viewed = null) =>
        new(fid, eid, 700, viewed is null ? null : Ts(viewed), "HDD", viewed is not null);

    public void AddFile(int shokoId, int fid, int eid, string path, string created = "2025-01-01T00:00:00+00:00") =>
        Shoko.Files[shokoId] = new ShokoVideoEntry(shokoId, fid, new[] { eid }, false, new[] { path }, Ts(created), 700, $"G{fid}");

    public void AddItem(string ratingKey, string path, int views = 0, string? last = null, string? title = null) =>
        AddItem(ratingKey, [path], views, last, title);

    public void AddItem(string ratingKey, string[] paths, int views = 0, string? last = null, string? title = null) =>
        Plex.Items.Add(new PlexItem(ratingKey, 4, paths, views, last is null ? null : Ts(last), title));

    public void AddPlay(string ratingKey, string when)
    {
        if (!Plex.History.TryGetValue(ratingKey, out var plays))
            Plex.History[ratingKey] = plays = [];
        plays.Add(Ts(when));
    }

    /// <summary>Pairs a Plex account with a Shoko user, and adds that user to Shoko.</summary>
    public void MapUser(long account = 20, string name = "partner", int shokoUser = 2)
    {
        Rules.UserMappings.Add(new UserMapping(account, name, shokoUser));
        Shoko.Users.Add(new ShokoUserInfo(shokoUser, $"shoko-{shokoUser}", IsAnidbUser: false));
    }

    /// <summary>A play of a mapped user's Plex account.</summary>
    public void AddUserPlay(string key, string when, long account = 20)
    {
        if (!Plex.AccountHistory.TryGetValue((account, key), out var plays))
            Plex.AccountHistory[(account, key)] = plays = [];
        plays.Add(Ts(when));
    }

    /// <summary>One new Plex watch of an unwatched episode: R2 for Shoko file 1.</summary>
    public void NewWatch(int shokoId = 1, int fid = 12345, int eid = 50, string key = "rk1", string play = "2026-02-10T20:00:00+00:00")
    {
        Shoko.MyList.Add(Ml(fid, eid));
        AddFile(shokoId, fid, eid, $"/shoko/a/e{shokoId}.mkv");
        AddItem(key, $"/plex/a/e{shokoId}.mkv", views: 1, last: play);
        AddPlay(key, play);
    }

    public Task<RunResult> Run(
        bool apply = true, int? limit = null, RunScope? scope = null, CancellationToken? ct = null, string? source = null) =>
        Runner.RunAsync(apply, limit, scope, ct ?? TestContext.Current.CancellationToken, source);

    /// <summary>The meta file published next to a run's CSV.</summary>
    public static RunMeta? Meta(RunResult result) => ReportWriter.LoadRunMeta(Path.ChangeExtension(result.ReportPath, ".json"));

    public static List<Dictionary<string, string>> Rows(RunResult result) => Csv.Read(result.ReportPath);

    public void Dispose()
    {
        Ledger.Dispose();
        _tmp.Dispose();
    }
}
