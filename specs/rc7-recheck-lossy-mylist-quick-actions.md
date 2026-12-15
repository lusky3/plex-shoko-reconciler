# rc.7: lossy MyList reads, webhook re-check and quick actions

## Scope

Three parts, each built test-first on its own branch. This spec is the binding authority for them.

- **Part A (planner):** stop deciding on a lossy MyList read. A multi-episode file whose snapshot lacks episode rows
  that Shoko's own file data has is treated conservatively.
- **Part B (runner and worker, Status page):** a webhook-triggered run that finds an item Plex has not yet marked
  played re-checks it later, reports the outcome, and the Status page tells the admin when this keeps happening.
- **Part C (actions):** "Sync with Plex" as a quick action on a series, an episode and a file in Shoko.

Files in scope: everything under `source/`, `README.md` and `specs/`. Out of scope, because an agent branch may not
change them: `.github/`, `scripts/`, `renovate.json`, `global.json`, `mise.toml`, `package.json`, `AGENTS.md` and
`Directory.Build.props`.

Two guarantees are unchanged: nothing is ever marked unwatched, and a dry run never writes. Neither the webhook token
nor the Plex token appears in any log line, report row or notice.

## Non-goals

- No Plex-side polling and no change to `PollMinutes`.
- No forced AniDB refetch.
- No Group action.
- No persistence of the re-check queue (see D-5).

## Findings

These numbers were checked on the live install on 2026-12-11. They are the reason for Part A and Part B.

- **Lossy MyList cache.** `GetEntriesAsync(Auto)` returns Shoko's cache while it is fresh and otherwise refetches
  from AniDB. The 2026-12-11 12:52 fetch returned 52028 rows, 51547 of them with a distinct MyList id. The cache
  afterwards holds 51548 rows, one per MyList id. 469 rows are missing from the cache, belonging to 254 files, and
  120 of the missing rows are watched rows. Example: file id 3634103 has episodes 290960 and 290961 in the fetch and
  only 290961 in the cache.
- **Effect.** Runs that read the lossy cache report false `eid_mismatch` rows, and can think an episode is unwatched
  on AniDB when its only watched row was dropped. The second effect can plan a wrong R2 write. A refetch happens about
  once per day, triggered by the plugin's own `GetEntriesAsync(Auto)`.
- **Likely cause of late plays (Tautulli setting not read).** Tautulli's default "watched" threshold is 85 percent.
  Plex marks an item played at about 90 percent. On a 23.5 minute episode the 5 percent gap is about 70 seconds, which
  matches the gap in all four observed runs. The Tautulli setting itself was not read.

### Not verified

- That Shoko 6.0.1's web UI lists scoped actions (Part C). `IExecutableAction` and the `SeriesAction`,
  `EpisodeAction` and `VideoAction` bases exist in Shoko.Abstractions 6.0.0, but where the 6.0.1 web UI shows them
  was not checked. Task 9 includes a manual check.
- A real sign-in of the Status notice (D-7). It is covered by unit tests of the data and the rendering only.

## Acceptance criteria

### Part A: lossy MyList reads (L)

Definitions. For a Shoko file, the snapshot episode set is the set of AniDB episode ids the snapshot has rows for
that file, and the Shoko episode set is the set of AniDB episode ids of the episodes Shoko links to that file. A
"snapshot incomplete" file is one whose snapshot episode set is a non-empty strict subset of its Shoko episode set.
`UncertainEids` is the union of the Shoko episode sets of every snapshot incomplete file of the run.

- **L-1** A file whose snapshot episode set is a non-empty strict subset of its Shoko episode set yields no write and
  one R4 report row with the reason `snapshot_incomplete_multi_episode`.
- **L-2** `eid_mismatch` is reported when the snapshot episode set of a file is non-empty and differs from its Shoko
  episode set, unless it is a strict subset of the Shoko episode set (a snapshot incomplete file, L-1). A snapshot set
  that is a superset of the Shoko set, or shares only some or none of its episodes, stays `eid_mismatch`.
