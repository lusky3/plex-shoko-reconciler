# Audit batch G: whole-plugin review fixes

## Scope

Fixes for the findings of the whole-plugin review of December 2026 (code audit, clean code and security lenses).
Files in scope: everything under `source/`, `README.md`, `SPEC.md`, `.gitignore` and `specs/`.

Out of scope, because an agent branch may not change them: `.github/`, `scripts/`, `renovate.json`, `global.json`,
`mise.toml`, `package.json`, `AGENTS.md` and `Directory.Build.props`. The findings that need those files are listed
under "Left for the maintainer".

Two guarantees are unchanged: nothing is ever marked unwatched, and a dry run never writes.

## Acceptance criteria

### Runs, scheduled actions, settings and Shoko reads (G-R)

- **G-R1** An apply run sends its Plex "mark played" calls only to the server it read from. Before each such call the
  run compares the current Plex URL and token with the ones it started with. When either differs, that mark and every
  later R1 mark of the run are listed as `skipped` with the reason `plex_server_changed`, and no call is made. Watch
  dates (R2, R3) are not affected. A mark that would not have been sent anyway keeps its own status: one the
  ledger already has, and one over the write cap (`capped`). Settings that cannot be read at that point count as
  changed.
- **G-R2** A scheduled action throws `InvalidOperationException`, so Shoko's queue shows the job as failed, whenever
  the run it started did not end with the worker status `ok`. The message names the run id and says why: the number
  of failed writes, or that watch dates were held back because of unreadable ledger rows. The existing behaviour for
  an unavailable snapshot and for Shoko not being ready is unchanged.
- **G-R3** A scheduled action whose cancellation token is cancelled by the time its run returns throws
  `OperationCanceledException`, as Shoko's `IScheduledAction.Execute` contract asks, and does not report 100 percent.
- **G-R4** After a failed Shoko start-up, the queue is emptied and closed in one step: no request can be accepted
  between the two. `TryEnqueue` answers `Rejected` from then on and `QueuedRequests` stays 0.
- **G-R5** `ReconcileRules.Validate` rejects an `R2bPolicy` value that is not a defined member of the enum, with a
  message naming the allowed values. Every defined value still loads.
- **G-R6** A failure while listing Shoko's videos (any exception other than a cancellation or a not-ready error)
  is reported like a failed MyList read: the reader throws `ShokoException`, so the run ends with snapshot state
  unavailable and a report instead of `error:<Type>`. Not-ready errors still become `ShokoNotReadyException`.
- **G-R7** `ShokoTime` and `ShokoWatchWriter` treat Shoko's dates the way Shoko Server 6 produces and expects them
  (see "Shoko date kinds" below).

Not changed: a scheduled action that finds Shoko not ready leaves the worker status on `waiting`. Acceptance
criterion 15 of `specs/startup-wait-and-webhook-token.md` asks for that.

### Plex client, Plex link and the web layer (G-P)

- **G-P1** The saved Plex server address belongs to the linked account. Unlinking clears `PlexUrl` as well as the
  token. Completing a link while a different non-empty token is stored (a re-link without unlinking) also clears
  `PlexUrl`. A first link, with no token stored, keeps a `PlexUrl` typed in the settings. Library choices are kept in
  every case. The unlink confirmation says "Remove the stored Plex token and server address? Library choices are
  kept."
- **G-P2** `PlexServerConnection` carries whether the address is plain `http`. The server list shows "not encrypted"
  next to such an address. For an address that is plain `http` and not local, the list offers no "Use this address"
  button and says the address can be typed in Shoko's settings if it is really wanted, and `POST /pxar/link/server`
  refuses it with a 400. Local `http` addresses work as before.
- **G-P3** Both HTTP clients cap the buffered response: 64 MiB for the Plex server client and 4 MiB for the plex.tv
  client. A larger body fails as an ordinary `PlexException`.
- **G-P4** A Plex base URL with a query, a fragment or user info is refused with the existing "invalid Plex URL"
  failure before any request is sent.
- **G-P5** A Plex token or client identifier with a character outside printable ASCII (0x21 to 0x7E) is refused
  before any request is sent. Whitespace around the value is trimmed first, so a token pasted with a trailing
  space or line break keeps working. In `PlexClient` a bad token gives the existing "missing or invalid Plex token"
  failure and a bad client identifier the existing "invalid Plex client identifier" failure, so the message names
  the right setting. `PlexOAuthClient` throws a `PlexException`.
- **G-P6** The PIN deadline uses plex.tv's relative `expiresIn` when it is present and falls back to the absolute
  `expiresAt` only when it is not. The 30 minute cap stays.
- **G-P7** A PIN is polled with the client identifier it was started with, even if the stored identifier changes in
  between.
- **G-P8** `POST /pxar/webhook/plex` and `POST /pxar/trigger` answer 503 with `{ error, code }` and the code
  `settings_unavailable` when the plugin settings cannot be loaded. Nothing about the failure is in the body.
  The UI routes that save settings (`/pxar/link/server`, `/pxar/link/libraries`, `/pxar/link/unlink`, completing a
  link) answer with the plugin's own error page, not an unhandled exception, when the save throws. The JSON
  routes `/pxar/auth/plex/unlink` and `/pxar/auth/plex/poll` answer 500 `settings_not_saved` in that case. Both
  kinds of route log the failure by its type alone, because its text may quote stored values. A failed unlink
  changes nothing, a pending PIN included.
