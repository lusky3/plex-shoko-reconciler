# Phase 2: Shoko Native Adapters, PlexClient and Worker

Implements SPEC.md Sections 3, 4, 5.1, 5.4 and Section 9 Phase 2 (tasks LUS-2 and LUS-7 in the project's task
tracker; `PlexClient` is LUS-2a).

## Scope

- `Config/PlexReconcilerConfig.cs`: SPEC section 4 settings and `IReconcileSettings`, which reads the live Shoko-managed configuration on every run.
  (Changed later: the libraries, the path map and the re-watch policy are in `Config/ReconcileRules.cs`, see
  `specs/native-shoko-integration.md`.)
- `Shoko/ShokoSnapshotReader.cs` (`IVideoService` + `IMylistService`) and `Shoko/ShokoWatchWriter.cs`
  (`IUserDataService`), behind `IShokoSnapshotReader` / `IShokoWatchWriter` so the runner is testable without Shoko.
- `Runtime/ReconcileRunner.cs`: port of PXAR `runner.py` (Plan/Apply, ledger, caps, scopes, reports).
- `Runtime/ReconcileWorker.cs`: `BackgroundService` with a `PeriodicTimer` and a bounded queue of `TriggerRequest`s.
  (Changed later: the queue is its own class, `Runtime/TriggerQueue.cs`, see G-X3 in `specs/audit-g-review-fixes.md`.)
- `Plugin.cs`: `IPlugin<PlexReconcilerConfig>` + `IPluginServiceRegistration`; `Setup` subscribes `VideoUserDataSaved`.
- `Plex/`: `PlexClient`.

Web endpoints and OAuth are Phase 3.

## Behaviour

- R1: a `pending` ledger row is written before the scrobble and finished as applied or failed. A failed or pending key
  stays in `R1MarkedKeys()`, so its `lastViewedAt` never reaches AniDB.
- R2/R2b (Changed later: rule R2b is called R3 from `0.1.0-rc.6`, see `specs/rule-r3-rename.md`.): the video is re-read right before the write; a changed fid, episodes, manual link or matched path ends as
  `failed/shoko_changed`. The user's data is read next; `LastPlayedAt` set or `PlaybackCount > 0` ends as
  `skipped/shoko_already_watched` (never overwritten, no ledger row). Otherwise `LastPlayedAt` is saved as whole
  seconds UTC for `ShokoUserId`, else the first admin.
- Order: R1, then every R2, then every R2b; an R2b whose `DependsOnFileId` did not apply in this run is
  `skipped/prerequisite_not_applied`. That includes a prerequisite outside the run's scope. In a dry run the
  prerequisite has to be `dry_run` instead of applied.
- Cap: `min(limit, MaxWrites)` writes per apply run (applied and failed count, except a `shoko_changed` failure,
  which sent nothing); the rest are `capped`. Plans are
  uncapped and write nothing (`dry_run`).
- Scope (`RunScope`): rating keys filter listed and executed actions, rules and file id filter executed writes only.
- Runs are serialized (semaphore in the runner, single reader in the worker).
- Cancellation is the graceful stop: no write starts after it, remaining executables are `skipped/shutdown`
  (re-planned next run). An in-flight write is not interrupted, so no pending R1 row is left without an outcome, and
  the report is still published. Cancelling while still reading throws `OperationCanceledException` before any write.
- Snapshot: an unreadable MyList gives `snapshot_unavailable` and an empty report. `IMylistService` has no
  "last fetched" time, so the age of Shoko's cache is unknown: a non-empty result of `GetEntriesAsync(Auto)` (Shoko
  serves or refetches per its own cache policy) is fresh and an empty one is stale. `SnapshotMaxAgeHours` has no
  effect until Shoko exposes a fetch time.
  (Changed later: a failed listing of Shoko's videos ends the same way, see G-R6 in `specs/audit-g-review-fixes.md`.
  A read that fails because Shoko is still starting is retried and publishes no report, see
  `specs/startup-wait-and-webhook-token.md`.)
- Worker: polls every `PollMinutes` (0, the default, disables polling; one run at startup when enabled). The plugin
  always subscribes to Shoko's watch event and checks `EnableR1EventTrigger` (off by default) on each event: when it
  is on, a watch that is not the reconciler's own write (tracked per video id in `ShokoWatchWriter.IsWriting`)
  queues a full apply run. A full-run request coalesces into a waiting full run of the same mode. A run is skipped
  as `not_configured` while the Plex token, the Plex URL or the library sections are missing. Run failures are
  logged and counted.
  (Changed later: the worker waits for Shoko to finish starting before the start-up run and before any other run, see
  `specs/startup-wait-and-webhook-token.md`.)

## Acceptance criteria

1. `dotnet build -c Release Shoko.Plugin.PlexReconciler.slnx` has no warnings.
2. `dotnet test --solution Shoko.Plugin.PlexReconciler.slnx` passes, including `ReconcileRunnerTests` (S5, S9, S10,
   S11, S12, pending R1 rows, stale snapshot, graceful cancellation), `ReconcileWorkerTests` and `ShokoAdapterTests`.
3. `node scripts/factory-guardrails.mjs` passes.
