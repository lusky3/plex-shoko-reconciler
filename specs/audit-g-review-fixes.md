# Audit batch G: whole-plugin review fixes

## Scope

Fixes for the findings of the whole-plugin review of December 2026 (code audit, clean code and security lenses).
Files in scope: everything under `source/`, `README.md`, `SPEC.md`, `docs/factory.md`, `.gitignore` and `specs/`.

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
  The UI routes that save settings (`/pxar/link/server`, `/pxar/link/sections`, `/pxar/link/unlink`, completing a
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
  still cleaned up, for valid run ids only. The newest such file is kept, because it may still be in progress.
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
- **G-S11** An earlier spec keeps what it decided at the time. Where a later spec made one of its statements untrue,
  it carries a short "(Changed later: ...)" note at that spot that names the later spec. `docs/factory.md` matches
  the workflows, the guardrail script and the tool configuration as they are now.

### Second round: token sign-out, expired sessions and three refactors (G-X)

- **G-X1** Unlinking also signs the removed Plex token out at plex.tv, so a copy of it (in a backup or a leaked
  settings file) stops working. Only an unlink does this. A token that a new link replaces, and an approved token
  that is dropped because its PIN was superseded, are not signed out: they belong to the same plex.tv device
  (the same client identifier) as the token that stays in use, and it could not be verified that signing one out
  leaves the other working. The plex.tv call and how far it could be verified are recorded under "plex.tv
  sign-out" below.
  - The local change comes first and never depends on plex.tv: the settings are saved, then the sign-out is tried.
  - The sign-out is best effort with the plex.tv client's usual timeout. A failure is logged by its type alone and
    never fails the unlink.
  - After an unlink the Status page says which happened: the token was signed out at plex.tv, or it could not be and
    the "Shoko Plex Reconciler" device should be removed by hand in the Plex account's authorised devices.
  - The unlink confirmation says the token is also signed out at plex.tv, and that a token typed in by hand (for
    example one copied from a browser) is signed out as well.
  - The token never appears in a URL, a log line or an error message.
- **G-X2** A browser whose admin session has expired is told so, with the plugin's own pages.
  - A GET for a `/pxar` page (not `/pxar/api/`, `/pxar/healthz`, `/pxar/trigger`, `/pxar/webhook/` or
    `/pxar/auth/`) from a caller that is not an admin and whose `Accept` header asks for `text/html` answers 303 to
    `/pxar/session?to=<target>`, where the target is one of the values `/pxar/session` already accepts and falls back
    to the Status page.
  - A POST to such a page route from that caller answers 401 with a small HTML page: the session has expired,
    nothing was saved, and a link to sign in again. The same-origin rule still applies first.
  - Every other caller and route answers as before: JSON routes keep their 401 `{ error, code }`, and a request
    without `text/html` in `Accept` keeps the bare 401.
  - The check fails closed. A caller is let through only when the `PxarAdmin` policy succeeds; any exception while
    checking counts as not signed in. No handler of a protected route runs for a caller that is not an admin.
  - It is built as an authentication scheme of the plugin's own that only the page routes name. That is safe
    because Shoko Server sets its default authenticate and challenge schemes explicitly (`APIExtensions.cs` at
    `v6.0.1`: `DefaultAuthenticateScheme` and `DefaultChallengeScheme` are `ShokoServer`), so a second registered
    scheme does not change the server's default.
  - A test in the worker suite changed in this round beyond a rename: it now waits until the loop has read the
    poll interval before it makes the settings unreadable. Its assertions are unchanged; the old wait raced the
    loop's own settings read.
- **G-X3** Three refactors with no change in behaviour. No test is removed or weakened, and a test changes only where
  it names something that moved.
  - `ReconcileWorker`: the trigger queue (pending requests, coalescing, the limits, closing) is its own class. The
    worker keeps the loop, the start-up wait, the timers and run recording.
  - `LedgerStore`: the PXAR import (reading the source file, choosing importable rows, the duplicate check and the
    insert) is its own class. The store keeps opening, migration, reads and the runner's writes.
  - `PlexClient`: one send method owns the timeout and the cancellation source for the whole exchange, body read
    included, in place of the three nested send methods.

### Third round: repository automation (G-M)

The maintainer asked for these. They change files an agent branch may not change by itself; no delegated agent
touched them.

- **G-M1** `renovate.json` does not auto-merge updates of `Microsoft.EntityFrameworkCore.Sqlite`,
  `Microsoft.Data.Sqlite` or `Shoko.Abstractions`. The SQLite version must match the one Shoko Server ships, and a
  newer `Shoko.Abstractions` raises the server version the plugin needs, so a person decides.
- **G-M2** The guardrail script also refuses, on added lines:
  - `#nullable disable` in a C# file;
  - in an MSBuild file: a `<Nullable>` value other than `enable`, `<RunAnalyzers>`, `<RunAnalyzersDuringBuild>` or
    `<EnableNETAnalyzers>` set to `false`, and any `<WarningLevel>`;
  - a `PackageReference`, `PackageVersion` or `GlobalPackageReference` whose version floats (`*`) or is a range
    (starts with `[` or `(`).
  It also treats these as protected paths for an agent branch, whatever folder they are in and however the name is
  capitalised: `.editorconfig`, `.globalconfig`, `nuget.config`, `Directory.Build.targets` and
  `Directory.Packages.props`. CI runs the base branch's copy of the script, so these rules apply to pull requests
  opened after this one is merged.
- **G-M3** NuGet restore is repeatable. Both projects write a `packages.lock.json`, which is committed. CI and the
  release workflow restore with `--locked-mode`, so a restore that would resolve differently fails. A `nuget.config`
  clears inherited sources and allows only nuget.org. Checked locally: a locked restore into an empty package
  folder, and the release workflow's restore, build and `shoko-build` steps, which produced the same five files in
  the zip as before.
- **G-M4** The release workflow checks that the `metadata` branch has not moved since the build before it replaces
  any release asset. Before, a re-run could replace the zip and then stop, leaving the published manifest with the
  old checksum. The later check before the manifest commit stays.
- **G-M5** `scripts/bootstrap-repo-labels.sh` describes the `agent:spec` label as drafting a spec under `specs/`.

## plex.tv sign-out

### The call

`DELETE https://plex.tv/api/v2/users/signout` with the headers `X-Plex-Token` (the token to sign out),
`X-Plex-Client-Identifier`, `X-Plex-Product` and `Accept: application/json`. No body and no query string, so the
token is never in a URL. It is sent by `PlexOAuthClient.SignOutAsync` through the plex.tv client the link flow
already uses: 30 second timeout, redirects not followed.

How the answer is read:

- Any 2xx status counts as signed out. The body is not read.
- 401 also counts as done: plex.tv no longer accepts the token, which is what the sign-out is for.
- Anything else (another status, no answer, a timeout) is a `PlexException`. The link service logs it by its type
  alone and tells the admin to remove the device by hand.

### Sources

- python-plexapi, `plexapi/myplex.py`
  (<https://raw.githubusercontent.com/pkkid/python-plexapi/master/plexapi/myplex.py>):
  `SIGNOUT = 'https://plex.tv/api/v2/users/signout'` and `signout()` sends it with the session's DELETE method and
  the account token in `X-Plex-Token`. Its `query()` accepts 200, 201 and 204 as success. Its documentation
  (<https://python-plexapi.readthedocs.io/en/latest/modules/myplex.html>) says: "Sign out of the Plex account.
  Invalidates the authentication token."
- PlexConnect, `PlexAPI.py` (<https://raw.githubusercontent.com/iBaa/PlexConnect/master/PlexAPI.py>):
  `MyPlexSignOut` sends a DELETE to `/api/v2/users/signout` with only the `X-Plex-Token` header.
- Plex forum thread from March 2023
  (<https://forums.plex.tv/t/sign-out-plex-tv-api-endpoint-changed-plexconnect-erroring-on-sign-out-attempt-now/835439>):
  the old `users/sign_out.xml` call stopped working for PlexConnect, a community member named
  `/api/v2/users/signout` with DELETE as the replacement, and the reporter confirmed that it fixed sign-out. No
  Plex employee answered in the thread.
- Plex's developer documentation (<https://developer.plex.tv/pms/>) does not describe this call. It covers the
  media server and the newer JWT device tokens, and its only sign-out entry is `DELETE /myplex/account` on a media
  server, which unclaims the server and is a different thing. So there is no official description of the call.
- Not used: `DELETE https://plex.tv/devices/{id}.xml` (python-plexapi `MyPlexDevice.delete`) removes a device by
  its plex.tv device id. It needs an extra request to find the id of the device the token belongs to, and that
  request would have to work with a token that may already be invalid. Plex's own open-source Kodi client
  (`plexnet/myplexaccount.py`) only forgets its token locally and calls nothing.

### What was checked against plex.tv

One request on 10 December 2026, with a made-up token and a made-up client identifier and no account:

- `DELETE https://plex.tv/api/v2/users/signout` answered `401` with
  `{"errors":[{"code":1001,"message":"User could not be authenticated"}]}`.
- The same request to a path that does not exist (`api/v2/users/signout-no-such-route`) answered `404` with
  `{"status":404,"error":"Not Found"}`.

So the route exists, accepts DELETE, reads the token from the header, and answers 401 for a token it does not know.

### What was not checked

- A successful sign-out. That needs a real account token, and none was used. The success status (python-plexapi
  allows 200, 201 or 204) and the claim that the token stops working afterwards rest on the sources above, not on a
  test of ours. This is why every 2xx is accepted and the body is ignored.
- Whether the "Shoko Plex Reconciler" entry disappears from the account's authorised devices after a sign-out, or
  only its token stops working.
- Whether plex.tv treats a token typed in by hand (one that belongs to another device, such as a browser) the same
  way. The call carries nothing but the token, so it is expected to sign out whatever device the token belongs to.
- Whether signing out one token ends another token of the same device. This is why a replaced or superseded
  token is not signed out. To find out: link, link the same account again without unlinking, send the sign-out
  for the first token by hand, and check that the second token still answers at `https://plex.tv/api/v2/user`.
  If it does, the sign-out can be widened to replaced and superseded tokens.

A maintainer with a throwaway link can confirm the first three: link, unlink, then check that a request to
`https://plex.tv/api/v2/user` with the old token answers 401.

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

Not done, because they could not be checked without running them on GitHub, or would need a decision:

- `.github/workflows/factory-renovate-healer.yml`: the job that runs updated dependency code holds write tokens.
  Splitting it means redesigning the workflow, and a mistake there only shows when Renovate next opens a failing
  pull request.
- The published manifest says `"version": "0.1.0"` for every release candidate. A local run of the release
  build showed this is how the `shoko-build` tool writes an entry: the numeric version, with the full tag
  (`v0.1.0-rc.6`) and the channel beside it. The workflow cannot change it, and a check for the suffix would fail
  every release candidate. How Shoko Server compares releases with the same version was not checked.
- Build provenance attestation for release assets, and code coverage for the plugin's tests. Both add a new action
  or package to a workflow that can only be tried by running it.
- `global.json` and `mise.toml` float within the .NET 10 SDK and Node 24. Pinning them tighter is a choice about how
  often to take SDK updates.
- The test project references `Microsoft.Data.Sqlite` 10.0.15 while the plugin compiles against the 10.0.12 the
  server ships. Lowering it is a dependency downgrade, which the guardrail refuses. G-M1 removes the way a mismatch
  could reach a release unseen.
- `ci.yml` honours the `human:allow-test-removal` label by who applied it, not when.

## Not done, with reasons

- A session that outlives a revoked admin key: `specs/embedded-admin-session.md` puts ending a session out of scope,
  and the maintainer confirmed leaving it.
- Streaming report files instead of building them in memory: pending, by the maintainer's decision.
