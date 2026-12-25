using System.Globalization;
using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Config;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;
using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// One reconcile pass (port of PXAR's <c>runner.py</c>): load, plan, filter via the ledger, apply under a cap, report.
/// <para>
/// Runs are serialized. The token is the graceful-stop signal: once it is cancelled no further write starts and the
/// remaining executable actions end up <c>skipped/shutdown</c> (re-planned next run); a write already in flight (the
/// Plex client and Shoko calls are bounded) completes and is recorded, so an R1 never keeps a pending ledger row
/// without an outcome. Cancellation while still reading (nothing written yet) surfaces as
/// <see cref="OperationCanceledException"/>.
/// </para>
/// <para>
/// An exception out of one Plex or Shoko write fails that action and the run goes on. A failing ledger stops the run,
/// because nothing would remember further writes; the outcomes up to then are still published before it throws. A
/// write that was made before the ledger failed is listed as applied with <c>ledger_write_failed</c>.
/// </para>
/// <para>
/// The ledger is read before Plex and Shoko are. When it cannot be opened the run throws
/// <see cref="LedgerUnavailableException"/> with nothing read, written or reported.
/// </para>
/// <para>
/// The Plex owner is planned and written first, then each mapped user (<see cref="MappedUsers"/>) in the order of the
/// settings, all under the same cap. A mapped user's actions carry the user: they are read from and written to that
/// Shoko user only, never lead to a Plex mark or an AniDB sync, and never count as a prerequisite of anyone else's.
/// </para>
/// <para>
/// When an applied watch of the owner in the ledger cannot be read, the run writes no watch date of the owner at all:
/// the planner needs every applied watch to tell a re-watch of a newer release (R3, gated) from a first watch (R2),
/// and a first-watch date on the wrong file cannot be taken back. The owner's R2 and R3 actions are listed as
/// skipped. R1 marks still run: a watch the planner does not know of can only make it plan fewer of them. Mapped
/// users are planned without the ledger, so their watch dates are not held back.
/// </para>
/// <para>
/// A watch date is not written while an earlier one of the same user and AniDB episode is planned and not written, also
/// when that one is outside the run's scope (<see cref="WatchDateOrder"/>). Written first, the later date would make the
/// earlier play impossible to write. It is listed as skipped with <c>prerequisite_not_applied</c> until a run that
/// covers both writes them in order.
/// </para>
/// <para>
/// A film of a movie library that is not confirmed (<see cref="ReconcileRules.Confirms"/>) is planned as usual, but an
/// apply run writes nothing for it, for the owner or a mapped user, in Plex, Shoko or AniDB. Its actions are listed as
/// skipped with <c>library_not_confirmed</c>. The library may have been selected before films were synced, or on another
/// Plex server where its id was a different library, and years of plays would otherwise be written before anyone could
/// look at them. A later watch date of the same user and AniDB episode waits too (<see cref="UnconfirmedHold"/>).
/// </para>
/// <para>
/// The Plex client takes its address and token from the settings on every request, while a run reads them once. So
/// the run compares the two after the library list, after each library's reads and after the last planning read: once
/// either differs from what it started with, the plan may mix two servers and the run ends with a
/// <see cref="PlexException"/> before any write.
/// It compares them again before each R1 mark: after a change, that mark and the later ones are listed as skipped with
/// <c>plex_server_changed</c> and no call is made, because the items were read from another server. Watch dates go to
/// Shoko and are not affected by a change after the reads.
/// </para>
/// <para>
/// With <see cref="PlexReconcilerConfig.SyncResumePositions"/> on, a run without a scope copies the owner's resume
/// positions after every other write, with what is left of the cap (<see cref="PositionSync"/>).
/// </para>
/// </summary>
public sealed class ReconcileRunner(
    IPlexClient plex,
    IShokoSnapshotReader snapshots,
    IShokoWatchWriter watches,
    IShokoGenericSync genericSync,
    IShokoUserReader users,
    LedgerStore ledger,
    ReportWriter reports,
    IReconcileSettings settings,
    TimeProvider time,
    ILogger<ReconcileRunner> logger,
    PxarLedgerDropIn? pxarDropIn = null,
    PositionSync? positions = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ManualLinkResyncs _resyncs = new(time);
    private readonly MappedUsers _mappedUsers = new(plex, users, logger);

    /// <param name="source">What started the run (a <see cref="RunSources"/> value); kept in the run's meta file.</param>
    public async Task<RunResult> RunAsync(
        bool apply,
        int? limit = null,
        RunScope? scope = null,
        CancellationToken ct = default,
        string? source = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var named = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
            return await RunLockedAsync(apply, limit, scope ?? RunScope.Full, named, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RunResult> RunLockedAsync(bool apply, int? limit, RunScope scope, string? source, CancellationToken ct)
    {
        var config = settings.Current;
        // Taken now: the settings object may be the live one, which a save changes in place.
        var plexUrl = config.PlexUrl;
        var plexServerChanged = PlexServerChangedSince(plexUrl, config.PlexToken);
        var syncPositions = config.SyncResumePositions && scope is { RatingKeys: null, Eids: null, Rules: null, FileId: null };
        var rules = settings.Rules;
        var listingSource = ListingSource.Of(plexUrl, rules);
        var runId = NewRunId(time.GetUtcNow());
        var written = ReadLedger(runId);

        ShokoSnapshot snapshot;
        try
        {
            snapshot = await snapshots.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ShokoException ex)
        {
            return SnapshotUnavailable(Meta(runId, apply, scope, SnapshotState.Unavailable, source), ex.Message);
        }

        var plan = await PlanAsync(apply, rules, listingSource, snapshot, written, scope, plexServerChanged, ct).ConfigureAwait(false);
        var executor = new Executor(
            plex, snapshots, watches, genericSync, _resyncs, ledger, logger, runId, apply, WriteBudget(config, limit),
            snapshot.Index.FileState, ct, HoldBackReason(written), plan.Hold, plan.Order, plexServerChanged);
        var outcomes = plan.Listed.Where(a => a.Kind == ActionKind.Report).Select(a => new Outcome(a, Status.Reported)).ToList();
        var userUnplayed = UserUnplayed(plan.Mapped.Planned, scope, plan.Items);
        var asked = plan.Mapped.Planned.FirstOrDefault(user => user.User.PlexAccountId == scope.PlexAccountId)?.User;
        var deferred = asked is null ? plan.Unplayed : userUnplayed.GetValueOrDefault(asked.PlexAccountId, []);
        outcomes.AddRange(DeferralRows(RecheckSchedule.RoleOf(apply, scope, source), scope, deferred, plan.Items, asked));
        outcomes.AddRange(plan.Mapped.ReportRows());
        // A quick action covers a few episodes: a row about a library would hide that it had nothing to change.
        if (scope.Eids is null)
            outcomes.AddRange(plan.Notes.Select(LibraryReading.Row));
        List<ReconcileAction> ordered =
            [.. ExecutionOrder(plan.Listed, scope), .. plan.Mapped.Planned.SelectMany(user => ExecutionOrder(user.Listed, scope))];
        var state = snapshot.Fresh ? SnapshotState.Ok : SnapshotState.Stale;
        var meta = Meta(runId, apply, scope, state, source) with
        {
            MylistRows = snapshot.MylistRows,
            MylistIds = snapshot.MylistIds,
            NoLibraryRead = plan.NoLibraryRead,
        };
        try
        {
            await executor.RunAsync(ordered, outcomes).ConfigureAwait(false);
            if (syncPositions && positions is not null)
            {
                await positions.RunAsync(
                    PositionsOf(plan, listingSource, apply, executor.Budget, plexServerChanged), outcomes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Writes made before the failure stay applied, so their report must not be lost with the run.
            PublishPartial(meta, outcomes, snapshot.Index.FileState, ex);
            throw;
        }

        var reportPath = reports.Publish(meta, outcomes, snapshot.Index.FileState);
        var counts = Tally(outcomes, executor.ShokoChanged);
        LogTally(meta, counts);
        return new RunResult(runId, counts, reportPath, state)
        {
            UnreadableLedgerRows = written.UnreadableRows,
            UnplayedRequested = plan.Unplayed,
            UserUnplayed = userUnplayed,
            LeftOutUsers = plan.Mapped.LeftOut,
            NoLibraryRead = plan.NoLibraryRead,
        };
    }

    /// <summary>What a run without a scope hands on for resume positions, once everything else is written.</summary>
    private static PositionRun PositionsOf(
        RunPlan plan, ListingSource source, bool apply, int budget, Func<bool> plexServerChanged) => new(
        plan.Reading.Items,
        plan.Reading.History.Where(plays => plays.Value.Count > 0).Select(plays => plays.Key).ToHashSet(StringComparer.Ordinal),
        plan.Listed.Where(a => a.Kind != ActionKind.Report)
            .SelectMany(a => a.RatingKey is { } key ? a.SourceRatingKeys.Append(key) : a.SourceRatingKeys)
            .ToHashSet(StringComparer.Ordinal),
        plan.Matcher,
        new PlexListing(source, plan.Reading.Items),
        apply,
        budget,
        plexServerChanged,
        plan.Hold.Holds,
        // The other library note, of a movie library that is not confirmed, is about one that was read.
        EveryLibraryRead: plan.Reading.Notes.All(note => note.Reason == Reasons.LibraryNotConfirmed));

    /// <summary>
    /// Why this run writes no watch date of the Plex owner to Shoko, or null when it may: an unreadable applied watch
    /// in the ledger, or a PXAR ledger dropped in that has not been imported (its R1 marks are missing, so PXAR's own
    /// scrobble times would read as Plex watches). Neither says anything about a mapped user.
    /// </summary>
    private string? HoldBackReason(LedgerState written)
    {
        if (written.UnreadableRows.Count > 0)
            return Reasons.LedgerRowUnreadable;
        if (pxarDropIn?.Waiting == true)
        {
            logger.LogWarning(
                "{File} is waiting to be imported; no watch date of the Plex owner is written until it is (restart Shoko) or the file is removed",
                PxarLedgerDropIn.FileName);
            return Reasons.PxarLedgerNotImported;
        }
        return null;
    }

    /// <summary>
    /// Tells whether the Plex address or token in the settings differs from the given ones, which the run started
    /// with. Settings that cannot be read count as changed: the run then cannot know which server it reads from or
    /// where a mark would go.
    /// </summary>
    private Func<bool> PlexServerChangedSince(string? url, string? token) => () =>
    {
        try
        {
            var now = settings.Current;
            return !string.Equals(now.PlexUrl, url, StringComparison.Ordinal)
                || !string.Equals(now.PlexToken, token, StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the plugin settings could not be read to check the Plex address and token; they count as changed");
            return true;
        }
    };

    /// <summary>Ends the run while it is still planning, so that nothing is written from the data of two servers.</summary>
    private static void StopIfPlexServerChanged(Func<bool> plexServerChanged)
    {
        if (plexServerChanged())
        {
            throw new PlexException(
                "The Plex address or token changed while the run was reading. Nothing was written; the next run uses the new settings.",
                kind: PlexFailureKind.ServerChanged);
        }
    }

    /// <summary>What earlier runs wrote, as the planner needs it.</summary>
    /// <param name="UnreadableRows">Ids of applied watches missing from <paramref name="AppliedSets"/>.</param>
    private sealed record LedgerState(
        IReadOnlySet<string> R1Marked, IReadOnlyList<PendingWatch> AppliedSets, IReadOnlyList<long> UnreadableRows);

    /// <summary>
    /// Read first: without the ledger a run cannot tell what it already wrote, so it must stop before it has
    /// planned anything.
    /// </summary>
    private LedgerState ReadLedger(string runId)
    {
        try
        {
            var marked = ledger.R1MarkedKeys();
            var applied = ledger.AppliedSets(out var unreadable);
            if (unreadable.Count > 0)
            {
                logger.LogWarning(
                    "run {RunId}: ledger row(s) {RowIds} cannot be read; no watch date of the Plex owner is written in this run",
                    runId,
                    string.Join(", ", unreadable));
            }
            return new LedgerState(marked, applied, unreadable);
        }
        catch (LedgerUnavailableException ex)
        {
            logger.LogWarning("run {RunId} not started: {Reason}", runId, ex.Message);
            throw;
        }
    }

    /// <summary>What a run has read and planned before it writes anything.</summary>
    /// <param name="Listed">The owner's actions the scope lists.</param>
    /// <param name="Unplayed">The requested keys the owner has not played (<see cref="RunResult.UnplayedRequested"/>).</param>
    /// <param name="Items">The items of the libraries read, by rating key.</param>
    /// <param name="Mapped">The plans of the mapped users, and who was left out.</param>
    /// <param name="Notes">What there is to say about the selected libraries.</param>
    /// <param name="Order">Which of the watch dates planned for every user have to wait for which.</param>
    /// <param name="Hold">What this run holds back until a movie library is confirmed.</param>
    /// <param name="NoLibraryRead">Whether none of the selected libraries was read.</param>
    /// <param name="Reading">What was read from Plex for the owner.</param>
    /// <param name="Matcher">Of the Shoko files the run read.</param>
    private sealed record RunPlan(
        List<ReconcileAction> Listed,
        IReadOnlyList<string> Unplayed,
        IReadOnlyDictionary<string, PlexItem> Items,
        MappedUsersPlan Mapped,
        IReadOnlyList<LibraryNote> Notes,
        WatchDateOrder Order,
        UnconfirmedHold Hold,
        bool NoLibraryRead,
        LibraryReading Reading,
        PathMatcher Matcher);

    /// <summary>
    /// Every action a full run would plan for the owner, cut down to the ones the scope lists, the requested keys the
    /// owner has not played, and the same for every mapped user, plus what there is to say about the selected
    /// libraries, the order of the watch dates, what waits for a library to be confirmed and whether no library was
    /// read. The owner comes first, so a failure to read the owner's data ends the run before anything else is asked.
    /// </summary>
    /// <param name="apply">Whether the run writes. A dry run holds no film back.</param>
    /// <param name="source">The Plex address, libraries and path map the run started with.</param>
    /// <exception cref="PlexException">The owner's data could not be read, or the Plex server changed during the reads.</exception>
    private async Task<RunPlan> PlanAsync(
        bool apply, ReconcileRules rules, ListingSource source, ShokoSnapshot snapshot, LedgerState written, RunScope scope,
        Func<bool> plexServerChanged, CancellationToken ct)
    {
        var reading = await FetchPlexAsync(rules, source, plexServerChanged, ct).ConfigureAwait(false);
        var (items, history) = (reading.Items, reading.History);
        var matcher = new PathMatcher(snapshot.Files, source.PathMap);
        var planned = ReconcilePlanner.Plan(
            items,
            history,
            matcher,
            snapshot.Index,
            rules.R2bPolicy,
            snapshot.Fresh,
            written.R1Marked,
            written.AppliedSets);
        var listed = planned.Where(scope.Lists).ToList();
        var byKey = new Dictionary<string, PlexItem>(StringComparer.Ordinal);
        foreach (var item in items)
            byKey.TryAdd(item.RatingKey, item);
        var requested = scope.PlexAccountId is null ? scope.RatingKeys ?? scope.PendingRechecks : null;
        var unplayed = UnplayedRequested(requested, items, history, listed);
        var mapped = await _mappedUsers.PlanAsync(
            rules, [.. reading.Read.Select(section => section.Key)], items, matcher, scope, ct).ConfigureAwait(false);
        // Not inside the mapped users' reads: a failure there only leaves that user out.
        StopIfPlexServerChanged(plexServerChanged);
        IReadOnlyList<LibraryNote> notes = [.. reading.Notes, .. LibraryReading.WithoutMatch(reading.Read, items, matcher)];
        var order = new WatchDateOrder([.. planned, .. mapped.Planned.SelectMany(user => user.All)], ledger.SeenSuccess);
        // Only an apply run holds films back: a dry run lists what an apply would do once the libraries are confirmed.
        var hold = apply ? new UnconfirmedHold(reading.HeldKeys, order, ledger.SeenSuccess) : UnconfirmedHold.Nothing;
        return new RunPlan(listed, unplayed, byKey, mapped, notes, order, hold, reading.Read.Count == 0, reading, matcher);
    }

    /// <summary>
    /// One report-only R4 row per unplayed requested key of a run that takes part in deferral, so a trigger that did
    /// nothing yet is not an empty report. The attempt is the first run (1/3) or the re-check number plus one; the
    /// third re-check gives up. A re-check key that no longer waits has no attempt number and gets no row. Never a write.
    /// </summary>
    /// <param name="user">The mapped user who has not played the keys; <c>null</c> for the owner.</param>
    private static IEnumerable<Outcome> DeferralRows(
        RecheckRole role, RunScope scope, IReadOnlyList<string> unplayed, IReadOnlyDictionary<string, PlexItem> items, SyncUser? user)
    {
        if (role == RecheckRole.None)
            yield break;
        foreach (var key in unplayed)
        {
            int attempt;
            if (role == RecheckRole.First)
                attempt = 1;
            else if (scope.RecheckAttempts is { } attempts && attempts.TryGetValue(key, out var recheck))
                attempt = recheck + 1;
            else
                continue;
            var last = attempt > RecheckSchedule.Delays.Count;
            var item = items[key];
            var action = new ReconcileAction(
                ActionKind.Report,
                Rule.R4,
                key,
                null,
                null,
                EquatableArray<int>.Empty,
                null,
                last ? Reasons.RecheckGaveUp : Reasons.DeferredNotPlayedYet,
                Title: item.Title,
                Path: item.Paths.FirstOrDefault(),
                User: user);
            yield return new Outcome(
                action,
                Status.Reported,
                last
                    ? FormattableString.Invariant($"after {RecheckSchedule.Delays.Count} re-checks")
                    : FormattableString.Invariant($"attempt {attempt}/{RecheckSchedule.Delays.Count}"));
        }
    }

    /// <summary>
    /// The keys the scope asks about for each planned mapped user that this user's account has not played
    /// (<see cref="RunResult.UserUnplayed"/>). Plex's view count is the owner's, so only the account's own history counts.
    /// </summary>
    private static Dictionary<long, IReadOnlyList<string>> UserUnplayed(
        IReadOnlyList<UserPlan> planned, RunScope scope, IReadOnlyDictionary<string, PlexItem> items)
    {
        var result = new Dictionary<long, IReadOnlyList<string>>();
        foreach (var plan in planned)
        {
            var account = plan.User.PlexAccountId;
            var requested = scope.PlexAccountId == account ? scope.RatingKeys : scope.UserPendingRechecks?.GetValueOrDefault(account);
            if (requested is null)
                continue;
            var known = requested.Where(items.ContainsKey).Select(key => items[key] with { ViewCount = 0 }).ToList();
            if (UnplayedRequested(requested, known, plan.History, plan.Listed) is { Count: > 0 } unplayed)
                result[account] = unplayed;
        }
        return result;
    }

    /// <summary>
    /// The requested keys Plex has with a view count of 0 and no history play, and for which no action is listed:
    /// Plex may not have recorded the play yet. A key Plex does not have is not among them.
    /// </summary>
    internal static IReadOnlyList<string> UnplayedRequested(
        IReadOnlySet<string>? requested,
        IReadOnlyList<PlexItem> items,
        IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> history,
        IReadOnlyList<ReconcileAction> listed)
    {
        if (requested is not { Count: > 0 })
            return [];
        var acted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in listed)
        {
            if (action.RatingKey is { } key)
                acted.Add(key);
            acted.UnionWith(action.SourceRatingKeys);
        }
        var played = items.Where(i => i.ViewCount > 0).Select(i => i.RatingKey).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. items.Select(i => i.RatingKey)
                .Where(key => requested.Contains(key)
                    && !played.Contains(key)
                    && !(history.TryGetValue(key, out var plays) && plays.Count > 0)
                    && !acted.Contains(key))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];
    }

    /// <summary>Outcomes per status wire value, plus how many of the failures were <c>shoko_changed</c>.</summary>
    private static Dictionary<string, int> Tally(List<Outcome> outcomes, int shokoChanged)
    {
        var counts = outcomes.GroupBy(o => o.Status.Value()).ToDictionary(g => g.Key, g => g.Count());
        if (shokoChanged > 0)
            counts[Reasons.ShokoChanged] = shokoChanged;
        return counts;
    }

    private void LogTally(RunMeta meta, Dictionary<string, int> counts) =>
        logger.LogInformation(
            "run {RunId} ({Mode}, snapshot {Snapshot}): {Tally}",
            meta.RunId,
            meta.Mode,
            meta.Snapshot,
            counts.Count == 0 ? "no actions" : string.Join(' ', counts.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}")));

    private void PublishPartial(RunMeta meta, List<Outcome> outcomes, FileStateLookup fileState, Exception failure)
    {
        try
        {
            var reportPath = reports.Publish(meta, outcomes, fileState);
            logger.LogError(failure, "run {RunId} failed partway; partial report at {ReportPath}", meta.RunId, reportPath);
        }
        catch (Exception ex)
        {
            // the caller rethrows the run's own failure, which is the one worth surfacing
            logger.LogError(ex, "run {RunId}: the partial report could not be written either", meta.RunId);
        }
    }

    private RunResult SnapshotUnavailable(RunMeta meta, string reason)
    {
        var reportPath = reports.Publish(meta, []);
        logger.LogWarning("run {RunId}: MyList snapshot unavailable ({Reason}), no actions planned", meta.RunId, reason);
        return new RunResult(
            meta.RunId,
            new Dictionary<string, int> { [Reasons.SnapshotUnavailable] = 1 },
            reportPath,
            SnapshotState.Unavailable,
            reason);
    }

    /// <summary>
    /// Reads the selected libraries: episodes of a TV library, films of a movie library, and the owner's plays. A
    /// library Plex no longer lists, or one of another type, is left out with one warning and never stops the others.
    /// The log names a library by its id only, because its title is text from Plex. A movie library that is not
    /// confirmed is read like any other, but its films are held back; that is not logged, because it would repeat on
    /// every poll.
    /// </summary>
    private async Task<LibraryReading> FetchPlexAsync(ReconcileRules rules, ListingSource source, Func<bool> plexServerChanged, CancellationToken ct)
    {
        var listed = await plex.GetSectionsAsync(ct).ConfigureAwait(false);
        StopIfPlexServerChanged(plexServerChanged);
        var items = new List<PlexItem>();
        var history = new PlayHistory();
        var read = new List<PlexSection>();
        var notes = new List<LibraryNote>();
        var heldKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in source.Sections)
        {
            var section = listed.FirstOrDefault(s => s.Key == id);
            if (section is null || !PlexSectionTypes.CanBeSynced(section.Type))
            {
                var reason = section is null ? Reasons.LibraryUnavailable : Reasons.LibraryUnsupported;
                logger.LogWarning("Plex library {SectionId} is left out of this run: {Reason}", id, reason);
                notes.Add(new LibraryNote(id, section?.Title, reason));
                continue;
            }
            var isMovie = section.Type == PlexSectionTypes.Movie;
            var found = isMovie
                ? await plex.ListFilmsAsync(id, ct).ConfigureAwait(false)
                : await plex.ListEpisodesAsync(id, ct).ConfigureAwait(false);
            items.AddRange(found);
            if (isMovie && !rules.Confirms(id, source.Server))
            {
                heldKeys.UnionWith(found.Select(film => film.RatingKey));
                notes.Add(new LibraryNote(id, section.Title, Reasons.LibraryNotConfirmed));
            }
            history.Add(await plex.GetHistoryAsync(id, ct).ConfigureAwait(false));
            StopIfPlexServerChanged(plexServerChanged);
            read.Add(section);
        }
        return new LibraryReading(items, history.Sorted(), read, notes, heldKeys);
    }

    /// <summary>
    /// One user's writes: R1 (Plex only) first, then every R2 before any R3: an R3 may depend on an R2 of this run.
    /// The R3s go oldest play first: Shoko gives the episode the date of the file written last, and a later run only
    /// plans the plays after the ones already written, so an older one has to be written before a newer one of its
    /// episode (<see cref="WatchDateOrder"/>).
    /// </summary>
    internal static List<ReconcileAction> ExecutionOrder(IReadOnlyList<ReconcileAction> actions, RunScope scope)
    {
        var marks = actions.Where(a => a.Kind == ActionKind.MarkPlexPlayed);
        var sets = actions.Where(a => a.Kind == ActionKind.SetFileWatched).ToList();
        var rewatches = WatchDateOrder.InOrder(sets.Where(a => a.Rule == Rule.R3));
        return [.. marks.Concat(sets.Where(a => a.Rule != Rule.R3)).Concat(rewatches).Where(scope.Executes)];
    }

    private static int WriteBudget(PlexReconcilerConfig config, int? limit) =>
        Math.Max(limit is { } l ? Math.Min(l, config.MaxWrites) : config.MaxWrites, 0);

    private static string NewRunId(DateTimeOffset now) =>
        $"{now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";

    private static RunMeta Meta(string runId, bool apply, RunScope scope, SnapshotState state, string? source) => new(
        runId,
        apply ? "apply" : "plan",
        scope.RatingKeys is null && scope.Eids is null,
        state.Value(),
        scope.Rules is { Count: > 0 } rules ? (EquatableArray<string>?)new EquatableArray<string>(rules.Select(r => r.Value()).Order(StringComparer.Ordinal)) : null,
        scope.FileId,
        source);

    /// <summary>
    /// Decides each executable action's status in order, writing (apply) under the cap. Applied and failed writes are
    /// committed to the ledger before the next write starts (a failure that repeats the last one is counted on its
    /// existing row). A write that turns out unnecessary at the last moment (Shoko already has a date) shows up in
    /// the report and nowhere else. An action's <see cref="ReconcileAction.User"/> says whose Shoko data it is about;
    /// the hold-back reason, the MyList state and the AniDB sync are the owner's, so they apply only when it is null.
    /// What waits for a movie library to be confirmed (<see cref="UnconfirmedHold"/>) is held back for every user.
    /// </summary>
    private sealed class Executor(
        IPlexClient plex,
        IShokoSnapshotReader snapshots,
        IShokoWatchWriter watches,
        IShokoGenericSync genericSync,
        ManualLinkResyncs resyncs,
        LedgerStore ledger,
        ILogger logger,
        string runId,
        bool apply,
        int budget,
        FileStateLookup fileState,
        CancellationToken stop,
        string? holdBackReason,
        UnconfirmedHold hold,
        WatchDateOrder order,
        Func<bool> plexServerChanged)
    {
        /// <summary>Set once the Plex server in the settings is no longer the one the run read from; it stays set.</summary>
        private bool _plexServerChanged;

        /// <summary>What the current action's write call returned, until the ledger has recorded it.</summary>
        private Outcome? _unrecorded;

        public int ShokoChanged { get; private set; }

        /// <summary>How many more writes the cap allows.</summary>
        public int Budget { get; private set; } = budget;

        /// <summary>Appends each outcome to <paramref name="outcomes"/> as it is decided, so a failure keeps the earlier ones.</summary>
        public async Task RunAsync(List<ReconcileAction> actions, List<Outcome> outcomes)
        {
            foreach (var action in actions)
            {
                Outcome outcome;
                _unrecorded = null;
                try
                {
                    outcome = WithoutWrite(action) ?? await WriteAsync(action).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // The write calls turn their own exceptions into outcomes, so this is the ledger failing.
                    // Without it nothing remembers what was written: record the action and stop the run. The row
                    // must still say what happened to Plex or Shoko, not what happened to the ledger.
                    outcomes.Add(_unrecorded switch
                    {
                        { Status: Status.Applied } made => made with { Detail = Reasons.LedgerWriteFailed },
                        { } failed => failed,
                        null => new Outcome(action, Status.Failed, ex.GetType().Name),
                    });
                    throw;
                }
                order.Record(outcome);
                outcomes.Add(outcome);
            }
        }

        /// <summary>The outcome of an action that is not written this run, or <c>null</c> if it should be written.</summary>
        private Outcome? WithoutWrite(ReconcileAction action)
        {
            if (ledger.SeenSuccess(action))
                return new Outcome(action, Status.SkippedLedger);
            // Before the checks below: the admin has to confirm the library first, whatever else holds the action back.
            if (hold.Holds(action))
                return new Outcome(action, Status.Skipped, Reasons.LibraryNotConfirmed);
            if (holdBackReason is not null && action is { Kind: ActionKind.SetFileWatched, User: null })
                return new Outcome(action, Status.Skipped, holdBackReason);
            if (order.Waits(action))
                return new Outcome(action, Status.Skipped, Reasons.PrerequisiteNotApplied);
            if (!apply)
                return new Outcome(action, Status.DryRun);
            if (stop.IsCancellationRequested)
                return new Outcome(action, Status.Skipped, Reasons.Shutdown);
            if (Budget <= 0)
                return new Outcome(action, Status.Capped);
            return action.Kind == ActionKind.MarkPlexPlayed && PlexServerChanged()
                ? new Outcome(action, Status.Skipped, Reasons.PlexServerChanged)
                : null;
        }

        /// <summary>Asked right before each mark; once true it is not asked again, so a change back does not count.</summary>
        private bool PlexServerChanged() => _plexServerChanged = _plexServerChanged || plexServerChanged();

        private async Task<Outcome> WriteAsync(ReconcileAction action)
        {
            // R1: a pending ledger row goes in before the scrobble, so a crash right after Plex applied it still
            // leaves the item marked as the reconciler's (its lastViewedAt is then never used as an AniDB date).
            long? pending = action.Kind == ActionKind.MarkPlexPlayed ? ledger.Start(runId, action) : null;
            var outcome = action.Kind == ActionKind.MarkPlexPlayed
                ? await MarkPlayedAsync(action).ConfigureAwait(false)
                : await SetWatchedAsync(action).ConfigureAwait(false);
            if (outcome.Status == Status.Skipped)
            {
                // Nothing was written: no ledger row, and no cap use, except for the AniDB sync of a manual link
                // that Shoko already has watched. Every use of the cap is in this method.
                if (action is { ManualLink: true, User: null } && outcome.Detail == Reasons.ShokoAlreadyWatched
                    && await ResyncAlreadyWatchedAsync(action.FileId!.Value).ConfigureAwait(false))
                {
                    Budget--;
                }
                return outcome;
            }
            // A file that fails the re-check was never sent to Shoko, so it does not use the cap. Every other
            // failure does: the cap then also bounds the failures of one run while Shoko or Plex is down.
            if (outcome.Detail == Reasons.ShokoChanged)
                ShokoChanged++;
            else
                Budget--;
            outcome = outcome with { Before = AuditBefore(outcome) };
            _unrecorded = outcome;
            if (pending is { } row)
                ledger.Finish(row, outcome.Status, outcome.Detail, outcome.Before, outcome.After);
            else
                ledger.Record(runId, action, outcome.Status, outcome.Detail, outcome.Before, outcome.After);
            return outcome;
        }

        // The write itself is never cancelled half way (the stop token only gates starting one), so the ledger row
        // always gets its outcome; the clients bound each call with their own timeouts. For the same reason any
        // exception out of a write, a cancellation included, is that one action's failure and not a shutdown.
        private async Task<Outcome> MarkPlayedAsync(ReconcileAction action)
        {
            var before = ShokoAudit(null);
            try
            {
                await plex.MarkPlayedAsync(action.RatingKey!, CancellationToken.None).ConfigureAwait(false);
            }
            catch (PlexException ex)
            {
                return new Outcome(action, Status.Failed, ex.Message, before);
            }
            catch (Exception ex)
            {
                return new Outcome(action, Status.Failed, ex.GetType().Name, before);
            }
            return new Outcome(action, Status.Applied, "", before, new Dictionary<string, object?> { ["plex_played"] = true });
        }

        /// <summary>Re-check the file, read the user's data, then save. A stop between those steps skips the rest.</summary>
        private async Task<Outcome> SetWatchedAsync(ReconcileAction action)
        {
            ShokoUserStats? stats = null;
            var fileId = action.FileId!.Value;
            var when = action.When!.Value;
            try
            {
                if (snapshots.GetVideo(fileId) is not { } current || ShokoChangedSince(action, current))
                    return new Outcome(action, Status.Failed, Reasons.ShokoChanged, ShokoAudit(null));
                if (stop.IsCancellationRequested)
                    return new Outcome(action, Status.Skipped, Reasons.Shutdown);
                stats = watches.ReadStats(fileId, action.User?.ShokoUserId);
                if (stats.Watched)
                    return new Outcome(action, Status.Skipped, Reasons.ShokoAlreadyWatched); // never overwrite
                if (stop.IsCancellationRequested)
                    return new Outcome(action, Status.Skipped, Reasons.Shutdown);
                await watches.WriteWatchedAsync(fileId, when, CancellationToken.None, action.User?.ShokoUserId).ConfigureAwait(false);
            }
            catch (ShokoException ex)
            {
                return new Outcome(action, Status.Failed, ex.Message, ShokoAudit(stats));
            }
            catch (Exception ex)
            {
                // e.g. Shoko's own services throwing while the file is being re-read: fail this action only
                return new Outcome(action, Status.Failed, ex.GetType().Name, ShokoAudit(stats));
            }
            var written = new Dictionary<string, object?>
            {
                ["shoko_last_watched_at"] = IsoTime.Utc(ShokoWatchWriter.TruncateToSeconds(when)),
            };
            var detail = action is { ManualLink: true, User: null } ? await RunGenericSyncAsync(fileId).ConfigureAwait(false) : "";
            return new Outcome(action, Status.Applied, detail, ShokoAudit(stats), written);
        }

        /// <summary>
        /// Shoko already has the manual link watched, so nothing is written, but its AniDB generic entries may still
        /// be missing: sync them. True when that used one unit of the write budget, so a backlog is spread over
        /// several runs. (The budget was checked before the action started, so a unit is there to use.) The action
        /// leaves no ledger row and is planned again on the next run, so a file is synced at most once a day:
        /// otherwise a sync that changes nothing would use the budget of later writes on every run. A busy answer
        /// tried nothing: it uses no unit and is not remembered.
        /// </summary>
        private async Task<bool> ResyncAlreadyWatchedAsync(int fileId)
        {
            if (!resyncs.TryBegin(fileId))
                return false;
            var result = await RunGenericSyncAsync(fileId).ConfigureAwait(false);
            logger.LogInformation("Manual link {FileId} already watched in Shoko; AniDB generic sync: {Result}", fileId, result);
            if (result != Reasons.AnidbSyncBusy)
                return true;
            resyncs.Forget(fileId);
            return false;
        }

        /// <summary>True after a sync of this run found Shoko's MyList sync busy, until one is queued (so got through) again.</summary>
        private bool _syncBusy;

        /// <summary>
        /// The port never throws and answers <c>anidb_sync_failed</c> when the stop token cancels it; this keeps even a
        /// broken one from changing the action's status. After a busy answer the next files of the run ask once
        /// instead of waiting and retrying in turn, which would hold the run for seconds per file.
        /// </summary>
        private async Task<string> RunGenericSyncAsync(int fileId)
        {
            try
            {
                var result = await genericSync.SyncAsync(fileId, stop, retryWhenBusy: !_syncBusy).ConfigureAwait(false);
                // Only a sync that got through shows the lock is free again. A failure or a skip can be answered
                // before Shoko's lock is even asked for, so it leaves the flag as it is.
                if (result == Reasons.AnidbSyncBusy)
                    _syncBusy = true;
                else if (result == Reasons.AnidbGenericQueued)
                    _syncBusy = false;
                return result;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "AniDB generic sync for manual link {FileId} threw", fileId);
                return Reasons.AnidbSyncFailed;
            }
        }

        /// <summary>
        /// Shoko may have re-linked or replaced the file since planning: only write if it still has the same
        /// manual-link flag, the same fid (recognised files only), the same episodes, and the exact path the Plex
        /// item matched.
        /// </summary>
        private static bool ShokoChangedSince(ReconcileAction action, ShokoVideoEntry current) =>
            current.ManualLink != action.ManualLink
            || (!action.ManualLink && (current.AniDBFileId is null || current.AniDBFileId != action.Fid))
            || !current.EpisodeIds.Order().SequenceEqual(action.Eids.Order())
            || action.MatchedPath is null
            || !current.AbsolutePaths.Contains(action.MatchedPath);

        private static Dictionary<string, object?> ShokoAudit(ShokoUserStats? stats) => new()
        {
            ["shoko_last_watched_at"] = stats is null || stats.LastWatchedAt is null ? null : IsoTime.Utc(stats.LastWatchedAt),
            ["shoko_watched_count"] = stats?.WatchedCount,
        };

        /// <summary>
        /// State before the write: the snapshot's view of the fid (the owner's MyList, so empty for a mapped user),
        /// Plex viewCount, the user's Shoko data.
        /// </summary>
        private Dictionary<string, object?> AuditBefore(Outcome outcome)
        {
            var anidb = outcome.Action.User is null ? fileState(outcome.Action.Fid) : null;
            var audit = new Dictionary<string, object?>
            {
                ["anidb_state"] = anidb?.State,
                ["anidb_viewdate"] = anidb?.ViewedAt is null ? null : IsoTime.Utc(anidb.ViewedAt),
                ["plex_view_count"] = outcome.Action.PlexViewCount,
            };
            foreach (var (key, value) in outcome.Before ?? new Dictionary<string, object?>())
                audit[key] = value;
            return audit;
        }
    }
}
