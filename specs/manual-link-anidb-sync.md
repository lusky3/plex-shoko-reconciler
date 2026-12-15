# Manually linked files: watched on AniDB through generic entries

Status: proposed. Target release: 0.1.0-rc.7 (after the R3 rename, PR #25).

## Problem

A file linked to its episode by hand in Shoko has a release from the `User` provider and no AniDB file id. The planner reports it as R4 `unrecognised` (no fid) or `manual_link`, so a Plex play never reaches Shoko or AniDB, and an episode watched on AniDB never marks the Plex item played.

AniDB has no file entry for such a file, but it does have a generic MyList entry per episode (anime id, episode type, episode number). Shoko 6 already uses those for manual links. The plugin now writes for manual links and asks Shoko to bring the generic entries up to date.

## Scope

In:

- R1 and R2 for items whose Shoko file is manually linked, judged by episode.
- After an R2 write for a manual link, a scoped Shoko MyList sync limited to the generic entries of that file's episodes.

Out:

- R3 (re-watch of a newer release) for manual links. A generic entry belongs to the episode, not the file, so there is no newer release to compare.
- Changing Shoko settings. Whether Shoko adds generic entries at all is Shoko's `AniDb.MyList.AddFiles` setting; the plugin can't override it.
- Any write to AniDB other than generic-entry additions and watched-state exports for the written file's episodes.

## Behaviour

### Planner

A file is a manual link when `ShokoVideoEntry.ManualLink` is true. Its `AniDBFileId` is ignored.

1. Step 4 (`unrecognised`) applies only to files with no fid that are not manual links.
2. Step 5 no longer reports. The `manual_link` reason stays defined and labelled so older reports still read, but the planner no longer emits it.
3. Step 6 (`no_episodes`) applies unchanged. Step 7 (`eid_mismatch`) and the `snapshot_incomplete_multi_episode` check skip manual links, also one that still carries a fid: what the MyList holds for an ignored fid says nothing about the file.
4. R1 is unchanged: it is already judged by episode.
5. A played item with one manually linked file:
   - every episode of the file watched (snapshot, ledger, or planned): no action;
   - none watched: R2 exactly as for a recognised file (same date rules, same `plex_marked_by_reconciler`, `stale_snapshot`, `predates_file` and other checks);
   - some watched: R4 `partial_episode`.
   The `not_in_snapshot` check does not apply to manual links.
6. A SET action for a manual link carries `ManualLink = true` and `Fid = null`.

### Executor

1. The pre-write re-read fails as `shoko_changed` when the file's manual-link flag differs from the planned one, when its episodes or matched path changed, or (recognised files only) when its fid changed.
2. Write to Shoko exactly as today.
3. For a manual link, after the Shoko write succeeds, sync the file's generic entries (below). Also sync when the write is skipped as `shoko_already_watched`, since that is the case where Shoko is watched but AniDB may not be.
4. The sync never changes the action's status. An applied write stays `applied`; its CSV `detail` holds the sync result. A skipped `shoko_already_watched` keeps that detail and logs the sync result. An applied write is never synced again, because its ledger row is `applied`: a busy or failed sync is not retried by the plugin, and Shoko's next MyList sync (with `AddFiles` on) or its Sync MyList action can add the entry.
5. Dry runs, the cap, hold-backs and the ledger work as for any SET. The ledger already accepts a null fid. Each sync on the `shoko_already_watched` path uses one unit of the "Max writes per run" budget, so a backlog of them cannot make unbounded Shoko and AniDB calls in one run; when the budget is spent the action is `capped` and waits for a later run. This action leaves no ledger row, so the planner plans it again on every run until the MyList shows the entries. To keep a sync that changes nothing (`anidb_not_anidb_user`, `anidb_nothing_planned`, busy, failed) from using the budget of later writes on every run, a file is synced on this path at most once per 24 hours, whatever the sync answered, except `anidb_sync_busy`, which tried nothing, uses no budget and is not remembered; within that time the action is `skipped` as `shoko_already_watched` with no sync and no budget used. The memory of it is not stored, so after a restart each file may be synced once more.

### Generic-entry sync

For the written video:

1. If the configured Shoko user is not the AniDB user (`IUser.IsAnidbUser`), skip: `anidb_not_anidb_user`.
2. Episodes: the video's Shoko episodes (`IVideo.Episodes`).
3. Ask Shoko for a plan only: `IMylistService.SyncAsync(episodes, options)` with
   `PlanOnly = true, Targets = Episodes, ReadWatched = false, ReadUnwatched = false, SetWatched = true, SetUnwatched = false, WatchedSyncMode = TrustLocal, UpdateStates = false, DeleteType = DeleteLocalOnly`, and `FetchMode` left unset.
4. Keep only the steps that are `ExportEntryAddition` or `ExportWatchedState`, name no video (`Video is null`), name an AniDB episode linked to this video, and carry a watched date (`WatchedAt` not null).
5. None left: `anidb_nothing_planned`. Otherwise apply them with `IMylistService.ApplySyncPlanAsync(plan with { Actions = kept })`: `anidb_generic_queued`. The plan Shoko returned is passed back with only its steps replaced. In Shoko.Abstractions 6.0.0 a plan has two properties, `Actions` and `CreatedAt`, so nothing else travels with it; a test pins that, and fails when a later Shoko adds a property, so that whether the new one may pass through unfiltered is decided then.

Shape check. The plugin is built against one Shoko.Abstractions version and runs inside whatever Shoko is installed, so the build-time test alone does not see a server update. `ShokoSyncShape` lists the public properties this plugin version knows of `MylistSyncPlan`, `MylistSyncAction` and `MylistSyncOptions`. Before step 3, the sync compares them with the types of the running Shoko. If any of the three has a property that is not listed, nothing is asked of Shoko: the result is `anidb_sync_failed`, and one Warning (once, not per file) names the unknown properties as `Type.Property`. The Shoko write is not affected. A removed property is not checked: using it fails by itself. The check comes after the AniDB-user check, so a non-AniDB user still gets `anidb_not_anidb_user`.
6. Either call returning null means another MyList sync holds Shoko's lock. Retry the whole sequence up to 3 attempts in total, 2 seconds apart; then `anidb_sync_busy`. After one busy answer in a run, the next files of that run ask once with no wait (each would otherwise hold the run for about 4 seconds), until a sync gets through again. Only `anidb_generic_queued` counts as getting through: a failed or skipped sync can be answered before Shoko's lock is asked for, so it shows nothing about the lock.
7. Any exception: `anidb_sync_failed`, logged as a warning with the exception. It never fails the action.

Shoko queues the AniDB calls as jobs, so `anidb_generic_queued` means queued, not confirmed. The next MyList snapshot shows the result.

## Acceptance criteria

1. A played manual-link item with no watched episode in the MyList plans an R2 SET with `Fid = null`, `ManualLink = true`.
2. A never-played manual-link item whose episodes all have watched generic entries plans R1.
3. A played manual-link item whose episodes are all watched plans nothing; partially watched reports `partial_episode`.
4. A file with no fid that is not a manual link still reports `unrecognised`.
5. A manual link never plans R3.
6. The executor fails a SET as `shoko_changed` when a planned manual link is no longer one, and when a planned recognised file became one.
7. After an applied manual-link SET, the sync runs once and the outcome detail is its result. A recognised file never triggers it.
8. A `shoko_already_watched` manual-link SET still runs the sync.
9. The plan filter drops imports, removals, no-ops, file-entry steps (`Video` set), steps for other episodes and steps without a watched date.
10. Null from Shoko is retried 3 times, then `anidb_sync_busy`; an exception gives `anidb_sync_failed`; neither changes the action status.
11. A non-AniDB user gives `anidb_not_anidb_user` and calls neither Shoko method.
12. The new detail values have labels on the plugin pages, and README and SPEC describe the new behaviour.
13. A `shoko_already_watched` manual link is synced at most once per 24 hours; a second run within that time makes no sync call and uses no budget, so with `MaxWrites = 1` a later recognised file is written on the second run, whatever the sync answered.
16. The package's `MylistSyncPlan`, `MylistSyncAction` and `MylistSyncOptions` have exactly the public properties `ShokoSyncShape.Known` lists; a test fails when that changes.
17. With an unknown property on a running sync type, the sync calls neither Shoko method, answers `anidb_sync_failed`, and logs one Warning naming the property, however many files are synced.
15. After a busy sync, later syncs of the same run are asked not to retry; a sync that gets through turns retrying back on. A busy sync on the `shoko_already_watched` path uses no budget and runs again on the next run.
14. A manual link that still carries a fid is never `eid_mismatch` and never `snapshot_incomplete_multi_episode`.