- **L-3** An item whose Shoko files' episodes intersect `UncertainEids` yields no R1, R2 or R3 action, only report
  rows, even when the snapshot incomplete file is a different file of that item.
- **L-4** When the snapshot has a row for every episode of every file (a full read), the planner output is identical
  to the output before this change for the same input.
- **L-5** `Reasons` gains the constant `snapshot_incomplete_multi_episode`, and the report labels
  (`PxarLabels`) give it a plain-English title and explanation that says nothing was written and the next fresh
  AniDB read is expected to settle it.
- **L-6** A scoped run (webhook, trigger or quick action) applies L-1 to L-3 to the items in its scope exactly as a
  full run does.

### Part B: webhook re-check (D)

Definitions. A "requested key" is a Plex rating key named by a trigger. An "unplayed requested key" is a requested
key that exists in Plex with `ViewCount` 0, has no history entry and no listed action in the run. A trigger starts
deferral only when its source is `trigger_token` or `plex_webhook`. A re-check run has the source `recheck`.

- **D-1** After a run, the runner (not the worker) finds the unplayed requested keys and returns them in
  `RunResult.UnplayedRequested`; a key that Plex does not have, or that has a play, history or a listed action, is
  not in it.
- **D-2** For each unplayed requested key the runner writes one report row with the reason `deferred_not_played_yet`
  while attempts remain, and one row with the reason `recheck_gave_up` after the last attempt, using the attempt number
  carried on `RunScope.RecheckAttempts` (one number per key); the worker writes neither row.
- **D-3** The worker re-checks an unplayed key after 90 seconds, then 120 seconds, then 300 seconds, each as a scoped
  run with the source `recheck` carrying that key's next attempt number; after the third re-check it makes no more.
- **D-4** A run whose source is not `trigger_token` or `plex_webhook` (including `recheck`, `poll` and `quick_action`)
  does not start deferral, and neither does a dry run (a dry run never re-checks); a `recheck` run only continues the
  attempts of its own keys.
- **D-5** The pending set is held in memory only and holds at most 200 keys; a key arriving while 200 are pending is
  dropped with one log line and left to a later run, and nothing is persisted, so after a restart a later run (the
  poll, if `PollMinutes` is on) is the safety net. The limit equals the most rating keys one queued request may name,
  so every key due at once fits one re-check request. A due re-check the queue refuses (every scoped place taken)
  counts as a miss: its keys keep their later checks, or are given up after the last. A key given up this way has no
  run to report it: it leaves an Information log line and no `recheck_gave_up` row, so the Status notice (D-7) does
  not count it. This is accepted: it needs every scoped place of the queue taken when the last check comes due.
- **D-6** A key that is already pending is not added again: a burst of triggers for the same rating key yields one
  pending check and, over time, at most three re-check runs. Stopping the worker cancels every pending timer and no
  re-check run starts afterwards.
- **D-7** The Status page shows a notice only when the stored run summaries of the last 7 days contain at least one
  `deferred_not_played_yet` row (deferred greater than 0); the notice says how many items a webhook named that Plex had no
  play for, tells the admin to raise Tautulli's TV watched percent to 90 or higher if those were watched episodes, and
  says that a trigger firing for an unwatched item (such as Playback Stop) is counted too. It does not recommend
  adding a trigger. No notice is rendered otherwise.

### Part B, continued: the re-check probe (P)

A re-check run is a full plan pass: it reads every chosen Plex library, the history and the MyList. A trigger for an
item that was never watched (Playback Stop on a half-watched episode) would cost three of them. The probe asks Plex
for just the due items first.

- **P-1** `IPlexClient.GetViewCountsAsync` reads the view count of the named rating keys with one
  `GET /library/metadata/{key,key,...}` per at most 50 keys and returns one entry per item Plex answered with; a key
  Plex does not return is absent from the result. A key that is not 1 to 20 digits is refused before any request.