- **G-P9** The same-origin check also compares the scheme when the request itself arrived over HTTPS: an `Origin` or
  `Referer` with scheme `http` is then refused. A request that arrived over plain HTTP (including behind a proxy
  that terminates TLS) is checked on host and port as before.
- **G-P10** The session cookie is `Secure` when the request is HTTPS or when its `Origin` header has the scheme
  `https`.
- **G-P11** The copy script that is hashed for the CSP and the script that is served are the same LF-only text,
  whatever line endings the source file was checked out with.

### Storage, planner and housekeeping (G-S)

- **G-S1** Report pruning removes only files whose name is a valid run id plus `.csv`, `.json` or `.html`. It never
  removes a file of the run that was just published, and it removes the files of a run together. Other files in the
  reports folder are left alone and do not count towards the limit. A `<run id>.csv.partial` left by a crash is
  still cleaned up, for valid run ids only.
- **G-S2** A played Plex item whose media parts are several locations of one Shoko video is planned once: one action
  or one report row, not one per part.
- **G-S3** When opening the ledger removes rows with a status the plugin does not use, it logs the number of rows
  removed once at Warning. Nothing is logged when there are none.
- **G-S4** The PXAR import reads only the rows it can import from the source file (by kind and status, selected in
  SQL) and counts the rest with a separate query. The numbers it reports and the rows it adds are unchanged.
- **G-S5** The ledger has indexes on `(kind, rating_key, id)` and `(kind, file_id, id)`, created when the ledger is
  opened if they are missing.
- **G-S6** Path matching normalises both sides to Unicode form C and collapses repeated separators, keeping a
  leading `//`. `/media/anime` still does not match `/media/anime2`.
- **G-S7** `.gitignore` covers `*.sqlite`, `*.sqlite-wal`, `*.sqlite-shm`, `*.sqlite.imported` and a `reports/`
  folder.
- **G-S8** `README.md` no longer says that no release has been published. It says where releases are and that the
  `manifest.json` in the repository root is only a seed.
- **G-S9** `SPEC.md` says, next to "The date is the earliest play in the history", that R2 deliberately has no
  file-age check on history plays: the import date is when Shoko imported the file, not when the release appeared,
  so such a check would lose the real first-watched date during a first run over an existing library. A later watch
  of a replacement file gets its own date through R3.
- **G-S10** `SPEC.md` section 6 and the README describe G-R1, G-R2, G-P1, G-P2, G-P8 and G-P9 where they describe
  the behaviour today.

## Shoko date kinds

Read from Shoko Server's source at tags `v6.0.0` and `v6.0.1`. The server keeps most timestamps in its local time,
and a value read back from its database has no kind.

- A file's import date (`IVideo.ImportedAt`) is converted to UTC by the server in both versions
  (`VideoLocal.cs`, `DateTimeImported?.ToUniversalTime()`). The plugin reads it as UTC.
- MyList dates (`MylistEntry.ViewedAt`) are parsed as UTC from AniDB in both versions. The plugin reads them as UTC,
  and a value without a kind as UTC.
- A file's last-played date (`IVideoUserData.LastPlayedAt`) is UTC in 6.0.1 (`WatchedDate.FromLocalColumn()`), but
  6.0.0 hands out the database value: the server's local time, without a kind after a restart. **G-R7:** the plugin
  reads this one with `ShokoTime.FromServerLocal`: a UTC value as is, a local value converted, and a value without a
  kind as the server's local time. That is right on both versions, because 6.0.1 never hands out a value without a
  kind. A wall-clock time the server's zone skipped when its clocks went forward is read with the zone's standard
  offset and never throws.
- Writing a watch date: the plugin passes a `DateTimeKind.Utc` value. Both versions store it correctly and send the
  right instant to AniDB. A value without a kind would be stored correctly but sent to AniDB shifted by the server's
  offset, so the kind must stay UTC.

## Left for the maintainer

- `renovate.json`: turn auto-merge off for `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.Data.Sqlite` and
  `Shoko.Abstractions`. The SQLite version must match the one Shoko Server ships.
- `.github/workflows/factory-renovate-healer.yml`: the job that runs updated dependency code holds write tokens.
- `scripts/factory-guardrails.mjs`: does not catch `#nullable disable`, a changed `<Nullable>`, a new
  `.editorconfig` or a floating NuGet version.
- `.github/workflows/`: locked NuGet restore, a check that the manifest version matches the tag, uploading release
  assets only after the manifest check, build attestation and plugin code coverage.
- `global.json` and `mise.toml`: floating SDK and Node versions.
- The plugin version in the project file is still `0.1.0-rc.5`.

## Not done, with reasons

- A session that outlives a revoked admin key: `specs/embedded-admin-session.md` puts ending a session out of scope.
- Revoking the Plex token at plex.tv on unlink: needs a plex.tv call that could not be verified here.
- A sign-in redirect when the session expires inside the embedded page.
- Streaming report files instead of building them in memory.
- Splitting `ReconcileWorker`, `LedgerStore` and the `PlexClient` send pipeline into smaller classes.
