using System.Globalization;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>What a run hands on for the owner's resume positions. A request for one item makes its own.</summary>
/// <param name="Played">The items the owner has a play of in Plex's history, by rating key.</param>
/// <param name="HeldKeys">The items the same run marks or writes a watch for, or plans to. Their positions wait.</param>
/// <param name="Listing">The items by file, with the Plex address they were read from; what is stored belongs to it.</param>
/// <param name="Budget">How many writes the run may still make.</param>
/// <param name="PlexServerChanged">Whether the settings now name another Plex server or token.</param>
/// <param name="Unconfirmed">Whether nothing is written for an action until a movie library is confirmed.</param>
/// <param name="WriteForbidden">
/// For one item: whether other settings changed so that it must not be written any more. A run goes on with those it
/// started with.
/// </param>
/// <param name="WritingToPlex">For one item: called with its rating key and file id right before each write to Plex.</param>
/// <param name="EveryLibraryRead">
/// Whether every selected library was read, so that an item not among <paramref name="Items"/> is gone from
/// the selected libraries.
/// </param>
public sealed record PositionRun(
    IReadOnlyList<PlexItem> Items,
    IReadOnlySet<string> Played,
    IReadOnlySet<string> HeldKeys,
    PathMatcher Matcher,
    PlexListing Listing,
    bool Apply,
    int Budget,
    Func<bool> PlexServerChanged,
    Func<ReconcileAction, bool> Unconfirmed,
    Func<bool>? WriteForbidden = null,
    Action<string, int>? WritingToPlex = null,
    bool EveryLibraryRead = false);

