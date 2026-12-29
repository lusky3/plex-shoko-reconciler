# Run when Shoko marks a file watched

Status: fix for `EnableR1EventTrigger`, planned in LUS-161. Target: the next release candidate after `0.1.0-rc.10`.
The version number is not changed here.

## Intent

With `EnableR1EventTrigger` on, a watch by the AniDB user in a Shoko player should reach Plex soon: the plugin runs
once the watch is on AniDB's MyList and R1 can plan it.

## Findings

Read in the source of Shoko 6.0.0 and 6.0.1 (tags `v6.0.0`, `v6.0.1`). The two tags agree on every point below.
Nothing here was seen on a live server.

- `UserDataService.SaveVideoUserDataInternal` raises `VideoUserDataSaved` inside the save. Only after that does it call
  `MylistService.ScheduleUpdateVideo`, which queues `UpdateAniDBMylistEntryJob`. Shoko's MyList cache changes when
  AniDB has answered that rate-limited job. A run that starts on the event reads the MyList before the watch is
  there, so R1 is not planned and nothing tries again.
- `IsWatched` stays true for a file watched earlier. Shoko raises the event for each position a player saves
  (`PlaybackStart`, `PlaybackPause`, `PlaybackResume`, `PlaybackProgress`), so each of them started a full run.
  Measured: 10 `PlaybackProgress` saves, each after the queue was emptied, gave 10 full runs.
- The event is raised for every Shoko user. Only the user with `IsAnidbUser` reaches the MyList.
- `IMylistService.GetEntriesAsync(Cache | IgnoreTimeCheck)` is safe to call. `MylistService.ResolveFetchMode` keeps a
  mode as it is when it has any of `Http | Udp | Cache` (`TransportFlags`), so the setting's `Http` is not added.
  `GetEntriesAsync` returns the cache when it is not empty. With an empty cache it skips the `Http` branch and returns
  `mylistCache.GetAll()`, which at most loads Shoko's own cache file. No HTTP or UDP request happens in either case.
- `UserDataService` syncs to AniDB only when `AniDb.MyList.SetWatched` is on (default true). When it is off, the MyList
  never shows the watch.

## Decisions

- **Check times** after the save: 15 s, 1 min, 5 min, 15 min and 1 h. The first is meant for an idle job
  queue, which should finish a single watch in seconds (an expectation, not measured). Each later gap is about
  three times the one before, so a busy queue (a batch of watches ahead of this one) is still covered, and the
  last check is one hour after the save. After it the plugin gives up with one log line; the poll, if on, and any
  later run are the safety net. Five checks cost at most five reads of Shoko's cache per watch, and all files due in one
  pass share one read.
- "About now" for a first sight of a playback save is 5 minutes either way, the same skew
  `SnapshotFreshness.FutureSkew` allows.
- At most 10,000 files are remembered (user and file, least recently seen first out) and at most 500 wait for the MyList.
- State is in memory only. A restart drops what waits; the poll or the next run picks the watch up.

## Acceptance criteria

Handler (`ShokoWatchTrigger.OnSaved`), inside Shoko's save:

1. While `EnableR1EventTrigger` is off nothing is queued, kept or waited for, and what waited is dropped.
2. The handler does not read the MyList, does no I/O, and never throws, also when the settings cannot be loaded or
   Shoko's objects throw.
3. A save of a Shoko user that is not the AniDB user is ignored.
4. A save the plugin itself made (`IsWriting`) queues and waits for nothing.
5. A save that is not watched (`IsWatched` false) starts nothing.
6. A watched save is new when `LastPlayedAt` or `PlaybackCount` differs from the last one seen for that user and file.
   A save with the same two values (a progress save of an old watch, a pause, a stream pick) starts nothing.
7. First sight of a file since Shoko started: with reason `PlaybackStart`, `PlaybackPause`, `PlaybackResume` or
   `PlaybackProgress` it is new only when `LastPlayedAt` is within 5 minutes of now. With any other reason
   (`None`, `UserInteraction`, `PlaybackEnd`, `Import`) it is new, also with an old date.
8. 10 `PlaybackProgress` saves of an old watch, each after the queue was emptied, queue no run and make no wait.

Waiting and checking (`CheckDueAsync`):

9. A new watch is remembered by file and is checked 15 s, 1 min, 5 min, 15 min and 1 h after the save, no sooner.
10. A check reads the MyList through `GetEntriesAsync(Cache | IgnoreTimeCheck)` only, once per pass however many
    files are due. Nothing else of Shoko's MyList API is called.
11. A file with an AniDB file id, not manually linked, is watched when the MyList has that file id watched. A manually
    linked file (or one without a file id) is watched when the MyList has any of its episodes watched.
12. When a file is watched on the MyList it stops waiting, and the pass queues one full apply run with source
    `shoko_event`. Several files resolved in one pass queue one run.
13. A pass that finds a file unwatched moves it on to the first check that is still ahead, so a long pause (a suspended
    host) does not cost one read per missed check. After the last check without a watch the file stops waiting and one log line says so. No run is queued.
14. A failing read of the cache counts as not watched yet, is logged at debug level, and does not throw.
15. Saving the same file again while it waits keeps its schedule (no extra entry, no restart of the clock).
16. Turning the setting off drops all waiting files, and the next pass makes no read.

Imports and bursts:

17. A save with reason `Import` and import source `AniDB` already shows on the MyList (Shoko does not send it back):
    it queues no per-file wait and costs no read. A burst of them queues one run, 15 s after the last import of the
    burst (at most 5 minutes after the first). An import from another source is sent to AniDB like any watch, so it waits
    like criterion 9.
18. When 500 files wait, a further watch is not lost silently: one full run is queued 5 minutes after the first one
    that did not fit. Memory stays bounded however many saves arrive.
19. At most 10,000 (user, file) pairs are remembered; the least recently seen is dropped first. A dropped file
    counts as a first sight (criterion 7).

Wiring and limits:

20. `Plugin.Setup` feeds every `VideoUserDataSaved` event to the handler after the position handler; a hosted
    service (`ShokoWatchTriggerLoop`) runs the checks on the clock. Nothing changes while the setting is off.
21. The plugin's own writes still trigger nothing (criterion 4, shown through `ShokoWatchWriter.IsWriting`).
22. The README and SPEC say that: a restart may drop what waits, and with Shoko's `SetWatched` MyList setting off
    the MyList never shows the watch, so the wait ends with a log line and no run.

Not verified on a live server: the timing of the MyList update. The values above are from reading the code.
