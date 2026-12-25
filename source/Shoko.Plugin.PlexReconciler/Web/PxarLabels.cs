using Shoko.Plugin.PlexReconciler.Domain;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>What the pages call a wire value, and one line on what it means.</summary>
public sealed record Label(string Name, string Description);

/// <summary>
/// Words for the wire values of reports, run meta files and the ledger. The wire values themselves stay in CSV, JSON
/// and URLs; the pages show these beside them.
/// </summary>
public static class PxarLabels
{
    public const string DryRun = "Dry run";
    public const string Apply = "Apply";

    public static readonly IReadOnlyList<(string Rule, string Description)> Rules =
    [
        ("R1", "Watched on AniDB. Will be marked played in Plex."),
        ("R2", "Watched in Plex. Will be recorded on the Shoko file."),
        ("R3", "A re-watch of a different release."),
        ("R4", "Could not be decided. Reported only."),
        ("R5", "A resume position that differs between Plex and Shoko."),
    ];

    /// <summary>In the order the pages list them.</summary>
    public static readonly IReadOnlyList<(string Wire, Label Label)> Statuses =
    [
        (Status.Applied.Value(), new Label("Applied", "The change was made.")),
        (Status.Failed.Value(), new Label("Failed", "The change was tried and did not succeed. The detail says why.")),
        (Status.DryRun.Value(), new Label(DryRun, "Nothing was changed. An apply run would make this change.")),
        (Status.Reported.Value(), new Label("Reported", "Needs your attention. Nothing was changed.")),
        (Status.Capped.Value(), new Label("Held back", "Over the Max writes per run setting. A later run makes the change.")),
        (Status.Skipped.Value(), new Label("Skipped", "Not written in this run. The detail says why.")),
        (Status.SkippedLedger.Value(), new Label("Already done", "The ledger shows this plugin already made the change.")),
    ];

    private static readonly Dictionary<string, Label> StatusLabels =
        Statuses.ToDictionary(s => s.Wire, s => s.Label, StringComparer.Ordinal);