- **P-2** When keys come due, the worker probes those that are not on their last re-check. A probed key whose view
  count is 0 counts as a miss without a run: it waits for its next delay, a Debug line is logged, and no report row
  is written for that attempt.
- **P-3** A probed key with a view count above 0, or one Plex did not return, is re-checked by a normal `recheck` run,
  as is every due key that was not probed. When every due key was missed by the probe, no run is queued.
- **P-4** The last re-check of a key (the third) is never probed: it always runs in full, so `recheck_gave_up` is
  still reported in a run and the Status notice can count it.
- **P-5** A probe that fails for any reason other than the worker stopping changes nothing: every due key gets its
  normal `recheck` run, and one Debug line names the exception type only.
- **P-6** Known limit: an item with a history play but a view count of 0 (played, then un-marked) looks unplayed to
  the probe, so it is only seen by the last, full re-check.

### Part C: quick actions (Q)

- **Q-1** `RunScope` gains `Eids`, a set of AniDB episode ids; a scoped run with a non-empty `Eids` lists and executes only the
  items whose episodes are in that set, and a scope with no `Eids` behaves as before.
- **Q-2** `ReconcileWorker.RunScopedAsync` runs the worker for a given `RunScope` with the source `quick_action`,
  always in apply mode, under the same run turn as other runs but not through the job queue (no queue and no
  coalescing).
- **Q-3** The plugin exposes three public classes, `SyncSeriesWithPlexAction`, `SyncEpisodeWithPlexAction` and
  `SyncVideoWithPlexAction`, deriving from Shoko's `SeriesAction`, `EpisodeAction` and `VideoAction`. Their class
  names are permanent because action ids derive from the full type name and the plugin id.
- **Q-4** Each action has the Name "Sync with Plex", the Admin permission declared on the type, no confirmation
  prompt, the Category `PluginInferred` and `IsPrimaryAction` true. There is no Group action and the global
  scheduled Preview action is unchanged.
- **Q-5** Each action maps its target to the narrowest scope: a series to its episodes' `Eids`, an episode to its
  `Eid`, a file to the `Eids` of its linked episodes; a target with no Shoko files, or whose files are in no Plex
  library, finishes the job and never throws. A target with no AniDB episode logs one Information line naming the kind
  and the id. A run that changes nothing (the episodes are already in sync, or not in the chosen Plex libraries)
  logs one Information line naming the kind, the id, the episode count and the run id. A run that ended cleanly and wrote
  nothing but has rows (reported only, capped by `MaxWrites`, or skipped) logs one Information line naming the kind,
  the id, the number of rows per status and the run id. These are there because Shoko's actions report by logging.
- **Q-6** An action fails its job (throws `InvalidOperationException`, naming the run id) when the run does not end
  with the worker status `ok`, and throws `OperationCanceledException` when its token is cancelled, also for a target with no AniDB episode; Shoko not being
  ready fails the job with the plain message "Shoko is still starting", as for the scheduled actions.

## Known limitations

- Part A only sees a dropped row through a Shoko file that has more episodes than the cached rows. When the MyList
  holds a multi-episode file that Shoko no longer has, or AniDB links a file to more episodes than Shoko does, a
  dropped row cannot be seen from cached data, so a wrong R2 stays possible there. This change reduces the risk; it
  does not remove it.

## Cost note

Planning covers every Plex item whatever the scope, so a quick action costs about as much as a full run. Only the
set of writes is narrowed to the scope.

## Not done, with reasons

- A persistent re-check queue: the poll already catches what a restart loses, and a stored queue would need a
  migration and cleanup.
- A Group action: a group is a set of series, and the series action covers the use case (YAGNI).
- A forced AniDB refetch to cure the lossy cache: it is rate-limited by AniDB and Part A makes it unnecessary.