/// <summary>
/// Copies the owner's resume positions between Plex and Shoko, and those of paired users from Plex's webhooks to Shoko
/// (<c>specs/resume-position.md</c>).
/// For each of the <see cref="PositionCandidates"/>, <see cref="PositionDecider"/> says which side wins,
/// <see cref="PositionWriter"/> copies it, and <see cref="PositionMemory"/> stores what the next decision needs.
/// An apply run also closes the conflicts of items that are no candidates any more (U-4). A request for one item takes the
/// same steps for that item alone. A paired user's request takes a way of its own.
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
    IPlexPositions plex,
    IShokoPositions shoko,
    IShokoUserReader users,
    PositionStore store,
    PositionLookup lookup,
    SeenShokoPositions seen,
    PairedCopies pairedCopies,
    IReconcileSettings settings,
    TimeProvider time,
    ILogger<PositionSync> logger)
{
    /// <summary>
    /// Shoko's time of the plugin's last save for each paired user and file, so that it is not taken for a player's (B-3).
    /// The owner's saves don't need it. Those older than <see cref="OwnSavesKept"/> are removed at the next save. Used by
    /// one request at a time.
    /// </summary>
    private readonly Dictionary<(int FileId, int ShokoUserId), DateTimeOffset> _ownSaves = [];

    /// <summary>Far longer than a request waits behind a run.</summary>
    private static readonly TimeSpan OwnSavesKept = TimeSpan.FromDays(1);

    /// <summary>Adds each outcome to <paramref name="outcomes"/> as it is decided, so a failure keeps the earlier ones.</summary>
    public async Task RunAsync(PositionRun run, List<Outcome> outcomes, CancellationToken stop)
    {
        lookup.Keep(run.Listing);
        if (stop.IsCancellationRequested)
            return;
        // Looked up once: what this run reads, writes and stores is this user's, whatever the settings say later.
        if (AskShoko(shoko.ForOwner, logger, outcomes, stop) is { } owner)
            await new Pass(plex, owner, store, seen, time, logger, run, outcomes, stop).RunAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Handles one request without a run (T-4). The owner's position in the item or file it names is compared and copied by
    /// a run's rules, except that what a run would mark or write for the item is not known here. A paired user's position
    /// comes with the request and goes to Shoko (B): Plex is read with the owner's token, so the item says nothing about
    /// them.
    /// </summary>
    /// <param name="writingToPlex">Called with the rating key and the file id right before a write to Plex.</param>
    /// <returns>What a run would list for it; <c>null</c> when there is nothing to list or the item is left alone.</returns>
    /// <exception cref="PlexException">Plex could not be read; nothing was copied.</exception>
    /// <exception cref="ShokoException">Shoko could not be read; nothing was copied.</exception>
    public async Task<Outcome?> SyncOneAsync(PositionRequest request, CancellationToken stop, Action<string, int>? writingToPlex = null)
    {
        // None is never written (I-4), so nothing has to be asked for it.
        if (request.User is not null && PositionPlanner.OrNone(request.PositionMs ?? 0) == 0)
            return null;
        var config = settings.Current;
        var rules = settings.Rules;
        if (!config.SyncResumePositions || ReconcileWorker.MissingSettings(config, rules).Count > 0)
            return null;
        if (request.User is { } named
            && (PairOf(named, rules) is not { } pair || UserMappingCheck.ProblemWithShokoUser(pair, users.ListUsers()) is not null))
        {
            return null;
        }
        // Taken now: the settings objects may be the live ones, which a save changes in place.
        var token = config.PlexToken;
        var source = ListingSource.Of(config.PlexUrl, rules);
        var budget = Math.Min(config.MaxWrites, 1);
        int? film = null; // the library of the item, once it is known to be a film

        if (await lookup.FindAsync(request, source, rules, SettingsChanged, stop).ConfigureAwait(false) is not var (item, file, path))
            return null;
        // The view count is the owner's, as is everything else the item says about a view.
        if ((request.User is null && item.ViewCount > 0)
            || await plex.HasPlayOfAsync(item.RatingKey, request.User?.PlexAccountId ?? PlexClient.OwnerAccountId, stop).ConfigureAwait(false))
        {
            return null;
        }
        film = item.IsFilm ? item.Section : null;
        if (request is { User: { } user, PositionMs: { } positionMs })
            return await SaveForPairedAsync().ConfigureAwait(false);
        // Else the item may be another server's, or not the file's under the new path map.
        if (SettingsChanged())
            return null;

        var none = new HashSet<string>();
        var run = new PositionRun(
            [item], none, none, new PathMatcher([file], source.PathMap), new PlexListing(source, [item]),
            Apply: true, budget, ServerChanged, _ => false, SettingsChanged, writingToPlex);
        var outcomes = new List<Outcome>();
        await new Pass(plex, shoko.ForOwner(), store, seen, time, logger, run, outcomes, stop).RunOneAsync(item, file, path).ConfigureAwait(false);
        return outcomes.SingleOrDefault();

        // The position of the webhook, to their Shoko user only and whatever Shoko's is (B-1, B-2). Nothing is stored.
        async Task<Outcome?> SaveForPairedAsync()
        {
            if (PositionPlanner.IsPastThreshold(positionMs, item.DurationMs, await ThresholdAsync(stop).ConfigureAwait(false)))
                return null;
            if (SettingsChanged() || stop.IsCancellationRequested)
                return null;
            // Read only now, with nothing to wait for between this and the save (A-1).
            var held = shoko.Read(file.VideoId, user.ShokoUserId);
            if (held.Watched || held.OwnTimeline || PositionPlanner.Same(held.PositionMs, positionMs) || IsNewer(held, file.VideoId, user, request.ArrivedAt))
                return null;
            var pair = new PositionPair(item with { ViewOffsetMs = positionMs }, file, path, held, null);
            var action = PositionRows.Row(pair, ActionKind.CopyPosition, Reasons.PositionPlexNewer) with { User = user };
            var result = budget > 0 ? await SaveAsync(pair, user).ConfigureAwait(false) : new CopyResult(Status.Capped);
            if (result.Status is Status.Applied or Status.Failed)
            {
                pairedCopies.Add(new PairedCopy(
                    source.Server, pair.Key, user.PlexAccountId, positionMs, held.PositionMs, time.GetUtcNow(), result.Status == Status.Applied));
            }
            return PositionRows.Listed(action, pair, result.Status, result.Detail);
        }

        bool ServerChanged() => Changed(() =>
            settings.Current is var now
            && !(string.Equals(now.PlexUrl, source.Server, StringComparison.Ordinal) && string.Equals(now.PlexToken, token, StringComparison.Ordinal)));

        bool SettingsChanged() => ServerChanged() || Changed(() =>
            settings.Current is var now
            && settings.Rules is var nowRules
            && (!now.SyncResumePositions
                || now.MaxWrites < budget
                || ListingSource.Of(now.PlexUrl, nowRules) != source
                || (film is { } section && !nowRules.Confirms(section, source.Server))
                || (request.User is { } paired && PairOf(paired, nowRules) is null)));

        // Settings that can't be read count as changed, as in a run.
        bool Changed(Func<bool> compare)
        {
            try
            {
                return compare();
            }
            catch (Exception ex)
            {
                logger.LogWarning("The plugin settings could not be read again ({Error}); they count as changed", PositionErrors.TextOf(ex));
                return true;
            }
        }
    }

    /// <summary>The pair of the settings that still syncs the account with the same Shoko user, if there is one.</summary>
    private static UserMapping? PairOf(SyncUser user, ReconcileRules rules) =>
        // A file edited by hand can hold no list at all, or null entries.
        rules.UserMappings is { } pairs && UserMappingCheck.ProblemWithList(pairs) is null
            ? pairs.Find(pair => pair is not null && pair.PlexAccountId == user.PlexAccountId && pair.ShokoUserId == user.ShokoUserId)
            : null;

    /// <summary>
    /// Whether someone else saved the user's data for the file later than 2 minutes before the webhook arrived (B-3). A
    /// position without a time counts as saved then.
    /// </summary>
    private bool IsNewer(ShokoPosition held, int fileId, SyncUser user, DateTimeOffset arrivedAt) =>
        held.LastUpdatedAt is { } savedAt
            ? arrivedAt - savedAt < PositionPlanner.CertainlyNewer
                && !(_ownSaves.TryGetValue((fileId, user.ShokoUserId), out var own) && own == savedAt)
            : held.PositionMs > 0;

    /// <summary>Plex's played threshold; <c>null</c>, and with it the usual one, when it can't be read (I-5).</summary>
    private async Task<int?> ThresholdAsync(CancellationToken stop)
    {
        try
        {
            return await plex.GetPlayedThresholdAsync(stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (!PositionErrors.IsStop(ex, stop))
        {
            logger.LogWarning("Plex's played threshold could not be read ({Error}); {Percent}% is used", PositionErrors.TextOf(ex), PositionPlanner.FallbackThreshold);
            return null;
        }
    }

    /// <summary>
    /// Saves the pair's Plex position for a paired user. A save that throws counts when Shoko has the position all the
    /// same (A-6).
    /// </summary>
    private async Task<CopyResult> SaveAsync(PositionPair pair, SyncUser user)
    {
        try
        {
            var saved = await shoko.SaveAsync(pair.FileId, pair.PlexMs, user.ShokoUserId).ConfigureAwait(false);
            Remember((pair.FileId, user.ShokoUserId), saved.LastUpdatedAt);
            return new CopyResult(Status.Applied);
        }
        catch (Exception ex)
        {
            // Not remembered as ours, on purpose: the time Shoko shows now can be of another save. A stop within 2 minutes
            // is dropped then, which is the safe side.
            if (ShokoHolds())
                return new CopyResult(Status.Applied);
            var error = PositionErrors.TextOf(ex);
            logger.LogWarning("The resume position of Plex item {RatingKey} and Shoko file {FileId} was not copied ({Error})", pair.Key, pair.FileId, error);
            return new CopyResult(Status.Failed, error);
        }

        bool ShokoHolds()
        {
            try
            {
                return PositionPlanner.Same(shoko.Read(pair.FileId, user.ShokoUserId).PositionMs, pair.PlexMs);
            }
            catch (Exception)
            {
                return false; // the failure of the save is the one to report
            }
        }
    }

    /// <summary>Keeps the time of an own save, or forgets the one before when Shoko's answer has none that is ours.</summary>
    private void Remember((int FileId, int ShokoUserId) key, DateTimeOffset? savedAt)
    {
        var now = time.GetUtcNow();
        foreach (var (old, _) in _ownSaves.Where(save => now - save.Value > OwnSavesKept).ToList())
            _ownSaves.Remove(old);
        if (savedAt is { } at)
            _ownSaves[key] = at;
        else
            _ownSaves.Remove(key);
    }

    /// <summary>What Shoko answers; <c>null</c> when it fails, which is listed, or when the run is stopped.</summary>
    private static T? AskShoko<T>(Func<T> read, ILogger logger, List<Outcome> outcomes, CancellationToken stop)
        where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            if (PositionErrors.IsStop(ex, stop))
                return null;
            var error = PositionErrors.TextOf(ex);
            logger.LogWarning("Shoko's resume positions could not be read ({Error}); none is copied in this run", error);
            outcomes.Add(PositionRows.Unreadable(error));
            return null;
        }
    }

    /// <summary>One run, with everything it remembers from item to item.</summary>
    private sealed class Pass
    {
        private readonly IOwnerPositions _shoko;
        private readonly PositionStore _store;
        private readonly PositionScope _scope;
        private readonly ILogger _logger;
        private readonly PositionRun _run;
        private readonly List<Outcome> _outcomes;
        private readonly CancellationToken _stop;
        private readonly PositionDecider _decider;
        private readonly PositionWriter _writer;
        private readonly PositionMemory _memory;

        public Pass(
            IPlexPositions plex,
            IOwnerPositions shoko,
            PositionStore store,
            SeenShokoPositions seen,
            TimeProvider time,
            ILogger logger,
            PositionRun run,
            List<Outcome> outcomes,
            CancellationToken stop)
        {
            (_shoko, _store, _logger, _run, _outcomes, _stop) = (shoko, store, logger, run, outcomes, stop);
            _scope = new PositionScope(run.Listing.Source.Server, shoko.UserId);
            _decider = new PositionDecider(plex, logger, (fileId, positionMs) => seen.ChangedAt(shoko.UserId, fileId, positionMs), stop);
            _writer = new PositionWriter(plex, shoko, time, logger, run, _decider, stop);
            _memory = new PositionMemory(store, _scope, run, _decider);
        }

        public async Task RunAsync()
        {
            var candidates = PositionCandidates.Of(_run);
            var rows = _store.All(_scope);
            var conflicts = _run.Apply ? rows.Values.Where(row => row.Result == PositionRow.Conflict).ToList() : [];
            if (conflicts.Count == 0 && candidates.TrueForAll(candidate => Waits(candidate.Item)))
                return;
            if (AskShoko(_shoko.ReadAll, _logger, _outcomes, _stop) is not { } positions)
                return;

            var eligible = candidates
                .Select(candidate => new PositionPair(
                    candidate.Item,
                    candidate.File,
                    candidate.Path,
                    positions.GetValueOrDefault(candidate.File.VideoId) ?? new ShokoPosition(0, null, false, false),
                    rows.GetValueOrDefault(candidate.Item.RatingKey)?.StoredFor(candidate.File.VideoId)))
                .Where(TakesPart)
                .ToList();
            CloseSettled(conflicts, eligible);
            foreach (var pair in eligible.Where(pair => !Waits(pair.Item)))
                await HandleAsync(pair).ConfigureAwait(false);
        }

        /// <summary>The same for one item that nobody has played, without the others and their conflicts.</summary>
        public async Task RunOneAsync(PlexItem item, ShokoVideoEntry file, string path)
        {
            if (Waits(item))
                return;
            var pair = new PositionPair(
                item, file, path, _shoko.Read(file.VideoId), _store.Get(item.RatingKey, _scope)?.StoredFor(file.VideoId));
            if (TakesPart(pair))
                await HandleAsync(pair).ConfigureAwait(false);
        }

        /// <summary>Whether Shoko's side may be compared: not watched, and on the file's own timeline (I-2, I-3).</summary>
        private static bool TakesPart(PositionPair pair) => !pair.Shoko.Watched && !pair.Shoko.OwnTimeline;

        /// <summary>
        /// Whether the item is left for a later run: this one writes a mark or watch for it, or Plex's position could not
        /// be read and must not pass for none (I-4).
        /// </summary>
        private bool Waits(PlexItem item) => item.ViewOffsetMs is null || _run.HeldKeys.Contains(item.RatingKey);

        /// <summary>
        /// Closes the conflicts that nobody can settle any more, because no later run would look at their item (U-4).
        /// An item that only waits is still eligible. One that was not read is gone only when every library was.
        /// </summary>
        private void CloseSettled(List<PositionRow> conflicts, List<PositionPair> eligible)
        {
            // Asked again after the read of Shoko, which can take a while: a stopped run closes nothing.
            if (conflicts.Count == 0 || _stop.IsCancellationRequested)
                return;
            var open = eligible.Select(pair => (pair.Key, pair.FileId)).ToHashSet();
            var read = _run.Items.Select(item => item.RatingKey).ToHashSet(StringComparer.Ordinal);
            foreach (var row in conflicts)
            {
                if (!open.Contains((row.RatingKey, row.FileId)) && (_run.EveryLibraryRead || read.Contains(row.RatingKey)))
                    _memory.Close(row);
            }
        }

        /// <summary>Decides on one item and does what follows. It needs nothing of the run's other items.</summary>
        public async Task HandleAsync(PositionPair pair)
        {
            var verdict = await _decider.DecideAsync(pair).ConfigureAwait(false);
            if (verdict is PositionVerdict.ToShoko or PositionVerdict.ToPlex)
                await CopyAsync(pair, verdict).ConfigureAwait(false);
            else if (verdict == PositionVerdict.Conflict)
                await ConflictAsync(pair).ConfigureAwait(false);
            else if (_memory.Stores(pair, verdict))
                _memory.Keep(pair, verdict);
        }

        private async Task CopyAsync(PositionPair pair, PositionVerdict verdict)
        {
            var action = PositionRows.Row(pair, ActionKind.CopyPosition, verdict == PositionVerdict.ToPlex ? Reasons.PositionShokoNewer : Reasons.PositionPlexNewer);
            var unconfirmed = _run.Unconfirmed(action);
            var result = unconfirmed ? new CopyResult(Status.Skipped, Reasons.LibraryNotConfirmed)
                : !_run.Apply ? new CopyResult(Status.DryRun)
                : await _writer.CopyAsync(pair, verdict).ConfigureAwait(false);
            try
            {
                if (_run.Apply && !unconfirmed)
                    await _memory.StoreAsync(pair, verdict, result).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The ledger failed. The row still says what happened to Plex or Shoko.
                _outcomes.Add(PositionRows.Listed(action, pair, result.Status, result.Status == Status.Applied ? Reasons.LedgerWriteFailed : result.Detail));
                throw;
            }
            _outcomes.Add(PositionRows.Listed(action, pair, result.Status, result.Detail));
        }

        /// <summary>
        /// Lists a conflict. One that is not stored yet is decided on once more with both sides as they are now (W-3).
        /// When a side was reset by then, that is stored, because the next run could not tell it from a side that never
        /// had a position and would copy the other one's old position. After any other change the next run decides.
        /// </summary>
        private async Task ConflictAsync(PositionPair pair)
        {
            PositionVerdict? stored = null;
            if (_memory.Stores(pair, PositionVerdict.Conflict) && !_stop.IsCancellationRequested && !_writer.PlexIsGivenUp && !_writer.SettingsChanged())
            {
                try
                {
                    var now = await _writer.ReadAgainAsync(pair).ConfigureAwait(false);
                    if (!_writer.SettingsChanged())
                    {
                        if (now is null)
                            return;
                        stored = OneSideWasReset(pair, now) ? PositionVerdict.Store : PositionVerdict.Conflict;
                        if (stored == PositionVerdict.Conflict && await _decider.DecideAsync(now).ConfigureAwait(false) != PositionVerdict.Conflict)
                            return;
                        pair = now;
                    }
                }
                catch (Exception ex)
                {
                    stored = null;
                    if (!PositionErrors.IsStop(ex, _stop))
                        _logger.LogWarning("The positions of Plex item {RatingKey} and Shoko file {FileId} could not be read again ({Error})", pair.Key, pair.FileId, PositionErrors.TextOf(ex));
                }
            }
            if (stored != PositionVerdict.Store)
                _outcomes.Add(PositionRows.Listed(PositionRows.Row(pair, ActionKind.Report, Reasons.PositionConflict), pair, Status.Reported, ""));
            if (stored is { } verdict)
                _memory.Keep(pair, verdict);
        }

        /// <summary>Whether one side that had a position has none now, while the other still has its own (W-1).</summary>
        private static bool OneSideWasReset(PositionPair before, PositionPair now) =>
            WasReset(before.PlexMs, now.PlexMs) && StillThere(before.ShokoMs, now.ShokoMs)
            || WasReset(before.ShokoMs, now.ShokoMs) && StillThere(before.PlexMs, now.PlexMs);

        private static bool WasReset(long before, long now) =>
            PositionPlanner.OrNone(before) > 0 && PositionPlanner.OrNone(now) == 0;

        private static bool StillThere(long before, long now) =>
            PositionPlanner.OrNone(now) > 0 && PositionPlanner.Same(before, now);
    }
}
