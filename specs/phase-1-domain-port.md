# Phase 1: Project Scaffold and Pure Domain Port

Implements SPEC.md Section 2, 5.2, 5.3 and Section 9 Phase 1 (task LUS-1 in the project's task tracker).

## Scope

- Scaffold `Shoko.Plugin.PlexReconciler` (net10.0, Shoko.Abstractions, Shoko.BuildTools.Targets, Microsoft.Data.Sqlite)
  and `Shoko.Plugin.PlexReconciler.Tests` (xUnit v3, Moq) in the ShokoAnime/Plugin-Template layout
  (`global.json`, `.config/dotnet-tools.json`, `manifest.json`, `Shoko.Plugin.PlexReconciler.slnx`, `source/`).
- Port from the PXAR Python reference (`plex-anidb-reconciler`):
  - `models.py` to `Domain/Models.cs`
  - `mylist.py` (`MyListIndex`, `snapshot_is_fresh`) to `Domain/MyListIndex.cs`
  - `paths.py` to `Domain/PathMatcher.cs`
  - `rules.py` to `Domain/ReconcilePlanner.cs`
  - `ledger.py` to `Storage/LedgerStore.cs`
  - `report.py` plus the atomic publish of `runner._finish` to `Storage/ReportWriter.cs`

## Constraints

- The planner stays pure: no I/O, no clock, no logging.
- Every PXAR rule and reason string is preserved: R1, R2, R2b, R4 (`no_shoko_match`, `ambiguous_path`,
  `fallback_match`, `unrecognised`, `manual_link`, `no_episodes`, `eid_mismatch`, `partial_episode`,
  `multi_version`, `not_in_snapshot`, `plex_marked_by_reconciler`, `no_date`, `unknown_file_age`, `predates_file`,
  `stale_snapshot`), R2b gates (`unknown_file_age`, `ignore_policy`, `no_playback`, `stale_snapshot`,
  `multiple_prerequisites`), WatchState planning that repeats until no two R2s share an episode (the earliest R2 of
  each conflict is kept and the rest are planned again as R2b candidates), and the undated watch guard.
  (Changed later: rule R2b is called R3 from `0.1.0-rc.6`, and old `R2b` ledger rows and reports still read, see
  `specs/rule-r3-rename.md`.)
  (Changed later: `eid_mismatch` is not reported for a multi-episode file whose MyList rows are only some of Shoko's
  episodes; that is `snapshot_incomplete_multi_episode` from `0.1.0-rc.7`, see
  `specs/rc7-recheck-lossy-mylist-quick-actions.md`.)
- Ledger schema, status strings, timestamp format and before/after JSON stay byte-compatible with PXAR's
  `ledger.sqlite`, including the migration of ledgers without the audit columns.
- Reports keep PXAR's CSV columns, CSV formula-injection guard, escaped HTML twin, run meta JSON, and atomic publish
  (CSV written as `.partial`, renamed after the meta file exists). Later changes appended the `title` and `path`
  columns and the ledger's `attempts` and `last_attempt_at` columns; see `specs/audit-e1-reports-ledger.md`.

## Acceptance criteria

1. `dotnet build -c Release Shoko.Plugin.PlexReconciler.slnx` succeeds with no warnings.
2. `dotnet test --solution Shoko.Plugin.PlexReconciler.slnx` passes every test in `PathMatcherTests`,
   `ReconcilePlannerTests`, `LedgerStoreTests`, `ReportWriterTests`, `ScenarioTests` (and `MyListIndexTests`).
3. PXAR scenarios that depend on runner behaviour (S5 `shoko_already_watched`, S9 `shoko_changed`, S10 scoped
   triggers, S11 dry-run statuses, S12 `MaxWrites`) are covered by `ReconcileRunnerTests` in Phase 2.
