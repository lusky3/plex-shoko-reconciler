using System.Globalization;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>What a run hands on for the owner's resume positions.</summary>
/// <param name="Played">The items the owner has a play of in Plex's history, by rating key.</param>
/// <param name="HeldKeys">The items the same run marks or writes a watch for, or plans to. Their positions wait.</param>
/// <param name="Server">The Plex address the items were read from; what is stored belongs to it.</param>
/// <param name="Budget">How many writes the run may still make.</param>
/// <param name="PlexServerChanged">Whether the settings now name another Plex server or token.</param>
/// <param name="Unconfirmed">Whether nothing is written for an action until a movie library is confirmed.</param>
/// <param name="ShokoChangedAt">
/// When the plugin saw the file's position in Shoko change to the given one. Without it, Shoko is never certainly newer.
/// </param>
public sealed record PositionRun(
    IReadOnlyList<PlexItem> Items,
    IReadOnlySet<string> Played,
    IReadOnlySet<string> HeldKeys,
    PathMatcher Matcher,
    IReadOnlyList<PathMapEntry> PathMap,
    string Server,
    bool Apply,
    int Budget,
    Func<bool> PlexServerChanged,
    Func<ReconcileAction, bool> Unconfirmed,
    Func<int, long, DateTimeOffset?>? ShokoChangedAt = null);

