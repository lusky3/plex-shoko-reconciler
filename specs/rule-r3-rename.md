# Renaming rule R2b to R3

## Problem

The rules were R1, R2, R2b and R4. The numbering came from PXAR, the standalone tool this plugin replaces, and R2b was PXAR's name for a re-watch of a different release. The plugin has no reason to keep a name that skips R3, and "There is no R3" in the README reads as a mistake.

## Scope

- The rule is called R3 wherever a user or new data sees it: the `Rule` enum and its wire string, report CSVs, the ledger rows the plugin writes, run summaries, the web pages and their labels, log messages, doc comments, tests, `README.md` and `SPEC.md`. R1, R2 and R4 keep their names.
- The new name applies from `0.1.0-rc.6`.

Out of scope: the setting key `R2bPolicy` (property, enum type and the legacy-key migration in `Config/ReconcileRules.cs`). It is stored in Shoko's rules file and renaming it would need another migration. Its label is already "Re-watch of a newer release". Historical specs (`specs/audit-*`, `specs/phase-*`) keep the old name because they record the past.

## Compatibility

- A ledger row with `rule = 'R2b'` still counts: the plugin's own rows from `0.1.0-rc.1` to `0.1.0-rc.5` and rows imported from PXAR. No ledger query filters on `rule`, so `AppliedSets` and `SeenSuccess` read them as before.
- The PXAR import accepts `set_file_watched` rows named `R2b` or `R3` and stores the rule text as the source has it. Rows are not rewritten.
- A report CSV written before the rename still reads: a reported `R2b` row is counted like a reported `R3` row, shown as R3 in the reported-items summary, and matched by the R3 filter on the run page.
- The ledger and report views show an old `R2b` row as stored. They don't crash or drop it.
- The ledger schema and CSV columns don't change.

## Acceptance criteria

1. The planner emits `Rule.R3`, and its wire string is `R3`, for a re-watch of a newer release. A report CSV row for it says `R3`.
2. The plugin's own ledger row for it says `R3`.
3. `ReportReader` counts a reported `R2b` row from an old CSV the same as a reported `R3` row, under the key `R3`.
4. The run page rule filter `R3` matches old `R2b` rows, and a filter `R2b` matches `R3` rows.
5. The PXAR import accepts an applied `R2b` `set_file_watched` row and keeps `rule = 'R2b'`. It also accepts `R3`.
6. An applied plugin ledger row with `rule = 'R2b'` still counts in `AppliedSets` and `SeenSuccess`.
7. The Rules legend, the rule filter and the README rules table list R1, R2, R3 and R4.
8. The README says R3 was called R2b before `0.1.0-rc.6`, in PXAR and in older ledgers and reports, and that those still read correctly. It also says imported PXAR rows keep the name R2b.
9. `R2bPolicy` still round-trips and migrates as before.
