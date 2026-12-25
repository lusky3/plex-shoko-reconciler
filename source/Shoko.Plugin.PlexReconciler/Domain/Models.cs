using System.Globalization;

namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>One AniDB MyList entry as Shoko's MyList cache holds it.</summary>
/// <param name="Fid">AniDB file id; <c>null</c> for a generic entry (AniDB FileID 0, no file).</param>
/// <param name="MylistId">AniDB MyList id; <c>null</c> when unknown. Shoko's cache keeps one row per id.</param>
/// <param name="State">Informational only (reports): never used for decisions.</param>
public sealed record MyListSnapshotEntry(
    int? Fid,
    int? Eid,
    int? AnimeId,
    DateTimeOffset? ViewedAt,
    string State,
    bool IsViewed = false,
    ulong? MylistId = null);

/// <summary>What the MyList snapshot says about one AniDB file (report columns only, never decisions).</summary>
/// <param name="ViewedAt">Latest ViewedAt over the file's entries.</param>
public sealed record MyListFileState(string State, DateTimeOffset? ViewedAt, int? AnimeId);

/// <summary>One Shoko video (file) with what the planner needs to know about it.</summary>
/// <param name="VideoId">Shoko's internal file/video id (<c>file_id</c> in reports and the ledger).</param>
/// <param name="AniDBFileId">AniDB file id (<c>fid</c>), <c>null</c> when AniDB does not know the file.</param>
/// <param name="EpisodeIds">AniDB episode ids (<c>eids</c>) Shoko links the file to.</param>
/// <param name="ManualLink">The file was linked by hand instead of by its hash.</param>
/// <param name="CreatedAt">When Shoko imported the file.</param>
/// <param name="AnimeId">AniDB anime id (report only).</param>
/// <param name="ReleaseGroup">AniDB release group short name, else name (report only).</param>
public sealed record ShokoVideoEntry(
    int VideoId,
    int? AniDBFileId,
    EquatableArray<int> EpisodeIds,
    bool ManualLink,
    EquatableArray<string> AbsolutePaths,
    DateTimeOffset? CreatedAt = null,
    int? AnimeId = null,
    string? ReleaseGroup = null);

/// <summary>Shoko's current watched state of one file for the reconciled user.</summary>
public sealed record ShokoUserStats(int WatchedCount, DateTimeOffset? LastWatchedAt)
{
    public bool Watched => LastWatchedAt is not null || WatchedCount > 0;
}

/// <summary>Where one user stopped in one Shoko file.</summary>
/// <param name="PositionMs">0 when there is no position.</param>
/// <param name="LastUpdatedAt">
/// When the user's data for the file was last saved, for any reason; <c>null</c> when there is none.
/// </param>
/// <param name="OwnTimeline">
/// The position is on a timeline that another plugin declared, not on the file's own, so it means nothing in Plex.
/// </param>
public sealed record ShokoPosition(long PositionMs, DateTimeOffset? LastUpdatedAt, bool Watched, bool OwnTimeline);

/// <summary>An episode Shoko has as watched for a user, by AniDB episode id.</summary>
/// <param name="When">When it was last played; <c>null</c> when Shoko has no date.</param>
public sealed record EpisodeWatch(int Eid, DateTimeOffset? When);

/// <summary>Everything Shoko has as watched data for one user.</summary>
/// <param name="ByVideo">The user's record of each file that has one, by Shoko file id.</param>
/// <param name="Episodes">The episodes Shoko says the user has watched.</param>
public sealed record ShokoUserWatches(
    IReadOnlyDictionary<int, ShokoUserStats> ByVideo,
    IReadOnlyList<EpisodeWatch> Episodes);

