# Importing the PXAR ledger

## Problem

The first dry run of `0.1.0-rc.4` on a server that used the PXAR container (the standalone tool this plugin replaces) planned 109 R2 writes, and 27 of them were wrong. All 27 were Plex items PXAR had marked played itself (R1, `mark_plex_played`) during its backfill on 2026-11-16. Plex has no history row for such an item, so its only date is `lastViewedAt`, which is the time of PXAR's own scrobble. The planner refuses that date for items in the ledger's R1 rows (`plex_marked_by_reconciler`), but the plugin's ledger was empty, so it took PXAR's scrobble for a real watch.

The plugin's ledger has the same schema as PXAR's (`SPEC.md`, Ledger), but nothing brought PXAR's rows across.

## Scope

- `LedgerStore.ImportPxar(path)` copies these rows from a PXAR `ledger.sqlite`:
  - R1 `mark_plex_played` rows with status `applied`, `pending` or `failed` and a rating key. A pending or failed scrobble counts as marked, as PXAR's and the plugin's own do, because Plex may have applied it.
  - R2 and R3 `set_file_watched` rows with status `applied` that the planner can read (file id, AniDB file id, episode ids and time well formed). PXAR called R3 `R2b`: the import accepts both names and stores the rule text as the source has it.
- Every other row is skipped and counted. That covers failed watches, planned and dry-run rows, unknown kinds, and rows the planner could not read. An unreadable applied watch would hold back every Shoko write (`ledger_row_unreadable`), so none is ever imported.
- Imported rows keep PXAR's columns. Their run id gets a `pxar:` prefix so the Ledger page shows where they came from, and `attempts` is 1. A row already imported (same prefixed run id, kind, status, rating key, file id and creation time) is not added again.
- The PXAR database file is opened read-only and is not changed.
- Trigger: a file named `pxar-ledger.sqlite` in the plugin's data directory is imported during `Setup`, before the worker starts, and then renamed to `pxar-ledger.sqlite.imported`. If that name is taken, a UTC timestamp is added. A file that can't be imported is logged as an error and left in place for the next start. `Setup` never throws.
- While a dropped-in file has not been imported since Shoko started, runs write no watch date to Shoko: R2 and R3 are skipped with detail `pxar_ledger_not_imported`, as `ledger_row_unreadable` already does. R1 goes on. A file imported but not renamed does not hold writes back, and removing the file gives the import up.

Out of scope: an upload form on the Status page, and importing PXAR's failed watches.

## Constraints

- Shoko file ids in imported R2/R3 rows are only right when Shoko kept its database across the move (for example an in-place upgrade from Shoko 5 to 6). The README says so, and when watches are imported the log warns and gives the statement that removes them.
- Import before the first Apply, so the plugin never writes from a date PXAR produced.

## Acceptance criteria

1. A PXAR file with an R1 row, two applied watches (R2 and R3) and one failed watch imports 1 mark and 2 watches and skips 1. The rating key is then in the R1 marked keys and the watches are in the applied sets, with no unreadable rows.
2. Importing the same file twice adds nothing the second time.
3. Rows with a missing time, a missing file id, malformed episode ids, a missing rating key, a non-final status or an unknown kind are skipped. No row is added and the ledger has no unreadable rows.
4. A file without an `actions` table is refused with an error and adds nothing.
5. An older PXAR ledger without `before`/`after` columns imports.
6. End to end: a Plex item watched in Plex with `lastViewedAt` set, no history row, and an imported PXAR R1 row for its rating key is reported `plex_marked_by_reconciler`, and no R2 is planned.
7. A pending PXAR R1 counts as marked. A row imported before whose status has changed in a later copy is added again.
8. `Setup` imports a dropped-in `pxar-ledger.sqlite` and renames it. A bad file is logged and kept, and nothing throws.
9. While a dropped-in file waits to be imported, an apply run writes no watch date and still marks Plex items played. Removing the file lets the next run write.
