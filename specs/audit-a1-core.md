# Audit batch A1: reconcile core

## Scope

Fixes for the code-audit findings in the reconcile core: `Domain/*`, `Runtime/ReconcileRunner.cs`,
`Runtime/RunModels.cs`, `Shoko/*` and their tests. No change to wire values, ledger contents, the web layer, the Plex
client, storage, config or the worker.

Constraints that stay as they are: nothing is ever marked unwatched on Plex, Shoko or AniDB, and a plan (dry) run
never writes.

## Acceptance criteria

### A1-1 A scoped run never writes an R2b without its R2 prerequisite

(Changed later: rule R2b is called R3 from `0.1.0-rc.6`, see `specs/rule-r3-rename.md`.)

- Given two files of one episode (R2 for file 1 from item `rk1`, R2b for file 2 from item `rk2`, the R2b depending on
  the R2), an apply run scoped to rating key `rk2` writes nothing for file 2 and reports the R2b as
  `skipped / prerequisite_not_applied`.
- The same scope in plan mode reports the R2b as `skipped / prerequisite_not_applied` too, so a plan agrees with the
  apply run that follows it.
- A prerequisite that did not execute in this run is never treated as applied, whatever the numeric value of
  `Status.Applied` is.

### A1-2 A Plex item with history is not "unwatched"

- An item with `viewCount == 0` and at least one history play is not planned as R1. When AniDB has the episode
  watched it gets no `MARK_PLEX_PLAYED`.
- The same item, when AniDB has the episode unwatched, is planned as R2 with the earliest history play as its date.
- An item with `viewCount == 0` and no history still follows the R1 path.

### A1-3 `PathMatcher` accepts backslash paths

- A Plex path `D:\Anime\Show\e1.mkv` with map `D:\Anime` to `/anime` matches the Shoko file at `/anime/Show/e1.mkv`
  exactly.
- A Shoko path written with backslashes matches a Plex path written with slashes, and `Match.Path` is the original
  Shoko string, unchanged.
- The parent-directory + filename fallback works for backslash paths.
- A `PathMap` entry whose Plex or Shoko prefix is null or empty is skipped and does not throw.

### A1-4 One write's unexpected exception does not lose the run

- When `GetVideo`, `ReadStats` or `WriteWatchedAsync` throws an exception that is not a `ShokoException` (for example
  `InvalidOperationException`), that action's outcome is `failed` with the exception type name as detail, later
  actions still execute, and the report is published.
- The same holds for an unexpected exception from `MarkPlayedAsync`; the R1 ledger row is finished as failed, never
  left pending.
- A genuine shutdown cancellation still stops the run the way it did before.

### A1-5 Undated-watch guard covers mixed dated and undated entries

- An episode with one viewed entry without a date and another entry with a date makes `WatchState.MaxWatch` return
  null, so an R2b for that episode is reported as `no_playback`.

### A1-6 Snapshot freshness says what it does

- A non-empty MyList is fresh and an empty one is stale; the code comment says so and says `SnapshotMaxAgeHours` has
  no effect until Shoko exposes a fetch time.
- `SnapshotMaxAgeHours` of `int.MaxValue`, `0` or a negative number does not make `ReadAsync` throw.

### A1-7 Tests that can fail

- The scenario tests run through `ReconcileRunner` (via `RunnerHarness`); `ScenarioWorld.Apply` is gone.
- `ConcurrentRunsAreSerialized` blocks the first run inside a fake, observes that the second run has not started
  reading, then releases.
- The two wall-clock performance assertions in `ReconcilePlannerTests` are replaced by deterministic measures or by
  a generous bound with an honest name.
- `FakePlex.GetHistoryAsync` only returns plays of items in the requested section.

### A1-8 Clean code

Dead members removed, duplicated helpers merged, `TryParseAniDbFileUri` split, `PathMatcher.Lookup` and the planner's
`Resolution` no longer use null as a third state, `ReconcilePlanner.Plan` and `ReconcileRunner.RunLockedAsync`
split into named steps, and `Executor` takes its collaborators as parameters. Behaviour is unchanged; the existing
suite stays green.