/// <summary>One Plex library item (an episode or a film) with every file path of its media parts.</summary>
/// <param name="Title">
/// Report only: what a person calls the item (see <see cref="DisplayTitle"/> and <see cref="FilmTitle"/>), or null
/// when Plex sent nothing usable. It comes from Plex metadata, so treat it as untrusted text.
/// </param>
/// <param name="ViewOffsetMs">The resume position, 0 without one and null when Plex sent one that can't be read.</param>
/// <param name="DurationMs">0 when it is missing or can't be read.</param>
public sealed record PlexItem(
    string RatingKey,
    int Section,
    EquatableArray<string> Paths,
    int ViewCount,
    DateTimeOffset? LastViewedAt,
    string? Title = null,
    bool IsFilm = false,
    long? ViewOffsetMs = 0,
    long DurationMs = 0)
{
    /// <summary>
    /// Where the first credits marker starts, 0 when that can't be read, so that every position is past it, and
    /// <c>null</c> without one. Only a read of one item asks for markers.
    /// </summary>
    public long? FirstCreditsMs { get; init; }

    /// <summary>
    /// <c>Show S01E05 Episode title</c>, leaving out whatever is missing: <c>Show E05</c>, <c>S01E05 Episode title</c>,
    /// just the episode title. Null when nothing is known.
    /// </summary>
    public static string? DisplayTitle(string? show, int? season, int? episode, string? title)
    {
        var code = Numbered('S', season) + Numbered('E', episode);
        var text = string.Join(' ', new[] { show?.Trim(), code, title?.Trim() }.Where(part => !string.IsNullOrEmpty(part)));
        return text.Length == 0 ? null : text;
    }

    /// <summary><c>Film (1988)</c>, or just the title when the year is missing or 0. Null without a title.</summary>
    public static string? FilmTitle(string? title, int? year)
    {
        var name = title?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;
        return year is > 0 ? string.Create(CultureInfo.InvariantCulture, $"{name} ({year})") : name;
    }

    private static string Numbered(char prefix, int? number) =>
        number is { } n ? prefix + n.ToString("D2", CultureInfo.InvariantCulture) : "";
}

public enum Rule
{
    /// <summary>AniDB episode watched: mark the Plex item played.</summary>
    R1,

    /// <summary>New watch: record it on that exact Shoko file.</summary>
    R2,

    /// <summary>Re-watch with a different release.</summary>
    R3,

    /// <summary>Ambiguity: report only.</summary>
    R4,

    /// <summary>A resume position that differs between Plex and Shoko.</summary>
    R5,
}

/// <summary>
/// Outcome of one action in a run (CSV <c>status</c> column). The ledger holds Applied and Failed rows, plus
/// Pending for an R1 whose scrobble was sent but whose result never got recorded (a crash in between).
/// </summary>
/// <remarks>
/// Numbered from 1 so that <c>default(Status)</c> is no member: a status that was never set cannot read as
/// <see cref="Applied"/>. Only the <see cref="Wire"/> strings are stored, never these numbers.
/// </remarks>
public enum Status
{
    Applied = 1,
    Failed,
    DryRun,
    Reported,
    Capped,
    Skipped,
    SkippedLedger,

    /// <summary>Ledger only: an R1 row written before its scrobble is sent, finished right after.</summary>
    Pending,
}

public enum R2bPolicy
{
    Record,
    Ignore,
}

public enum SnapshotState
{
    Ok,
    Stale,
    Unavailable,
}

public enum ActionKind
{
    MarkPlexPlayed,
    SetFileWatched,
    Report,

    /// <summary>Kept in <see cref="Storage.PositionStore"/>, never in the ledger's list of writes.</summary>
    CopyPosition,
}