    private static readonly Dictionary<string, Label> ReasonLabels = new(StringComparer.Ordinal)
    {
        [Reasons.NoShokoMatch] = new("No Shoko file at this path",
            "Shoko has no file at the path Plex reports. If Plex and Shoko see the files under different folders, add a Path map entry in the Rules panel on the Status page."),
        [Reasons.FilmNotInShoko] = new("Film not in Shoko", "Not in Shoko. Expected for films that aren't anime."),
        [Reasons.AmbiguousPath] = new("Path matches several Shoko files",
            "The Plex path matches more than one Shoko file, so none was chosen. A more specific Path map entry in the Rules panel on the Status page can settle it."),
        [Reasons.FallbackMatch] = new("Matched by folder and file name only",
            "Only the folder and file name match a Shoko file. That can be another show's episode of the same name, so nothing is written. Check the Path map in the Rules panel on the Status page."),
        [Reasons.Unrecognised] = new("Not recognised by AniDB", "Shoko has the file but AniDB has not identified it."),
        [Reasons.ManualLink] = new("Linked by hand (older reports)", "Older plugin versions reported files linked by hand in Shoko instead of writing for them."),
        [Reasons.NoEpisodes] = new("No episode linked", "Shoko has no episode for this file."),
        [Reasons.EidMismatch] = new("AniDB and Shoko disagree", "AniDB and Shoko link the file to different episodes, so nothing is written for it."),
        [Reasons.SnapshotIncompleteMultiEpisode] = new("Snapshot incomplete",
            "AniDB's list is missing an episode of a multi-episode file, so nothing is written for it. The next fresh read of the AniDB list should settle it. If it stays after a fresh read, AniDB and Shoko disagree about the file's episodes."),
        [Reasons.DeferredNotPlayedYet] = new("Not played in Plex yet",
            "A webhook named this item but Plex has no play for it: the webhook came before Plex recorded the play, or the item was not watched. It is checked again shortly, unless 200 items already wait for a check; the detail says which check this was."),
        [Reasons.RecheckGaveUp] = new("Still not played in Plex",
            "Plex still had no play for this item after three re-checks, so the plugin stopped checking. A later run (the poll, if on) picks up a later play."),
        [Reasons.MultiVersion] = new("Several files in one Plex item", "The Plex item combines several files, so a play cannot be tied to one of them."),
        [Reasons.NotInSnapshot] = new("Not in the MyList", "The file is not in the AniDB MyList that Shoko holds."),
        [Reasons.PartialEpisode] = new("Part of an episode", "The file covers only part of an episode, so one play does not mean the episode was watched."),
        [Reasons.PlexMarkedByReconciler] = new("Marked played by this plugin",
            "Plex shows the item as played because this plugin marked it. That is not a watch of this file, so no date goes to AniDB."),
        [Reasons.NoDate] = new("No watch date in Plex", "Plex shows the item as played but has no date for it."),
        [Reasons.UnknownFileAge] = new("File import date unknown", "Shoko does not know when it imported the file, so a Plex date cannot be tied to it."),
        [Reasons.PredatesFile] = new("Watched before the file existed", "The Plex watch date is older than the file in Shoko, so it was a watch of another file."),
        [Reasons.StaleSnapshot] = new("MyList stale or empty", "The Plex owner's watch date is held back until the MyList is available. Run 'Sync MyList' in Shoko."),
        [Reasons.IgnorePolicy] = new("Re-watch ignored by setting", "The Re-watch rule in the Rules panel on the Status page is Ignore."),
        [Reasons.NoPlayback] = new("No play in Plex history", "Plex history has no play of this release."),
        [Reasons.MultiplePrerequisites] = new("Waiting for earlier writes", "Several other writes have to be made first. A later run decides, and later watches of the same episodes wait for it."),
        [Reasons.UserMappingInvalid] = new("User pair not valid",
            "This Plex account's Shoko user cannot be used, so the account was left out of the run. The detail says why."),
        [Reasons.UserReadFailed] = new("User left out of this run",
            "Plex or Shoko failed while this user's plays or watches were read, so nothing was written for the user. The detail names the error. The next run tries again."),
        [Reasons.LibraryUnavailable] = new("Library not found in Plex",
            "Plex no longer lists this library, so the run left it out. Open \"Choose libraries\" on the Status page and save."),
        [Reasons.LibraryUnsupported] = new("Library type not supported",
            "Only TV and movie libraries are synced, so the run left this one out. Untick it under \"Choose libraries\" on the Status page."),
        [Reasons.LibraryWithoutMatch] = new("No film of this library is in Shoko",
            "None of its files has a path that Shoko knows. If the library holds anime, check the Path map in the Rules panel on the Status page."),
        [Reasons.LibraryNotConfirmed] = new("Movie library not confirmed",
            "It was selected before this plugin synced movies, or the Plex URL has changed since the libraries were saved, so nothing is written for it yet. An episode of a TV library with this reason waits for a film in such a library. Look at a dry run, then open \"Choose libraries\" on the Status page and save."),
        [Reasons.AniDbEpisodeWatched] = new("Episode watched on AniDB", "AniDB has the episode as watched and Plex does not."),
        [Reasons.NewWatch] = new("New watch in Plex", "Plex has a watch that AniDB does not."),
        [Reasons.RewatchNewRelease] = new("Re-watch of a newer release", "Plex has a watch of a newer release of an episode AniDB already has as watched."),
        [Reasons.PositionPlexNewer] = new("Position newer in Plex", "The resume position in Plex is copied to Shoko."),
        [Reasons.PositionShokoNewer] = new("Position newer in Shoko", "The resume position in Shoko is copied to Plex."),
        [Reasons.PositionConflict] = new("Positions differ",
            "Plex and Shoko have different positions and it is not certain which is newer, so neither is changed. Playing the item again on either side settles it."),
        [Reasons.PositionChanged] = new("Position changed meanwhile",
            "One side changed between planning and writing, so nothing was written. The next run looks again."),
        [Reasons.PositionInCredits] = new("Position in the credits",
            "Plex can count an item as played from its credits on, so this position is not copied to Plex."),
        [Reasons.PositionNotSaved] = new("Position not saved by Plex",
            "Plex accepted the request but still shows the old position, for this item or for two others before it. The next run tries again."),
        [Reasons.PositionPlaying] = new("Playing in Plex", "The item is being played, so its position in Plex is left alone."),
        [Reasons.PositionPlexUnknown] = new("Plex could not be checked",
            "Plex did not answer what is being played or where the item is, so this position was not copied. The next run tries again."),
        [Reasons.PositionsUnreadable] = new("Positions not read",
            "Shoko's positions could not be read, so none were copied in this run. The detail names the error."),
        [Reasons.PrerequisiteNotApplied] = new("Earlier write not made",
            "An earlier watch of the same episode is not written yet, and would be lost if this later one were written first. A full apply run writes them in order once the earlier one can be written. If this stays, look at the row of the earlier watch in a full run's report."),
        [Reasons.Shutdown] = new("Shoko was shutting down", "The run stopped before this write. The next run makes it."),
        [Reasons.ShokoAlreadyWatched] = new("Already watched in Shoko", "Shoko already has a watch date for the file. It is never overwritten."),
        [Reasons.AnidbGenericQueued] = new("Queued on AniDB", "The file's episodes were queued on AniDB as generic entries, with the watch date."),
        [Reasons.AnidbNothingPlanned] = new("Nothing to add on AniDB", "Shoko's MyList sync planned nothing for this file's episodes, so nothing was queued."),
        [Reasons.AnidbSyncBusy] = new("AniDB sync busy", "Another MyList sync was running in Shoko. The plugin does not retry a write it already made; Shoko's next MyList sync (with AddFiles on) or its Sync MyList action can add the entry."),
        [Reasons.AnidbSyncFailed] = new("AniDB sync failed", "Shoko's MyList sync failed for this file's episodes. The Shoko log says why. The plugin does not retry a write it already made; Shoko's next MyList sync (with AddFiles on) or its Sync MyList action can add the entry."),
        [Reasons.AnidbNotAnidbUser] = new("Not the AniDB user", "The reconciled Shoko user is not the user Shoko syncs with AniDB, so nothing was queued."),
        [Reasons.PlexServerChanged] = new("Plex server changed during the run",
            "The Plex address or token was changed while the run was going, so the item was not marked on another server. The next run makes it."),
        [Reasons.LedgerRowUnreadable] = new("Held back: ledger row unreadable",
            "A row of this plugin's ledger cannot be read, so no watch date of the Plex owner was written in this run. The status page names the row."),
        [Reasons.PxarLedgerNotImported] = new("Held back: PXAR ledger not imported",
            "pxar-ledger.sqlite is in the plugin's folder but was not imported, so no watch date of the Plex owner was written in this run. The Shoko log says why. Fix the file and restart Shoko, or remove it."),
        [Reasons.LedgerWriteFailed] = new("Written, but not recorded",
            "The change was made and this plugin's ledger then failed, so the run stopped. The ledger has no row for this change."),
        [Reasons.ShokoChanged] = new("File changed in Shoko", "The file changed in Shoko between planning and writing, so nothing was written."),
        [Reasons.SnapshotUnavailable] = new("MyList unavailable", "Shoko could not load the AniDB MyList."),
    };