/// <summary>
/// Copies the owner's resume positions between Plex and Shoko (<c>specs/resume-position.md</c>).
/// <see cref="PositionPlanner"/> decides; this class reads both sides again before a write, writes, looks whether Plex
/// saved it, and stores what the next decision needs.
/// <para>
/// A position that wins and is not copied, for whatever reason, must not lose to the other side's old one later. So the
/// losing side's position is stored and the winner's stays as it was stored (W-5): the winner is then the side that
/// changed, and the next run tries again. Only a dry run and a film of an unconfirmed library store nothing.
/// </para>
/// <para>
/// The token is the graceful-stop signal, as for the run's other writes: once it is cancelled nothing more is asked or
/// written, and what would have been copied is listed as <c>skipped/shutdown</c>. A write in flight completes and its
/// result is stored. When it is cancelled before Shoko's positions are read, nothing is listed. When it is cancelled
/// before Plex's played threshold is read, a position that would go to Plex is not listed either: whether it is past
/// the threshold is not known. A failing ledger throws. When that happens at a copy, its row is listed first.
/// </para>
/// </summary>
public sealed class PositionSync(
    IPlexPositions plex, IShokoPositions shoko, PositionStore store, TimeProvider time, ILogger<PositionSync> logger)
{
    /// <summary>After this many positions in a row that Plex did not save, a run writes no more to Plex.</summary>
    private const int MaxUnsavedInARow = 2;

    /// <summary>
    /// After this many items in a row that could not be read again, a run asks Plex nothing more: each request to a
    /// server that hangs takes the whole timeout.
    /// </summary>
    private const int MaxFailedReadsInARow = 2;

    /// <summary>How long to wait before each look at whether Plex saved a position.</summary>
    private static readonly TimeSpan[] ReadBackDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)];

    /// <summary>Adds each outcome to <paramref name="outcomes"/> as it is decided, so a failure keeps the earlier ones.</summary>
    public Task RunAsync(PositionRun run, List<Outcome> outcomes, CancellationToken stop) =>
        new Pass(plex, shoko, store, time, logger, run, outcomes, stop).RunAsync();

    /// <summary>An item and its one Shoko file, with the positions one decision is about.</summary>
    /// <param name="Path">The file's path as Shoko spells it.</param>
    private sealed record Pair(PlexItem Item, ShokoVideoEntry File, string Path, ShokoPosition Shoko, StoredPosition? Stored)
    {
        public string Key => Item.RatingKey;

        public int FileId => File.VideoId;

        public long PlexMs => Item.ViewOffsetMs;

        public long ShokoMs => Shoko.PositionMs;
    }

    /// <summary>What became of one copy.</summary>
    /// <param name="Detail">A reason or an error; empty when the position was copied.</param>
    /// <param name="TargetMs">After a copy: what the written side holds.</param>
    /// <param name="Moved">After <c>position_changed</c>: the pair as it is now, if it can still be decided on.</param>
    private sealed record Result(Status Status, string Detail = "", long TargetMs = 0, Pair? Moved = null);

    private sealed class Pass(
        IPlexPositions plex,
        IShokoPositions shoko,
        PositionStore store,
        TimeProvider time,
        ILogger logger,
        PositionRun run,
        List<Outcome> outcomes,
        CancellationToken stop)
    {
        private int _budget = run.Budget;
        private int _unsavedInARow;
        private int _failedReadsInARow;
        private bool _serverChanged;
        private bool _sessionsUnreadable;
        private bool _thresholdAsked;
        private int? _threshold;

        public async Task RunAsync()
        {
            var candidates = Candidates();
            if (candidates.Count == 0 || stop.IsCancellationRequested)
                return;
            IReadOnlyDictionary<int, ShokoPosition> positions;
            try
            {
                positions = shoko.ReadAll();
            }
            catch (Exception ex)
            {
                if (!IsStop(ex))
                    ReportUnreadable(ErrorOf(ex));
                return;
            }

            var rows = store.All(run.Server);
            foreach (var (item, file, path) in candidates)
            {
                var position = positions.GetValueOrDefault(file.VideoId) ?? new ShokoPosition(0, null, false, false);
                if (!position.Watched && !position.OwnTimeline)
                    await HandleAsync(new Pair(item, file, path, position, rows.GetValueOrDefault(item.RatingKey)?.StoredFor(file.VideoId))).ConfigureAwait(false);
            }
        }

        /// <summary>The items nobody has played whose paths are all one Shoko file that no other item uses (I-1, I-2).</summary>
        private List<(PlexItem Item, ShokoVideoEntry File, string Path)> Candidates()
        {
            var index = new PlexFileIndex(run.Items, run.PathMap);
            var found = new List<(PlexItem, ShokoVideoEntry, string)>();
            foreach (var item in run.Items)
            {
                if (item.ViewCount > 0 || run.Played.Contains(item.RatingKey) || run.HeldKeys.Contains(item.RatingKey))
                    continue;
                var matches = item.Paths.Select(run.Matcher.Lookup).ToList();
                if (matches.FirstOrDefault() is Match { Path: { } path, File: var file }
                    && matches.TrueForAll(match => match is Match { Path: not null } other && other.File.VideoId == file.VideoId)
                    && file.AbsolutePaths.SelectMany(index.ItemsAt).All(user => user.RatingKey == item.RatingKey))
                {
                    found.Add((item, file, path));
                }
            }
            return found;
        }

        private async Task HandleAsync(Pair pair)
        {
            var verdict = await DecideAsync(pair).ConfigureAwait(false);
            if (verdict is PositionVerdict.ToShoko or PositionVerdict.ToPlex)
                await CopyAsync(pair, verdict).ConfigureAwait(false);
            else if (verdict == PositionVerdict.Conflict)
                await ConflictAsync(pair).ConfigureAwait(false);
            else if (Stores(pair, verdict))
                Keep(pair, verdict);
        }

        /// <summary>The threshold is asked for only when one side wins: no other verdict depends on it.</summary>
        private async Task<PositionVerdict> DecideAsync(Pair pair)
        {
            var verdict = Decide(null);
            return verdict is PositionVerdict.Nothing or PositionVerdict.Store or PositionVerdict.Conflict
                ? verdict
                : Decide(await ThresholdAsync().ConfigureAwait(false));

            PositionVerdict Decide(int? threshold) => PositionPlanner.Decide(
                new PlexSide(pair.PlexMs, pair.Item.DurationMs, pair.Item.LastViewedAt),
                new ShokoSide(pair.ShokoMs, pair.Shoko.LastUpdatedAt, run.ShokoChangedAt?.Invoke(pair.FileId, pair.ShokoMs)),
                pair.Stored,
                threshold);
        }

        private async Task<int?> ThresholdAsync()
        {
            // No write follows any more, so the usual threshold will do to list what would have been copied.
            if (!_thresholdAsked && PlexIsGivenUp)
                return PositionPlanner.FallbackThreshold;
            if (_thresholdAsked || stop.IsCancellationRequested)
                return _threshold;
            _thresholdAsked = true;
            var error = "the server gives none";
            try
            {
                _threshold = await plex.GetPlayedThresholdAsync(stop).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (IsStop(ex))
                    return null;
                error = ErrorOf(ex);
            }
            if (_threshold is null)
                logger.LogWarning("Plex's played threshold is not known ({Error}); no resume position is written to Plex in this run", error);
            return _threshold;
        }

        // ---- a copy ----------------------------------------------------------------------------------------------

        private async Task CopyAsync(Pair pair, PositionVerdict verdict)
        {
            var action = Row(pair, ActionKind.CopyPosition, verdict == PositionVerdict.ToPlex ? Reasons.PositionShokoNewer : Reasons.PositionPlexNewer);
            var unconfirmed = run.Unconfirmed(action);
            var result = unconfirmed ? new Result(Status.Skipped, Reasons.LibraryNotConfirmed)
                : !run.Apply ? new Result(Status.DryRun)
                : WithoutWrite(verdict) ?? await WriteAsync(pair, verdict).ConfigureAwait(false);
            if (result.Status is Status.Applied or Status.Failed)
                _budget--;
            try
            {
                if (run.Apply && !unconfirmed)
                    await StoreAsync(pair, verdict, result).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The ledger failed. The row still says what happened to Plex or Shoko.
                outcomes.Add(Listed(action, pair, result.Status, result.Status == Status.Applied ? Reasons.LedgerWriteFailed : result.Detail));
                throw;
            }
            outcomes.Add(Listed(action, pair, result.Status, result.Detail));
        }

        /// <summary>Why nothing is asked or written for a copy, or <c>null</c> when it should be tried.</summary>
        private Result? WithoutWrite(PositionVerdict verdict)
        {
            if (stop.IsCancellationRequested)
                return new Result(Status.Skipped, Reasons.Shutdown);
            if (_budget <= 0)
                return new Result(Status.Capped);
            // For a write to Shoko too: Plex is read again before it, and that would be the other server.
            if (ServerChanged())
                return new Result(Status.Skipped, Reasons.PlexServerChanged);
            if (PlexIsGivenUp)
                return new Result(Status.Skipped, Reasons.PositionPlexUnknown);
            if (verdict != PositionVerdict.ToPlex)
                return null;
            if (_unsavedInARow >= MaxUnsavedInARow)
                return new Result(Status.Skipped, Reasons.PositionNotSaved);
            return _sessionsUnreadable ? new Result(Status.Skipped, Reasons.PositionPlexUnknown) : null;
        }

        private async Task<Result> WriteAsync(Pair pair, PositionVerdict verdict)
        {
            var problem = await CheckAsync(pair, verdict).ConfigureAwait(false);
            // Asked after the reads and right before the write: what another server answered says nothing.
            if (ServerChanged())
                return new Result(Status.Skipped, Reasons.PlexServerChanged);
            if (problem is not null)
                return problem;
            if (stop.IsCancellationRequested)
                return new Result(Status.Skipped, Reasons.Shutdown);
            return verdict == PositionVerdict.ToPlex
                ? await SaveToPlexAsync(pair).ConfigureAwait(false)
                : await SaveToShokoAsync(pair).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads both sides again (A-1), and for a write to Plex what is being played (A-2). The sides come last, so
        /// that as little time as possible passes before the write. Null when nothing speaks against it.
        /// </summary>
        private async Task<Result?> CheckAsync(Pair pair, PositionVerdict verdict)
        {
            if (verdict == PositionVerdict.ToPlex)
            {
                try
                {
                    if (await plex.IsPlayingAsync(pair.Key, stop).ConfigureAwait(false))
                        return new Result(Status.Skipped, Reasons.PositionPlaying);
                }
                catch (Exception ex)
                {
                    if (IsStop(ex))
                        return new Result(Status.Skipped, Reasons.Shutdown);
                    _sessionsUnreadable = true;
                    logger.LogWarning("Plex did not say what is being played ({Error}); no resume position is written to Plex in this run", ErrorOf(ex));
                    return new Result(Status.Skipped, Reasons.PositionPlexUnknown);
                }
            }
            try
            {
                var now = await ReadAgainAsync(pair).ConfigureAwait(false);
                // The verdict is compared too: a new time can make it uncertain which side is newer.
                return now is not null
                    && PositionPlanner.Same(now.PlexMs, pair.PlexMs)
                    && PositionPlanner.Same(now.ShokoMs, pair.ShokoMs)
                    && await DecideAsync(now).ConfigureAwait(false) == verdict
                    ? null
                    : new Result(Status.Skipped, Reasons.PositionChanged, Moved: now);
            }
            catch (Exception ex)
            {
                return Failure(pair, ex);
            }
        }

        /// <summary>Both sides as they are now; <c>null</c> when the item is gone, watched or no longer this file.</summary>
        private async Task<Pair?> ReadAgainAsync(Pair pair)
        {
            PlexItem? item;
            try
            {
                item = await plex.GetItemAsync(pair.Key, stop).ConfigureAwait(false);
                _failedReadsInARow = 0;
            }
            catch (Exception ex) when (!IsStop(ex))
            {
                _failedReadsInARow++;
                if (PlexIsGivenUp)
                    logger.LogWarning("Plex did not answer for {Count} items in a row; no further resume position is copied in this run", _failedReadsInARow);
                throw;
            }
            var position = shoko.Read(pair.FileId);
            return item is null || item.ViewCount > 0 || item.Paths != pair.Item.Paths || position.Watched || position.OwnTimeline
                ? null
                : pair with { Item = item, Shoko = position };
        }

        private bool PlexIsGivenUp => _failedReadsInARow >= MaxFailedReadsInARow;

        // Neither save gets the stop token: once started, a write completes and its result is stored.
        private async Task<Result> SaveToShokoAsync(Pair pair)
        {
            try
            {
                var saved = await shoko.SaveAsync(pair.FileId, pair.PlexMs).ConfigureAwait(false);
                return new Result(Status.Applied, TargetMs: saved.PositionMs);
            }
            catch (Exception ex)
            {
                return ShokoHolds(pair) is { } held ? new Result(Status.Applied, TargetMs: held) : Failure(pair, ex);
            }
        }

        /// <summary>After a save that threw: Shoko's position, if it is the copied one all the same.</summary>
        private long? ShokoHolds(Pair pair)
        {
            try
            {
                var held = shoko.Read(pair.FileId).PositionMs;
                return PositionPlanner.Same(held, pair.PlexMs) ? held : null;
            }
            catch (Exception)
            {
                return null; // the failure of the save is the one to report
            }
        }

        private async Task<Result> SaveToPlexAsync(Pair pair)
        {
            var failure = new Result(Status.Failed, Reasons.PositionNotSaved);
            try
            {
                await plex.SavePositionAsync(pair.Key, pair.ShokoMs, pair.Item.DurationMs, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = Failure(pair, ex);
            }
            if (await PlexShowsAsync(pair).ConfigureAwait(false))
            {
                _unsavedInARow = 0;
                return new Result(Status.Applied, TargetMs: pair.ShokoMs);
            }
            _unsavedInARow++;
            return failure;
        }

        /// <summary>Whether Plex shows the copied position (A-6). A stop ends the waiting, not the look that follows it.</summary>
        private async Task<bool> PlexShowsAsync(Pair pair)
        {
            foreach (var delay in ReadBackDelays)
            {
                if (delay != ReadBackDelays[0] && stop.IsCancellationRequested)
                    return false;
                try
                {
                    await Task.Delay(delay, time, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // look right away
                }
                try
                {
                    var item = await plex.GetItemAsync(pair.Key, CancellationToken.None).ConfigureAwait(false);
                    if (item is not null && PositionPlanner.Same(item.ViewOffsetMs, pair.ShokoMs) && !ServerChanged())
                        return true;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("The position of Plex item {RatingKey} could not be read back ({Error})", pair.Key, ErrorOf(ex));
                }
            }
            return false;
        }

        // ---- a conflict ------------------------------------------------------------------------------------------

        /// <summary>
        /// Lists a conflict. One that is not stored yet is decided on once more with both sides as they are now (W-3).
        /// When a side was reset by then, that is stored, because the next run could not tell it from a side that never
        /// had a position and would copy the other one's old position. After any other change the next run decides.
        /// </summary>
        private async Task ConflictAsync(Pair pair)
        {
            PositionVerdict? stored = null;
            if (Stores(pair, PositionVerdict.Conflict) && !stop.IsCancellationRequested && !PlexIsGivenUp && !ServerChanged())
            {
                try
                {
                    var now = await ReadAgainAsync(pair).ConfigureAwait(false);
                    if (!ServerChanged())
                    {
                        if (now is null)
                            return;
                        stored = OneSideWasReset(pair, now) ? PositionVerdict.Store : PositionVerdict.Conflict;
                        if (stored == PositionVerdict.Conflict && await DecideAsync(now).ConfigureAwait(false) != PositionVerdict.Conflict)
                            return;
                        pair = now;
                    }
                }
                catch (Exception ex)
                {
                    stored = null;
                    if (!IsStop(ex))
                        logger.LogWarning("The positions of Plex item {RatingKey} and Shoko file {FileId} could not be read again ({Error})", pair.Key, pair.FileId, ErrorOf(ex));
                }
            }
            if (stored != PositionVerdict.Store)
                outcomes.Add(Listed(Row(pair, ActionKind.Report, Reasons.PositionConflict), pair, Status.Reported, ""));
            if (stored is { } verdict)
                Keep(pair, verdict);
        }

        /// <summary>Whether one side that had a position has none now, while the other still has its own (W-1).</summary>
        private static bool OneSideWasReset(Pair before, Pair now) =>
            WasReset(before.PlexMs, now.PlexMs) && StillThere(before.ShokoMs, now.ShokoMs)
            || WasReset(before.ShokoMs, now.ShokoMs) && StillThere(before.PlexMs, now.PlexMs);

        private static bool WasReset(long before, long now) =>
            PositionPlanner.OrNone(before) > 0 && PositionPlanner.OrNone(now) == 0;

        private static bool StillThere(long before, long now) =>
            PositionPlanner.OrNone(now) > 0 && PositionPlanner.Same(before, now);

        // ---- what is stored --------------------------------------------------------------------------------------

        /// <summary>Whether this run stores anything for a verdict that copies nothing.</summary>
        private bool Stores(Pair pair, PositionVerdict verdict) =>
            verdict != PositionVerdict.Nothing
            && run.Apply
            && !run.Unconfirmed(Row(pair, ActionKind.Report, ""))
            && !(verdict == PositionVerdict.Conflict && IsOpenConflict(pair));

        /// <summary>Whether the conflict is stored already. It then keeps its first values, however slowly a side moves on.</summary>
        private static bool IsOpenConflict(Pair pair) =>
            pair.Stored is { InConflict: true } stored
            && PositionPlanner.Same(stored.PlexMs, pair.PlexMs)
            && PositionPlanner.Same(stored.ShokoMs, pair.ShokoMs);

        private async Task StoreAsync(Pair pair, PositionVerdict verdict, Result result)
        {
            var toPlex = verdict == PositionVerdict.ToPlex;
            var (from, to) = toPlex ? (pair.PlexMs, pair.ShokoMs) : (pair.ShokoMs, pair.PlexMs);
            var direction = toPlex ? PositionRow.ToPlex : PositionRow.ToShoko;
            if (result.Status == Status.Applied)
            {
                var (plexMs, shokoMs) = toPlex ? (result.TargetMs, to) : (to, result.TargetMs);
                store.Copied(pair.Key, pair.FileId, run.Server, plexMs, shokoMs, direction, from, to, applied: true);
                return;
            }
            if (result.Status == Status.Failed)
            {
                var kept = NotCopied(pair, verdict);
                store.Copied(pair.Key, pair.FileId, run.Server, kept.PlexMs, kept.ShokoMs, direction, from, to, applied: false);
                return;
            }
            var stored = Keep(pair, verdict);
            if (result.Moved is { } moved)
            {
                moved = moved with { Stored = stored };
                Keep(moved, await DecideAsync(moved).ConfigureAwait(false));
            }
        }

        /// <summary>Stores what a verdict asks for when nothing is copied, and returns what is stored then.</summary>
        private StoredPosition? Keep(Pair pair, PositionVerdict verdict)
        {
            if (verdict == PositionVerdict.Nothing)
                return pair.Stored;
            if (verdict == PositionVerdict.Conflict)
            {
                store.Conflict(pair.Key, pair.FileId, run.Server, pair.PlexMs, pair.ShokoMs);
                return new StoredPosition(pair.PlexMs, pair.ShokoMs, InConflict: true);
            }
            var kept = verdict == PositionVerdict.Store ? new StoredPosition(pair.PlexMs, pair.ShokoMs) : NotCopied(pair, verdict);
            // An item that only one side started has nothing to store yet.
            if (IsStored(pair, kept))
                return pair.Stored;
            store.Seen(pair.Key, pair.FileId, run.Server, kept.PlexMs, kept.ShokoMs);
            return kept;
        }

        /// <summary>
        /// What is stored when a side wins and is not copied (W-5): the other side's position as it was decided on, and
        /// the winner's as it was stored.
        /// </summary>
        private static StoredPosition NotCopied(Pair pair, PositionVerdict verdict) =>
            verdict is PositionVerdict.ToShoko or PositionVerdict.PlexPastThreshold
                ? new StoredPosition(pair.Stored?.PlexMs ?? 0, pair.ShokoMs)
                : new StoredPosition(pair.PlexMs, pair.Stored?.ShokoMs ?? 0);

        /// <summary>Whether these values are what is stored, without the mark of a conflict. Nothing stored counts as none.</summary>
        private static bool IsStored(Pair pair, StoredPosition values)
        {
            var stored = pair.Stored ?? new StoredPosition(0, 0);
            return !stored.InConflict
                && PositionPlanner.OrNone(stored.PlexMs) == PositionPlanner.OrNone(values.PlexMs)
                && PositionPlanner.OrNone(stored.ShokoMs) == PositionPlanner.OrNone(values.ShokoMs);
        }

        // ---- rows and errors -------------------------------------------------------------------------------------

        private static ReconcileAction Row(Pair pair, ActionKind kind, string reason) => new(
            kind,
            Rule.R5,
            pair.Key,
            pair.FileId,
            pair.File.AniDBFileId,
            pair.File.EpisodeIds,
            When: null,
            reason,
            AnimeId: pair.File.AnimeId,
            ReleaseGroup: pair.File.ReleaseGroup,
            Title: pair.Item.Title,
            Path: pair.Path);

        private static Outcome Listed(ReconcileAction action, Pair pair, Status status, string detail)
        {
            var positions = $"Plex {Time(pair.PlexMs)}, Shoko {Time(pair.ShokoMs)}";
            return new Outcome(action, status, detail.Length == 0 ? positions : $"{detail}; {positions}");
        }

        private static string Time(long positionMs)
        {
            if (PositionPlanner.OrNone(positionMs) == 0)
                return "none";
            var time = TimeSpan.FromMilliseconds(positionMs);
            return string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}");
        }

        private void ReportUnreadable(string error)
        {
            logger.LogWarning("Shoko's resume positions could not be read ({Error}); none is copied in this run", error);
            outcomes.Add(new Outcome(
                new ReconcileAction(
                    ActionKind.Report,
                    Rule.R5,
                    RatingKey: null,
                    FileId: null,
                    Fid: null,
                    EquatableArray<int>.Empty,
                    When: null,
                    Reasons.PositionsUnreadable),
                Status.Reported,
                error));
        }

        private Result Failure(Pair pair, Exception ex)
        {
            if (IsStop(ex))
                return new Result(Status.Skipped, Reasons.Shutdown);
            var error = ErrorOf(ex);
            logger.LogWarning("The resume position of Plex item {RatingKey} and Shoko file {FileId} was not copied ({Error})", pair.Key, pair.FileId, error);
            return new Result(Status.Failed, error);
        }

        /// <summary>The message of the ports' own errors, else the type: any other message can hold a path.</summary>
        private static string ErrorOf(Exception ex) => ex is PlexException or ShokoException ? ex.Message : ex.GetType().Name;

        private bool IsStop(Exception ex) => ex is OperationCanceledException && stop.IsCancellationRequested;

        /// <summary>Once true it is not asked again, so a change back does not count.</summary>
        private bool ServerChanged() => _serverChanged = _serverChanged || run.PlexServerChanged();
    }
}
