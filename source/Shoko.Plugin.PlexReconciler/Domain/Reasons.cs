namespace Shoko.Plugin.PlexReconciler.Domain;

/// <summary>
/// The reason and detail strings of reports, run results and the ledger. They are stored and compared as written,
/// so a value here never changes.
/// </summary>
public static class Reasons
{
    // ---- why the planner reports an item instead of acting on it (CSV reason) ----

    public const string NoShokoMatch = "no_shoko_match";

    /// <summary>No path of a film is known to Shoko: expected in a movie library that also holds other films.</summary>
    public const string FilmNotInShoko = "film_not_in_shoko";

    public const string AmbiguousPath = "ambiguous_path";
    public const string FallbackMatch = "fallback_match";
    public const string Unrecognised = "unrecognised";
    public const string ManualLink = "manual_link";
    public const string NoEpisodes = "no_episodes";
    public const string EidMismatch = "eid_mismatch";
    public const string MultiVersion = "multi_version";
    public const string NotInSnapshot = "not_in_snapshot";
    public const string PartialEpisode = "partial_episode";
    public const string PlexMarkedByReconciler = "plex_marked_by_reconciler";
    public const string NoDate = "no_date";
    public const string UnknownFileAge = "unknown_file_age";
    public const string PredatesFile = "predates_file";
    public const string StaleSnapshot = "stale_snapshot";
    public const string IgnorePolicy = "ignore_policy";
    public const string NoPlayback = "no_playback";

    /// <summary>
    /// A re-watch that needs several first watches of the same run. A later run plans it once they are all written, so
    /// later dates of this run wait for it.
    /// </summary>
    public const string MultiplePrerequisites = "multiple_prerequisites";

    /// <summary>
    /// The item depends on a multi-episode file the MyList snapshot holds only some episode rows of (Shoko's cache
    /// keeps one row per MyList id), so its watch state is not known.
    /// </summary>
    public const string SnapshotIncompleteMultiEpisode = "snapshot_incomplete_multi_episode";

    /// <summary>A webhook or token trigger named an item Plex has not recorded as played yet; another re-check follows.</summary>
    public const string DeferredNotPlayedYet = "deferred_not_played_yet";

    /// <summary>The third re-check also found the item unplayed in Plex; no more follow.</summary>
    public const string RecheckGaveUp = "recheck_gave_up";

    // ---- why a mapped user was left out of a run (CSV reason) ----

    /// <summary>The pair's Shoko user is gone, is the owner's, or is Shoko's AniDB user.</summary>
    public const string UserMappingInvalid = "user_mapping_invalid";

    /// <summary>Plex or Shoko failed while the user's data was read.</summary>
    public const string UserReadFailed = "user_read_failed";

    // ---- what a run has to say about a selected Plex library (CSV reason) ----

    /// <summary>Plex no longer lists the library, so the run did not read it.</summary>
    public const string LibraryUnavailable = "library_unavailable";

    /// <summary>The library holds neither TV shows nor films, so the run did not read it.</summary>
    public const string LibraryUnsupported = "library_unsupported";

    /// <summary>The movie library has films, and no path of any of them is known to Shoko.</summary>
    public const string LibraryWithoutMatch = "library_without_match";

    /// <summary>
    /// The movie library was not confirmed in the library picker for the current Plex address: it was selected before
    /// this plugin synced films, or the address has changed since. Also the reason of a TV library's action that waits
    /// for a held film.
    /// </summary>
    public const string LibraryNotConfirmed = "library_not_confirmed";

    // ---- why the planner plans a write (CSV reason) ----

    public const string AniDbEpisodeWatched = "anidb_episode_watched";
    public const string NewWatch = "new_watch";
    public const string RewatchNewRelease = "rewatch_new_release";

    // ---- what a run has to say about a resume position (CSV reason) ----

    public const string PositionPlexNewer = "position_plex_newer";
    public const string PositionShokoNewer = "position_shoko_newer";

    /// <summary>Both positions changed and it is not certain which change is the newer one, so neither is copied.</summary>
    public const string PositionConflict = "position_conflict";

    /// <summary>Shoko's positions could not be read, so the run copied none.</summary>
    public const string PositionsUnreadable = "positions_unreadable";

    // ---- why a resume position was not copied (start of the CSV detail) ----

    /// <summary>A side changed between planning and writing.</summary>
    public const string PositionChanged = "position_changed";

    /// <summary>
    /// Plex took the request and still shows the old position. Also the detail of the positions a run no longer
    /// tries to write to Plex because the last two were not saved.
    /// </summary>
    public const string PositionNotSaved = "position_not_saved";

    /// <summary>
    /// Plex can count an item as played from its first credits marker on, so a position there is not copied to Plex.
    /// Also when it can't be read where that marker starts.
    /// </summary>
    public const string PositionInCredits = "position_in_credits";

    public const string PositionPlaying = "position_playing";

    /// <summary>
    /// Plex did not say what is being played, so the run writes no position to Plex, or it did not answer where the
    /// last two items are, so the run copies no further position at all.
    /// </summary>
    public const string PositionPlexUnknown = "position_plex_unknown";

    // ---- why the runner did not write a planned action (CSV and ledger detail) ----

    /// <summary>An earlier watch date of the same user and episode is not written yet, so this one waits for it.</summary>
    public const string PrerequisiteNotApplied = "prerequisite_not_applied";
    public const string Shutdown = "shutdown";
    public const string ShokoAlreadyWatched = "shoko_already_watched";

    /// <summary>The Plex address or token changed during the run, so the R1 mark was not sent to another server.</summary>
    public const string PlexServerChanged = "plex_server_changed";

    /// <summary>An applied ledger row cannot be read, so no watch date of the Plex owner is written in the run.</summary>
    public const string LedgerRowUnreadable = "ledger_row_unreadable";

    /// <summary>A PXAR ledger dropped into the data directory has not been imported, so no watch date of the Plex owner is written in the run.</summary>
    public const string PxarLedgerNotImported = "pxar_ledger_not_imported";

    // ---- the outcome of the AniDB generic-entry sync of a manually linked video (CSV and ledger detail) ----

    public const string AnidbGenericQueued = "anidb_generic_queued";
    public const string AnidbNothingPlanned = "anidb_nothing_planned";
    public const string AnidbSyncBusy = "anidb_sync_busy";
    public const string AnidbSyncFailed = "anidb_sync_failed";
    public const string AnidbNotAnidbUser = "anidb_not_anidb_user";

    /// <summary>The write was made and the ledger then failed to record it (CSV detail of the partial report).</summary>
    public const string LedgerWriteFailed = "ledger_write_failed";

    /// <summary>The pre-write re-check failed. Also a key of <c>RunResult.Counts</c>.</summary>
    public const string ShokoChanged = "shoko_changed";

    /// <summary>Key of <c>RunResult.Counts</c> for a run that found no MyList snapshot.</summary>
    public const string SnapshotUnavailable = "snapshot_unavailable";
}
