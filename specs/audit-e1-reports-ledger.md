# Audit batch E1: report and ledger items that cut across layers

## Scope

Fixes for the code-audit findings E1-1 to E1-5. They touch `Domain/*`, `Plex/PlexClient.cs`, `Storage/*`,
`Runtime/ReconcileRunner.cs`, `Runtime/RunModels.cs` and their tests.

Out of scope: everything under `Web/`, `Config/`, `Runtime/ReconcileWorker.cs`, `Plugin.cs` and the OAuth client. Those
files call into the ones changed here, so every change to a member they use is additive: new optional parameters at the
end, new members, new columns at the end.

## Constraints

- Nothing is ever marked unwatched on Plex, Shoko or AniDB, and a plan (dry) run never writes.
- The R1 pending ledger row is still written before the scrobble is sent.
- Wire values (reasons, details, statuses, existing CSV columns and their order, existing ledger columns) do not change.
- No new packages.

## Acceptance criteria

### E1-1 A report row says which episode and file it is about

- `PlexClient.ListEpisodesAsync` reads `grandparentTitle`, `parentIndex`, `index` and `title` of each episode and puts
  a display title on `PlexItem.Title`: `Show S01E05 Episode title`. Each part is optional. A missing part, or one of
  an unexpected JSON type, is left out and never fails the item; with no usable part the title is null.
- Every action the planner returns carries the Plex item's `Title` and a `Path`: the Shoko path the item matched when
  the action is about a Shoko file, else the first path of the Plex item.
- The report CSV has two more columns at the end, `title` and `path`. The first fourteen columns keep their names and
  order.
- Both columns get the CSV formula guard: a title `=HYPERLINK(...)` is stored as `'=HYPERLINK(...)` and reads back as
  the original value.
- The static HTML report shows both columns, HTML-escaped.
- `ReportReader` reads a report written before this change (fourteen cells per row): `title` and `path` are empty
  strings, and `ToCsv` of those rows has sixteen columns.
- The ledger schema has no title or path.

### E1-2 A run's meta says what started it

- `RunMeta.Source` is an optional string. `WriteRunMeta` writes a `source` key only when it is set.
- `LoadRunMeta` returns `Source == null` for a meta file without the key, and for one where it is null or not a
  string. Such a file is still a valid meta.
- `ReconcileRunner.RunAsync` takes an optional `string? source = null` as its last parameter and writes it to the run's
  meta file, also for a run that found no snapshot. A blank source is stored as none.

### E1-3 A write that keeps failing keeps one ledger row and does not use the write cap when nothing was written

- Recording a failed write when the newest ledger row of the same kind and key (rating key for R1, Shoko file id for a
  SET) is already `failed` with the same detail adds no row. It raises that row's `attempts` by one and sets its
  `last_attempt_at`. `attempts` is 1 for a first failure, and NULL (read as 1) on rows written before the column
  existed.
- The same holds for R1: the pending row is written before the scrobble as before; when the scrobble fails the same
  way as the previous attempt, the earlier failed row is updated and the pending row removed in one transaction.
- A failure with a different detail, or one that follows an applied row, gets its own row.
- An applied write after failures is recorded as a new `applied` row, and `SeenSuccess` is then true.
- The columns `attempts` and `last_attempt_at` are added to an existing ledger by the missing-column migration.
- Through the runner: three apply runs in which the same SET fails the same way leave one ledger row with
  `attempts = 3`.
- A SET that fails the pre-write re-check (`shoko_changed`) does not use the write cap: with `MaxWrites = 1`, a
  `shoko_changed` SET followed by a writable SET writes the second one. Every other failure still counts against the
  cap, so the cap also bounds the failures of one run when Shoko or Plex is down.

### E1-4 A ledger that cannot be opened does not stop the plugin from starting

- Constructing a `LedgerStore` touches neither the file nor its directory.
- The first operation opens the database, creates the schema and migrates it, once, under a lock.
- When that fails, the operation throws `LedgerUnavailableException`. Its `Cause` is one of `corrupt`, `locked`,
  `read-only`, `inaccessible` or `unknown`; its message names the cause and not the path. Every later operation tries
  to open again and throws the same exception type until opening works.
- The file is never recreated, replaced or truncated by the store. A file of garbage bytes is byte-for-byte unchanged
  after a failed open.
- Once the file is replaced with a valid ledger, the same store instance works.
- A failure of the same classes after opening (corrupt, locked, read-only, I/O) is thrown as
  `LedgerUnavailableException` too.
- `ReconcileRunner.RunAsync` reads the ledger before it reads Plex or Shoko. With an unavailable ledger it throws
  `LedgerUnavailableException`, sends no scrobble, writes nothing to Shoko and publishes no report.

### E1-5 Clean code

No behaviour change.

- Reason and detail strings used by the planner and the runner are constants of `Domain.Reasons`. Their values are the
  strings in use today.
- `RunResult` has `Count(Status)` and `ShokoChanged` over the unchanged `Counts` dictionary.
- `LedgerStore.SeenSuccess` takes a `string` rating key or an `int` file id in place of `object?`. A key of the wrong
  type for the kind is not a match.