    private static readonly Dictionary<string, string> Kinds = new(StringComparer.Ordinal)
    {
        [ActionKind.MarkPlexPlayed.Value()] = "Mark played in Plex",
        [ActionKind.SetFileWatched.Value()] = "Set watched in Shoko",
        [Wire.UserSetWatched] = "Set watched in Shoko",
        [ActionKind.Report.Value()] = "Reported only",
        [ActionKind.CopyPosition.Value()] = "Copy resume position",
    };

    private static readonly Dictionary<string, string> Sources = new(StringComparer.Ordinal)
    {
        [RunSources.WebUi] = "web UI",
        [RunSources.Poll] = "automatic poll",
        [RunSources.PlexWebhook] = "Plex webhook",
        [RunSources.TriggerToken] = "trigger URL",
        [RunSources.TriggerApiKey] = "trigger with API key",
        [RunSources.ShokoEvent] = "Shoko watch event",
        [RunSources.ScheduledAction] = "Shoko scheduled action",
        [RunSources.Recheck] = "re-check of a trigger",
        [RunSources.QuickAction] = "Shoko quick action",
    };

    /// <summary>The label of a status wire value; <c>null</c> for one this version does not know.</summary>
    public static Label? ForStatus(string wire) => StatusLabels.GetValueOrDefault(wire);

    /// <summary>The label of a reason or detail wire value; <c>null</c> for one this version does not know.</summary>
    public static Label? ForReason(string wire) => ReasonLabels.GetValueOrDefault(wire);

    /// <summary>The name of a count key: a status, <c>shoko_changed</c>, or the key itself when unknown.</summary>
    public static string ForCount(string key) => ForStatus(key)?.Name ?? ForReason(key)?.Name ?? key;

    /// <summary>What an action kind does, as a phrase; the wire value itself when unknown.</summary>
    public static string ForKind(string wire) => Kinds.GetValueOrDefault(wire, wire);

    /// <summary>What asked for a run, in words; the recorded value itself when unknown.</summary>
    public static string ForSource(string source) => Sources.GetValueOrDefault(source, source);

    /// <summary>"Dry run" for the run mode <c>plan</c>, "Apply" for <c>apply</c>.</summary>
    public static string ForMode(string mode) => mode == RunModes.Apply ? Apply : DryRun;
}

/// <summary>The <c>mode</c> values of a run meta file.</summary>
public static class RunModes
{
    public const string Apply = "apply";
    public const string DryRun = "plan";
}
