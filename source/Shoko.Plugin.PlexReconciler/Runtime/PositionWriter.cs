using Microsoft.Extensions.Logging;
using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Plex;
using Shoko.Plugin.PlexReconciler.Shoko;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>What became of one copy.</summary>
/// <param name="Detail">A reason or an error; empty when the position was copied.</param>
/// <param name="TargetMs">After a copy: what the written side holds.</param>
/// <param name="Moved">After <c>position_changed</c>: the pair as it is now, if it can still be decided on.</param>
internal sealed record CopyResult(Status Status, string Detail = "", long TargetMs = 0, PositionPair? Moved = null);

/// <summary>
/// The writes of one run: reads both sides again before each, and looks whether Plex saved it. It remembers what
/// keeps the run from further writes, and asks for nothing more once that is known.
/// </summary>
internal sealed class PositionWriter(
    IPlexPositions plex,
    IOwnerPositions shoko,
    TimeProvider time,
    ILogger logger,
    PositionRun run,
    PositionDecider decider,
    CancellationToken stop)
{
    /// <summary>After this many positions in a row that Plex did not save, a run writes no more to Plex.</summary>
    private const int MaxUnsavedInARow = 2;

    /// <summary>
    /// After this many items in a row for which Plex gave no answer when they were read again, a run asks it nothing
    /// more: each request to a server that hangs takes the whole timeout.
    /// </summary>
    private const int MaxUnansweredReadsInARow = 2;

    /// <summary>How long to wait before each look at whether Plex saved a position.</summary>
    private static readonly TimeSpan[] ReadBackDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)];

    private int _budget = run.Budget;
    private int _unsavedInARow;
    private int _unansweredReadsInARow;
    private bool _serverChanged;
    private bool _writeForbidden;
    private bool _sessionsUnreadable;

    /// <summary>Copies the position the verdict names, or says why not. Copies and failures use the budget.</summary>
    public async Task<CopyResult> CopyAsync(PositionPair pair, PositionVerdict verdict)
    {
        var result = WithoutWrite(verdict) ?? await WriteAsync(pair, verdict).ConfigureAwait(false);
        if (result.Status is Status.Applied or Status.Failed)
            _budget--;
        return result;
    }

    /// <summary>Why nothing is asked or written for a copy, or <c>null</c> when it should be tried.</summary>
    private CopyResult? WithoutWrite(PositionVerdict verdict)
    {
        if (stop.IsCancellationRequested)
            return new CopyResult(Status.Skipped, Reasons.Shutdown);
        if (_budget <= 0)
            return new CopyResult(Status.Capped);
        // For a write to Shoko too: Plex is read again before it, and that would be the other server.
        if (SettingsChanged())
            return new CopyResult(Status.Skipped, Reasons.PlexServerChanged);
        if (PlexIsGivenUp)
            return new CopyResult(Status.Skipped, Reasons.PositionPlexUnknown);
        if (verdict != PositionVerdict.ToPlex)
            return null;
        if (_unsavedInARow >= MaxUnsavedInARow)
            return new CopyResult(Status.Skipped, Reasons.PositionNotSaved);
        return _sessionsUnreadable ? new CopyResult(Status.Skipped, Reasons.PositionPlexUnknown) : null;
    }

    private async Task<CopyResult> WriteAsync(PositionPair pair, PositionVerdict verdict)
    {
        var problem = await CheckAsync(pair, verdict).ConfigureAwait(false);
        // Asked after the reads and right before the write: what another server answered says nothing.
        if (SettingsChanged())
            return new CopyResult(Status.Skipped, Reasons.PlexServerChanged);
        if (problem is not null)
            return problem;
        if (stop.IsCancellationRequested)
            return new CopyResult(Status.Skipped, Reasons.Shutdown);
        return verdict == PositionVerdict.ToPlex
            ? await SaveToPlexAsync(pair).ConfigureAwait(false)
            : await SaveToShokoAsync(pair).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads both sides again (A-1), and for a write to Plex what is being played (A-2). The sides come last, so
    /// that as little time as possible passes before the write. Null when nothing speaks against it.
    /// </summary>
    private async Task<CopyResult?> CheckAsync(PositionPair pair, PositionVerdict verdict)
    {
        if (verdict == PositionVerdict.ToPlex)
        {
            try
            {
                if (await plex.IsPlayingAsync(pair.Key, stop).ConfigureAwait(false))
                    return new CopyResult(Status.Skipped, Reasons.PositionPlaying);
            }
            catch (Exception ex)
            {
                if (PositionErrors.IsStop(ex, stop))
                    return new CopyResult(Status.Skipped, Reasons.Shutdown);
                _sessionsUnreadable = true;
                logger.LogWarning("Plex did not say what is being played ({Error}); no resume position is written to Plex in this run", PositionErrors.TextOf(ex));
                return new CopyResult(Status.Skipped, Reasons.PositionPlexUnknown);
            }
        }
        try
        {
            var now = await ReadAgainAsync(pair).ConfigureAwait(false);
            // The verdict is compared too: a new time can make it uncertain which side is newer.
            if (now is null
                || !PositionPlanner.Same(now.PlexMs, pair.PlexMs)
                || !PositionPlanner.Same(now.ShokoMs, pair.ShokoMs)
                || await decider.DecideAsync(now).ConfigureAwait(false) != verdict)
            {
                return new CopyResult(Status.Skipped, Reasons.PositionChanged, Moved: now);
            }
            // Plex can count an item as played from there on, whatever the threshold is (I-5).
            return verdict == PositionVerdict.ToPlex && pair.ShokoMs >= now.Item.FirstCreditsMs
                ? new CopyResult(Status.Skipped, Reasons.PositionInCredits)
                : null;
        }
        catch (Exception ex)
        {
            return Failure(pair, ex);
        }
    }

    /// <summary>Both sides as they are now; <c>null</c> when the item is gone, watched, no longer this file or without a readable position.</summary>
    public async Task<PositionPair?> ReadAgainAsync(PositionPair pair)
    {
        PlexItem? item;
        try
        {
            item = await plex.GetItemAsync(pair.Key, stop).ConfigureAwait(false);
            _unansweredReadsInARow = 0;
        }
        catch (Exception ex) when (!PositionErrors.IsStop(ex, stop))
        {
            // An error answer comes quickly, so it is no sign of a server that hangs.
            _unansweredReadsInARow = ex is PlexException { Kind: PlexFailureKind.NoAnswer } ? _unansweredReadsInARow + 1 : 0;
            if (PlexIsGivenUp)
            {
                decider.StopAsking();
                logger.LogWarning("Plex did not answer for {Count} items in a row; no further resume position is copied in this run", _unansweredReadsInARow);
            }
            throw;
        }
        var position = shoko.Read(pair.FileId);
        return item is not { ViewOffsetMs: not null, ViewCount: <= 0 } || item.Paths != pair.Item.Paths || position.Watched || position.OwnTimeline
            ? null
            : pair with { Item = item, Shoko = position };
    }

    public bool PlexIsGivenUp => _unansweredReadsInARow >= MaxUnansweredReadsInARow;

    // Neither save gets the stop token: once started, a write completes and its result is stored.
    private async Task<CopyResult> SaveToShokoAsync(PositionPair pair)
    {
        try
        {
            var saved = await shoko.SaveAsync(pair.FileId, pair.PlexMs).ConfigureAwait(false);
            return new CopyResult(Status.Applied, TargetMs: saved.PositionMs);
        }
        catch (Exception ex)
        {
            return ShokoHolds(pair) is { } held ? new CopyResult(Status.Applied, TargetMs: held) : Failure(pair, ex);
        }
    }

    /// <summary>After a save that threw: Shoko's position, if it is the copied one all the same.</summary>
    private long? ShokoHolds(PositionPair pair)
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

    private async Task<CopyResult> SaveToPlexAsync(PositionPair pair)
    {
        var failure = new CopyResult(Status.Failed, Reasons.PositionNotSaved);
        // Before it, because Plex can send a webhook about the write before it has answered.
        run.WritingToPlex?.Invoke(pair.Key, pair.FileId);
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
            return new CopyResult(Status.Applied, TargetMs: pair.ShokoMs);
        }
        _unsavedInARow++;
        return failure;
    }

    /// <summary>Whether Plex shows the copied position (A-6). A stop ends the waiting, not the look that follows it.</summary>
    private async Task<bool> PlexShowsAsync(PositionPair pair)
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
                if (item?.ViewOffsetMs is { } shown && PositionPlanner.Same(shown, pair.ShokoMs) && !ServerChanged())
                    return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning("The position of Plex item {RatingKey} could not be read back ({Error})", pair.Key, PositionErrors.TextOf(ex));
            }
        }
        return false;
    }

    private CopyResult Failure(PositionPair pair, Exception ex)
    {
        if (PositionErrors.IsStop(ex, stop))
            return new CopyResult(Status.Skipped, Reasons.Shutdown);
        var error = PositionErrors.TextOf(ex);
        logger.LogWarning("The resume position of Plex item {RatingKey} and Shoko file {FileId} was not copied ({Error})", pair.Key, pair.FileId, error);
        return new CopyResult(Status.Failed, error);
    }

    /// <summary>Once true it is not asked again, so a change back does not count.</summary>
    private bool ServerChanged() => _serverChanged = _serverChanged || run.PlexServerChanged();

    /// <summary>
    /// The same for every setting that forbids a write. It says nothing about a write already made, so the read-back asks
    /// for the server only.
    /// </summary>
    public bool SettingsChanged() => ServerChanged() || (_writeForbidden = _writeForbidden || run.WriteForbidden?.Invoke() == true);
}
