# Phase 2: Shoko Native Adapters, PlexClient and Worker

Implements SPEC.md Sections 3, 4, 5.1, 5.4 and Section 9 Phase 2 (Paperclip tasks LUS-2, LUS-7; PlexClient is LUS-2a).

## Scope

- `Config/PlexReconcilerConfig.cs`: SPEC section 4 settings (UI attributes are Phase 4) and `IReconcileSettings`, which
  reads the live Shoko-managed configuration on every run.
- `Shoko/ShokoSnapshotReader.cs` (`IVideoService` + `IMylistService`) and `Shoko/ShokoWatchWriter.cs`
  (`IUserDataService`), behind `IShokoSnapshotReader` / `IShokoWatchWriter` so the runner is testable without Shoko.
- `Runtime/ReconcileRunner.cs`: port of PXAR `runner.py` (Plan/Apply, ledger, caps, scopes, reports).
- `Runtime/ReconcileWorker.cs`: `BackgroundService` with `PeriodicTimer` + `Channel<TriggerRequest>`.
- `Plugin.cs`: `IPlugin<PlexReconcilerConfig>` + `IPluginServiceRegistration`; `Setup` subscribes `VideoUserDataSaved`.
- `Plex/`: `PlexClient`, merged from `claude/lus-2-plex-client`.

Web endpoints and OAuth are Phase 3.

## Behaviour

- R1: a `pending` ledger row is written before the scrobble and finished as applied or failed. A failed or pending key
  stays in `R1MarkedKeys()`, so its `lastViewedAt` never reaches AniDB.
- R2/R2b: the video is re-read right before the write; a changed fid, episodes, manual link or matched path ends as
  `failed/shoko_changed`. The user's data is read next; `LastPlayedAt` set or `PlaybackCount > 0` ends as
  `skipped/shoko_already_watched` (never overwritten, no ledger row). Otherwise `LastPlayedAt` is saved as whole
  seconds UTC for `ShokoUserId`, else the first admin.
- Order: R1, then every R2, then every R2b; an R2b whose `DependsOnFileId` did not apply is
  `skipped/prerequisite_not_applied`.
- Cap: `min(limit, MaxWrites)` writes per apply run (applied and failed count); the rest are `capped`. Plans are
  uncapped and write nothing (`dry_run`).
- Scope (`RunScope`): rating keys filter listed and executed actions, rules and file id filter executed writes only.
- Runs are serialized (semaphore in the runner, single reader in the worker).
- Cancellation is the graceful stop: no write starts after it, remaining executables are `skipped/shutdown`
  (re-planned next run). An in-flight write is not interrupted, so no pending R1 row is left without an outcome, and
  the report is still published. Cancelling while still reading throws `OperationCanceledException` before any write.
- Snapshot: an unreadable MyList gives `snapshot_unavailable` and an empty report. `IMylistService` has no
  "last fetched" time, so the freshness reference is the time of a successful non-empty `GetEntriesAsync(Auto)` (Shoko
  serves or refetches per its own cache policy); an empty MyList is stale. The age is checked with
  `SnapshotFreshness.IsFresh` against `SnapshotMaxAgeHours`.
- Worker: polls every `PollMinutes` (0 disables; one run at startup when enabled). A Shoko watch event (not the
  reconciler's own write, tracked per video id in `ShokoWatchWriter.IsWriting`) queues a full apply run when
  `EnableR1EventTrigger`; full-run triggers coalesce while one is waiting. Run failures are logged and counted.

## Acceptance criteria

1. `dotnet build -c Release Shoko.Plugin.PlexReconciler.slnx` has no warnings.
2. `dotnet test --solution Shoko.Plugin.PlexReconciler.slnx` passes, including `ReconcileRunnerTests` (S5, S9, S10,
   S11, S12, pending R1 rows, stale snapshot, graceful cancellation), `ReconcileWorkerTests` and `ShokoAdapterTests`.
3. `node scripts/factory-guardrails.mjs` passes.