/// <summary>The string forms of the enums, as they appear in reports, run meta files and the ledger.</summary>
public static class Wire
{
    public static string Value(this Rule rule) => rule switch
    {
        Rule.R1 => "R1",
        Rule.R2 => "R2",
        Rule.R3 => "R3",
        Rule.R4 => "R4",
        Rule.R5 => "R5",
        _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, null),
    };

    /// <summary>
    /// The current name of a rule text read from a ledger or a report CSV. The re-watch rule was called <c>R2b</c> before
    /// 0.1.0-rc.6, in PXAR and in older ledgers and reports, and those rows still read as R3. Other texts pass through.
    /// </summary>
    public static string CurrentRuleName(string rule) => rule == "R2b" ? Rule.R3.Value() : rule;

    public static string Value(this Status status) => status switch
    {
        Status.Applied => "applied",
        Status.Failed => "failed",
        Status.DryRun => "dry_run",
        Status.Reported => "reported",
        Status.Capped => "capped",
        Status.Skipped => "skipped",
        Status.SkippedLedger => "skipped_ledger",
        Status.Pending => "pending",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static string Value(this R2bPolicy policy) => policy switch
    {
        R2bPolicy.Record => "record",
        R2bPolicy.Ignore => "ignore",
        _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, null),
    };

    public static string Value(this SnapshotState state) => state switch
    {
        SnapshotState.Ok => "ok",
        SnapshotState.Stale => "stale",
        SnapshotState.Unavailable => "unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>
    /// The ledger <c>kind</c> of a mapped user's file watch. It differs from the owner's, so queries that select the
    /// owner's rows by kind, including those of rc.7 after a downgrade, never take such a row for the owner's watch.
    /// </summary>
    public const string UserSetWatched = "set_user_file_watched";

    /// <summary>The <c>kind</c> the ledger stores for a write.</summary>
    /// <exception cref="ArgumentException">A mapped user's action is anything but a file watch.</exception>
    public static string LedgerKind(this ReconcileAction action) => action switch
    {
        { User: null } => action.Kind.Value(),
        { Kind: ActionKind.SetFileWatched } => UserSetWatched,
        _ => throw new ArgumentException($"a mapped user's ledger row can only be a file watch, not {action.Kind}", nameof(action)),
    };

    public static string Value(this ActionKind kind) => kind switch
    {
        ActionKind.MarkPlexPlayed => "mark_plex_played",
        ActionKind.SetFileWatched => "set_file_watched",
        ActionKind.Report => "report",
        ActionKind.CopyPosition => "copy_position",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}

/// <summary>A Plex account other than the owner's, paired with a Shoko user.</summary>
/// <param name="PlexAccountId">The server's Plex account id.</param>
/// <param name="Name">
/// Display only: the Plex account name, with the account id where the name does not say whose it is (untrusted text,
/// personal data, never logged).
/// </param>
/// <param name="ShokoUserId">The Shoko user this account's plays are saved for.</param>
public sealed record SyncUser(long PlexAccountId, string Name, int ShokoUserId)
{
    /// <summary>What the pages call the Plex owner, whose rows name no user.</summary>
    public const string OwnerName = "owner";

    /// <summary>
    /// What reports and pages call a mapped user: the account name, or the account id when there is none, so that
    /// such a row is never read as the owner's.
    /// </summary>
    public static string Label(long plexAccountId, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? "Plex account " + plexAccountId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : name;

    /// <summary>The ids only: a record that ends up in a log must not name the person.</summary>
    public override string ToString() => $"SyncUser {{ PlexAccountId = {PlexAccountId}, ShokoUserId = {ShokoUserId} }}";
}

/// <summary>One planned action of a run.</summary>
/// <param name="DependsOnFileId">
/// An R3 whose episode counts as watched only because of an R2 planned in this same run: it may run only once this
/// run has applied that R2 (this Shoko file id).
/// </param>
/// <param name="MatchedPath">
/// SETs only: the Shoko absolute path the Plex path matched exactly. The pre-write re-check fails (shoko_changed) if
/// the file no longer has it, e.g. another release replaced the file at that path.
/// </param>
/// <param name="AnimeId">Report only: AniDB anime id of the file, as Shoko knows it.</param>
/// <param name="ReleaseGroup">Report only: release group of the file, as Shoko knows it.</param>
/// <param name="PlexViewCount">Audit only: the Plex item's viewCount when the action was planned.</param>
/// <param name="SourceRatingKeys">
/// SETs only: every Plex item that planned a SET for this file, sorted. Several items can map to one file; the
/// earliest date wins, so a run scoped to any of these items must act on this one merged SET.
/// </param>
/// <param name="Title">Report only: the display title of the Plex item (untrusted text from Plex metadata).</param>
/// <param name="Path">
/// Report only: the file the action is about. The Shoko path the Plex item matched when the action names a Shoko
/// file, else the first path of the Plex item.
/// </param>
/// <param name="ManualLink">SETs only: the file is a manual link with no AniDB file id, so AniDB gets an episode entry.</param>
/// <param name="User">The mapped user the action is for; <c>null</c> for the owner.</param>
public sealed record ReconcileAction(
    ActionKind Kind,
    Rule Rule,
    string? RatingKey,
    int? FileId,
    int? Fid,
    EquatableArray<int> Eids,
    DateTimeOffset? When,
    string Reason,
    int? DependsOnFileId = null,
    string? MatchedPath = null,
    int? AnimeId = null,
    string? ReleaseGroup = null,
    int? PlexViewCount = null,
    EquatableArray<string> SourceRatingKeys = default,
    string? Title = null,
    string? Path = null,
    bool ManualLink = false,
    SyncUser? User = null);

/// <summary>A watch the reconciler wrote (or is about to write) that the MyList snapshot may not show yet.</summary>
public sealed record PendingWatch(int FileId, int? Fid, EquatableArray<int> Eids, DateTimeOffset When);

/// <summary>
/// What happened to one planned action in a run (one CSV row). Writes also carry the audit state before the write
/// and the state written (ledger <c>before</c>/<c>after</c>).
/// </summary>
public sealed record Outcome(
    ReconcileAction Action,
    Status Status,
    string Detail = "",
    IReadOnlyDictionary<string, object?>? Before = null,
    IReadOnlyDictionary<string, object?>? After = null);

/// <summary>
/// <c>&lt;run_id&gt;.json</c> next to the CSV: what the CSV rows alone can't tell. The web UI reads it; nothing else
/// depends on it. <see cref="Full"/> is false for a run scoped to some Plex items (a trigger), whose report lists
/// only those items; <see cref="Rules"/>/<see cref="FileId"/> limit writes only, so their reports still list
/// everything.
/// </summary>
/// <param name="Mode"><c>apply</c> or <c>plan</c>.</param>
/// <param name="Snapshot">A <see cref="SnapshotState"/> wire value.</param>
/// <param name="Source">
/// What started the run, as the caller named it: one of the <see cref="RunSources"/> values for a run the plugin
/// started itself. Null when the caller did not say, and for runs recorded before the field existed.
/// </param>
/// <param name="MylistRows">How many MyList rows the run read; null when not recorded.</param>
/// <param name="MylistIds">
/// How many distinct MyList ids those rows had. More rows than ids means a full AniDB read (one row per episode of a
/// file); equal means Shoko's cache (one row per id). Null when not recorded.
/// </param>
/// <param name="NoLibraryRead">
/// Whether the run read none of the selected libraries (<c>no_library_read</c>). False for runs recorded before the
/// field existed.
/// </param>
public sealed record RunMeta(
    string RunId,
    string Mode,
    bool Full,
    string Snapshot,
    EquatableArray<string>? Rules = null,
    int? FileId = null,
    string? Source = null,
    int? MylistRows = null,
    int? MylistIds = null,
    bool NoLibraryRead = false);

/// <summary>
/// What can ask for a run. The values are stored in run meta files and returned by the run API, so they never change.
/// </summary>
public static class RunSources
{
    /// <summary>The poll timer.</summary>
    public const string Poll = "poll";

    /// <summary>A file was marked watched in Shoko.</summary>
    public const string ShokoEvent = "shoko_event";

    /// <summary>A Plex webhook scrobble.</summary>
    public const string PlexWebhook = "plex_webhook";

    /// <summary><c>/pxar/trigger</c>, authorised by the webhook token.</summary>
    public const string TriggerToken = "trigger_token";

    /// <summary><c>/pxar/trigger</c>, authorised by a Shoko admin.</summary>
    public const string TriggerApiKey = "trigger_api_key";

    /// <summary>A button on the admin pages.</summary>
    public const string WebUi = "web_ui";

    /// <summary>Run now on one of the plugin's Shoko scheduled actions.</summary>
    public const string ScheduledAction = "scheduled_action";

    /// <summary>
    /// The worker checks again items that a webhook or token trigger named and that Plex had not played yet. A
    /// re-check never starts another re-check of its own; it only continues the attempts of the keys it carries.
    /// </summary>
    public const string Recheck = "recheck";

    /// <summary>A "Sync with Plex" action started from Shoko, scoped to the episodes of a series, episode or file.</summary>
    public const string QuickAction = "quick_action";
}

/// <summary>Timestamps as the Python reference implementation writes them (<c>datetime.isoformat()</c> in UTC).</summary>
public static class IsoTime
{
    /// <summary><c>2026-01-01T00:00:00+00:00</c>, with <c>.ffffff</c> only when there are sub-second digits; "" for null.</summary>
    public static string Utc(DateTimeOffset? value)
    {
        if (value is not { } v)
            return "";
        var utc = v.UtcDateTime;
        var micros = utc.Ticks % TimeSpan.TicksPerSecond / 10;
        var fraction = micros == 0 ? "" : "." + micros.ToString("D6", CultureInfo.InvariantCulture);
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + fraction + "+00:00";
    }

    /// <summary>Parses an ISO 8601 timestamp; one without an offset is taken as UTC.</summary>
    public static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
