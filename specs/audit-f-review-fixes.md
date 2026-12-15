# Audit batch F: review fixes and loose ends

## Scope

Fixes for the findings F-1 to F-19 that two reviews of the integrated audit branch raised, plus what earlier batches
left open. Files in scope: everything under `source/`, `README.md`, `SPEC.md`, `docs/factory.md` and `specs/`.

Out of scope: `.github/`, `scripts/`, `tests/`, `package.json`, `global.json`, `renovate.json`, `AGENTS.md` and the
project files.

Two guarantees are unchanged: nothing is ever marked unwatched, and a dry run never writes.

## Acceptance criteria

### Upgrade safety and fail-closed behaviour

- **F-1a** Any configuration that loaded before this audit still loads. `Validate` and the `[Range]` attributes
  reject only: a Plex section id below 1, a negative `PollMinutes`, a `SnapshotMaxAgeHours` below 1 and a negative
  `MaxWrites`. A poll interval above 7 days, a snapshot age of any size and a path map row with a blank or missing
  prefix (or a null row) all pass.
- **F-1b** The runtime tolerates those values: the poll interval is treated as 7 days, and a blank or null path map
  row maps nothing.
- **F-1c** A settings provider that throws does not end the worker loop. At start the loop comes up with polling off.
  A request that finds the settings unreadable ends with status `error:<Type>`, a `LastError` that says the plugin
  settings could not be loaded, and counts as a failed run. The next request runs normally once the settings load.
- **F-3** An applied `set_file_watched` ledger row whose file id, AniDB file id, episode ids or time cannot be read
  (missing counts as unreadable) blocks every R2 and R2b write of that run. (Changed later: rule R2b is called R3
  from `0.1.0-rc.6`, see `specs/rule-r3-rename.md`.) Those actions are listed as `skipped` with
  the reason `ledger_row_unreadable`, in a dry run too. R1 marks still run: a missing ledger watch can only make the
  planner plan fewer of them. The run's result carries the row ids, the worker's status is `ledger_unreadable`, its
  `LastError` names the first row id, and the run counts as failed.
- **F-4** When the ledger fails after a write that succeeded, the partial report lists that action as `applied` with
  the detail `ledger_write_failed`. The run still stops and rethrows. When no write was made the row stays `failed`
  with the exception type.

### Web

- **F-2** A 3xx answer from the Plex server raises a `PlexException` whose message says the Plex URL redirects and
  that the final address must be set. It carries the status code and never the `Location` value. The status page and
  the library picker show it with a link to the server picker.
- **F-6** `POST /pxar/trigger` authorised by the admin identity answers 403 `cross_origin` when the request is not
  same-origin. Without `Origin`, `Referer` and `Sec-Fetch-Site` it is accepted. A request authorised by the webhook
  token is not checked.
- **F-7** The trigger stops reading rating keys at the first key past `MaxRatingKeysPerRequest` distinct ones and
  answers 400 `too_many_rating_keys`; anything after that key is not validated. Repeats are dropped and the first-seen
  order is kept.
- **F-8** The pending page's check form carries the PIN id in a hidden field and shows when the request was started.
  A check that names another PIN than the pending one answers 409 with "This sign-in request was replaced by a newer
  one. Use the newest tab or start again." and asks plex.tv nothing. The PIN code is neither rendered nor read from a
  request.
- **F-9** `POST /pxar/auth/plex/poll` completes the link. `GET /pxar/auth/plex/poll` reports `{ linked }` (410 with
  `expired` for an expired PIN, 409 for an unknown one) without asking plex.tv and without storing anything.
- **F-10** A webhook token of only whitespace never matches, and the status page shows it as not set.
- **F-11** Tests enumerate the real endpoint table: every endpoint except `/pxar/webhook/plex`, `/pxar/trigger` and
  `/pxar/healthz` carries the Admin policy; every POST refuses a cross-origin request; the set of GET routes is fixed
  and none of them changes state.
  (Changed later: the policy on those endpoints is `PxarAdmin`, Shoko's Admin policy or the plugin's session cookie,
  and the `/pxar/session` routes are anonymous as well, see `specs/embedded-admin-session.md`.)
- **F-12** With the worker loop stopped, the status page says so, shows the last error, keeps the run controls hidden
  only while that is true, and does not reload itself.
- **F-13** The run source constants live in `Domain.RunSources` and every producer uses them. The run API returns
  `source`.
- **F-14** `/pxar/healthz` computes the heartbeat tolerance from the poll interval the loop is using.
- **F-15** `PlexException` carries a failure kind and, for an HTTP answer, the status code. The admin pages sort Plex
  failures by that kind and no longer read message text.
- **F-16** The settings display name and the missing-setting text say "Plex libraries".
- **F-17** The webhook answers a scrobble with `{ queued: false, ignored: true, reason: "not_configured" }` and queues
  nothing while no library is selected. Other ignored events carry `not_a_scrobble` or `other_library`.
- **F-18** The `SnapshotMaxAgeHours` description, the README and SPEC say the setting has no effect today. One code
  comment says so where the age is computed.

### Tests and docs

- **F-5** The scenario test asserts that the run wrote nothing to Shoko.
- **F-19** `README.md` and `SPEC.md` describe the pages, routes and answers of the final code.
