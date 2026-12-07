using Microsoft.Extensions.Logging.Abstractions;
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

internal sealed class FakeSettings(PlexReconcilerConfig config) : IReconcileSettings
{
    public PlexReconcilerConfig Current => config;

    public void Update(Action<PlexReconcilerConfig> change) => change(config);
}

/// <summary>Plex double: items and history in, scrobbles out. <see cref="OnScrobble"/> runs before the scrobble lands.</summary>
internal sealed class FakePlex : IPlexClient
{
    public List<PlexItem> Items { get; } = [];
    public Dictionary<string, List<DateTimeOffset>> History { get; } = [];
    public List<string> Scrobbles { get; } = [];
    public HashSet<string> FailFor { get; } = [];
    public Dictionary<string, Exception> ThrowFor { get; } = [];
    public Action<string>? OnScrobble { get; set; }
    public int Reads { get; private set; }

    public Task<IReadOnlyList<PlexSection>> GetSectionsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PlexSection>>([]);

    public Task<IReadOnlyList<PlexItem>> ListEpisodesAsync(int section, CancellationToken ct)
    {
        Reads++;
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<PlexItem>>(Items.Where(i => i.Section == section).ToList());
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>> GetHistoryAsync(int section, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>>(
            History.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<DateTimeOffset>)kv.Value));

    public Task MarkPlayedAsync(string ratingKey, CancellationToken ct)
    {
        OnScrobble?.Invoke(ratingKey);
        if (FailFor.Contains(ratingKey))
            throw new PlexException("scrobble failed");
        if (ThrowFor.TryGetValue(ratingKey, out var unexpected))
            throw unexpected;
        Scrobbles.Add(ratingKey);
        return Task.CompletedTask;
    }
}

/// <summary>Shoko double: the snapshot the run reads, the live videos the pre-write check reads, and the user stats.</summary>
internal sealed class FakeShoko : IShokoSnapshotReader, IShokoWatchWriter
{
    public Dictionary<int, ShokoVideoEntry> Files { get; } = [];
    public Dictionary<int, ShokoVideoEntry> Live { get; } = [];
    public List<MyListSnapshotEntry> MyList { get; set; } = [];
    public bool Fresh { get; set; } = true;
    public bool Unavailable { get; set; }
    public Dictionary<int, ShokoUserStats> Stats { get; } = [];
    public List<(int FileId, DateTimeOffset When)> Writes { get; } = [];
    public Action<int>? OnWrite { get; set; }
    public HashSet<int> GoneAfterRead { get; } = [];

    /// <summary>Per file id: an exception the named call throws in place of its normal result.</summary>
    public Dictionary<int, Exception> ThrowOnGetVideo { get; } = [];
    public Dictionary<int, Exception> ThrowOnReadStats { get; } = [];
    public Dictionary<int, Exception> ThrowOnWrite { get; } = [];

    public Task<ShokoSnapshot> ReadAsync(CancellationToken ct)
    {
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

    public ShokoUserStats ReadStats(int videoId)
    {
        if (ThrowOnReadStats.TryGetValue(videoId, out var unexpected))
            throw unexpected;
        return Stats.GetValueOrDefault(videoId) ?? new ShokoUserStats(0, null);
    }

    public Task WriteWatchedAsync(int videoId, DateTimeOffset when, CancellationToken ct)
    {
        OnWrite?.Invoke(videoId);
        if (ThrowOnWrite.TryGetValue(videoId, out var unexpected))
            throw unexpected;
        Writes.Add((videoId, ShokoWatchWriter.TruncateToSeconds(when)));
        return Task.CompletedTask;
    }
}

internal sealed class RunnerHarness : IDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _tmp = new();

    public RunnerHarness()
    {
        Config = new PlexReconcilerConfig
        {
            PlexSections = [4],
            PathMap = [new PathMapEntry("/plex", "/shoko")],
        };
        LedgerPath = _tmp.File("ledger.sqlite");
        Ledger = new LedgerStore(LedgerPath);
        ReportsPath = _tmp.File("reports");
        Runner = new ReconcileRunner(
            Plex,
            Shoko,
            Shoko,
            Ledger,
            new ReportWriter(ReportsPath),
            new FakeSettings(Config),
            new FixedTime(Now),
            NullLogger<ReconcileRunner>.Instance);
    }

    public PlexReconcilerConfig Config { get; }
    public FakePlex Plex { get; } = new();
    public FakeShoko Shoko { get; } = new();
    public string LedgerPath { get; }
    public string ReportsPath { get; }
    public LedgerStore Ledger { get; }
    public ReconcileRunner Runner { get; }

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

    public static DateTimeOffset Ts(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    public static MyListSnapshotEntry Ml(int fid, int eid, string? viewed = null) =>
        new(fid, eid, 700, viewed is null ? null : Ts(viewed), "HDD", viewed is not null);

    public void AddFile(int shokoId, int fid, int eid, string path, string created = "2025-01-01T00:00:00+00:00") =>
        Shoko.Files[shokoId] = new ShokoVideoEntry(shokoId, fid, new[] { eid }, false, new[] { path }, Ts(created), 700, $"G{fid}");

    public void AddItem(string ratingKey, string path, int views = 0, string? last = null) =>
        Plex.Items.Add(new PlexItem(ratingKey, 4, new[] { path }, views, last is null ? null : Ts(last)));

    public void AddPlay(string ratingKey, string when)
    {
        if (!Plex.History.TryGetValue(ratingKey, out var plays))
            Plex.History[ratingKey] = plays = [];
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

    public Task<RunResult> Run(bool apply = true, int? limit = null, RunScope? scope = null, CancellationToken? ct = null) =>
        Runner.RunAsync(apply, limit, scope, ct ?? TestContext.Current.CancellationToken);

    public static List<Dictionary<string, string>> Rows(RunResult result) => Csv.Read(result.ReportPath);

    public void Dispose()
    {
        Ledger.Dispose();
        _tmp.Dispose();
    }
}
