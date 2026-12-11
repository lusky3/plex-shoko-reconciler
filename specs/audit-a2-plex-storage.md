# Audit batch A2: Plex client and storage

## Scope

Fixes for the code-audit findings A2-1 to A2-10. They touch the Plex HTTP clients
(`source/Shoko.Plugin.PlexReconciler/Plex/`) and the ledger and report storage
(`source/Shoko.Plugin.PlexReconciler/Storage/`), plus their tests.

Out of scope: the `LedgerStore` constructor opening the database and deleting rows, deduplication of failed ledger
rows, report columns for titles, PIN expiry mapping, `RunMeta` fields, and any file under `Web/`, `Domain/`,
`Runtime/`, `Shoko/`, `Config/` or `Plugin.cs`.

## Constraints

- Constructor changes are additive: new parameters are optional and have defaults.
- No new packages.
- The plugin never marks anything unwatched, and a dry run never writes. Nothing here changes a write path.
- Error and log messages stay free of tokens, response bodies and file paths.

## Acceptance criteria

### A2-1 Server discovery lists only owned servers

- `PlexOAuthClient.GetResourcesAsync` returns a resource only when it provides `server` and its `owned` property is
  the JSON boolean `true`.
- A server shared by another account (`"owned": false`) is not returned.
- A resource without an `owned` property, or with a non-boolean one, is not returned.

### A2-2 Non-numeric PIN id

- `StartPinAsync` throws `PlexException` when `id` is a string, `null`, a fraction or missing. It never throws
  `InvalidOperationException`.

### A2-3 No redirects

- The primary handlers registered by `AddPlexClient` and `AddPlexOAuthClient` have `AllowAutoRedirect = false`.
- Against a real loopback server that answers `302` with a `Location`, both clients throw a `PlexException` that
  names the status, and the redirect target receives no request.
- With a stub handler, a `3xx` response surfaces as `PlexException` with the status in both clients.

### A2-4 Malformed ledger rows

- `LedgerStore.AppliedSets()` skips a row whose `eids`, `when_ts`, `file_id` or `fid` cannot be read, returns the
  other rows, and logs one warning per skipped row that names the row id.
  (Changed later: such a row also holds back every R2 and R3 write of the run, see F-3 in
  `specs/audit-f-review-fixes.md`.)
- `LedgerStore` takes an optional `ILogger<LedgerStore>`.

### A2-5 Report reader cache and listing errors

- A run whose summary could not be built is not cached: once its files are readable, `Summary` returns it even
  though the CSV length and write time did not change.
- `Runs()` drops cache entries for runs that are no longer listed.
- When the report directory cannot be listed, `Runs()` returns an empty list and logs a warning that names the
  exception type and not the path.

### A2-6 HTML report failure

- When the HTML twin cannot be written, `Publish` returns the CSV path, the CSV and meta stay, pruning still runs,
  and a warning is logged.
- Prune failures (listing and removing) are logged at Warning.

### A2-7 Formula guard round trip

- `CsvCellValue(CsvSafe(v)) == v` for every `v`, including `'=x`, `''=x`, `=x`, `'quoted`, `'`, plain text and the
  empty string.
- `CsvSafe` guards a value that starts with one or more apostrophes followed by a formula character.
- Cells written before this change still read back the same: `'=x` reads as `=x`.

### A2-8 PythonJson

- `PythonJson.Dumps` takes an `IReadOnlyDictionary<string, object?>` and writes what Python's
  `json.dumps(value, sort_keys=True)` writes for the value types the plugin stores: `null`, `bool`, `string`,
  `int`, `long` and lists of strings.
- Output is ASCII: control characters, DEL and non-ASCII characters are `\uXXXX` escapes (lower-case hex), a
  character outside the BMP is two escapes, and the short escapes `\" \\ \n \r \t \b \f` are used.
- Keys are sorted ordinally; separators are `, ` and `: `.
- Any other value type throws `NotSupportedException` whose message names the type.
- `LedgerStore` passes its audit dictionaries without copying them.

### A2-9 Paging trusts totalSize

- When a page carries `totalSize`, paging continues until that many items were read, even if a page is shorter
  than the requested size.
- Without `totalSize`, a page shorter than the requested size ends paging.
- An empty page, a repeated page and the page cap still end paging as before.

### A2-10 Clean code

No behaviour change unless stated.

- A `PlexException` for a timeout or a malformed body carries the caught exception as `InnerException`. One for a
  transport failure (`HttpRequestException`, `IOException`) in `PlexClient` does not: the HTTP stack writes that
  message, and `PlexException.ToString()` must not repeat request details
  (`PlexClientTests.TransportErrorHidesDetails`). Messages stay token-free.
- One shared header-newline check and one shared "malformed body" exception filter.
- The unused public `PlexClient(HttpClient, ...)` constructor is removed.
- `PlexOAuthClient` no longer changes the injected client's `BaseAddress`; it resolves request paths against the
  client's base address, or `https://plex.tv/` when there is none.
- `PlexClient` request building and episode parsing are split into single-purpose helpers.
- `ReportWriter` and `ReportReader` share the CSV row writer and the per-column formula guard. The integer
  columns are derived from column names.
- `ReportWriter.Directory` is renamed if nothing outside the batch reads it.
- `LedgerStore` takes an optional `TimeProvider` for `created_at`.
- Recording a non-final status throws an `ArgumentException` that says the ledger records only applied or failed
  writes.
- The write-timeout test does not depend on a 50 ms versus 150 ms race.
