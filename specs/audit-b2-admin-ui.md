# Audit batch B2: admin UI

## Scope

Fixes for the audit findings B2-1 to B2-27. Files in scope:

- `source/Shoko.Plugin.PlexReconciler/Web/*` (the HTML pages, the link service, the JSON poll route)
- `source/Shoko.Plugin.PlexReconciler/Runtime/ReconcileWorker.cs`
- `source/Shoko.Plugin.PlexReconciler/Plex/PlexOAuthClient.cs`, `IPlexOAuthClient.cs`
- `source/Shoko.Plugin.PlexReconciler/Plugin.cs`, `manifest.json`
- their tests

Out of scope: the planner, the runner, storage, the Plex server client, the settings class and the docs.

## Constraints

- No JavaScript. Pages are forms, links and server rendering.
  (Changed later: two pages carry a script. The sign-in page `/pxar/session` loads `/pxar/session.js`, see
  `specs/embedded-admin-session.md`, and the answer that shows a new webhook token has a Copy button, see
  `specs/startup-wait-and-webhook-token.md`.)
- Every value that is not a literal is HTML-encoded where it is written, attributes and URLs included.
- Only a same-origin POST changes state. No GET changes state.
- Nothing is ever marked unwatched, and a dry run never writes.
- Wire values in CSV, JSON, run meta files and the ledger do not change.

## Routes

| Method | Path | Changes state |
| --- | --- | --- |
| GET | `/pxar` | no |
| GET | `/pxar/run/apply` | no (confirmation page) |
| POST | `/pxar/run?apply=true\|false` | yes (queues a run) |
| GET | `/pxar/runs`, `/pxar/runs/{runId}`, `/pxar/runs/{runId}/csv` | no |
| GET | `/pxar/reported` | no |
| GET | `/pxar/ledger` | no |
| POST | `/pxar/link/start` | yes (starts a plex.tv PIN) |
| GET | `/pxar/link/pending` | no |
| POST | `/pxar/link/check` | yes (stores the token once approved) |
| GET | `/pxar/link/servers` | no |
| POST | `/pxar/link/server` | yes (saves the server address) |
| GET | `/pxar/link/sections` | no |
| POST | `/pxar/link/sections` | yes (saves the libraries) |
| GET | `/pxar/link/unlink` | no (confirmation page) |
| POST | `/pxar/link/unlink` | yes (removes the token) |

`GET /pxar/link/check` is removed.

(Changed later: the unlink POST also removes the saved server address and signs the token out at plex.tv, see G-P1
and G-X1 in `specs/audit-g-review-fixes.md`. Later routes: `/pxar/session` in `specs/embedded-admin-session.md`,
`POST /pxar/rules` in `specs/native-shoko-integration.md` and `/pxar/webhook-token` in
`specs/startup-wait-and-webhook-token.md`.)

## Acceptance criteria

### Safety and flow

- **B2-1** The status page has a "Dry run (changes nothing)" button and an "Apply changes..." link to
  `GET /pxar/run/apply`. That page says "Apply marks episodes played in Plex and sets watch dates in Shoko and AniDB,
  up to {MaxWrites} writes.", names the newest full dry run and its write count when there is one, says that apply
  plans again, and has an "Apply now" form (POST `/pxar/run?apply=true`) and a "Cancel" link. The GET queues nothing.
  The UI says "dry run" for what was "Run Plan", `plan` and `dry_run`.
- **B2-2** `POST /pxar/run` redirects to `/pxar?queued=dry`, `apply`, `already`, `already-dry` or `full` according to
  `TryEnqueue`. The status page maps those values to fixed sentences and shows nothing for any other value.
- **B2-3** The status page says "Idle" or "Running: apply (web UI), started ...", and how many requests wait. While a
  run is active or waiting the page carries `<meta http-equiv="refresh" content="10;url=/pxar">` and no run controls.
  The poll row is labelled "Next automatic apply run".
- **B2-4** The last failure is shown as a sentence: a rejected token, a Plex server that did not answer (with the
  address), missing settings (with links to the steps that set them) and an unavailable ledger each have their own
  text. After a failed or skipped attempt the counts row reads "none (run failed)" or "none (run did not start)".
- **B2-5** With no library selected the status page warns "none selected: runs will scan nothing" and links to the
  picker. Saving the picker with nothing ticked is a 400 that says "Select at least one library." and saves nothing.
- **B2-6** One row "Plex account" reads "token stored" or "not linked". With a token and no server the page links
  "Next step: choose a server". The last Plex error is shown in the Plex section.
- **B2-7** `GET /pxar` does not call the snapshot reader. It shows "MyList at last run: ok / stale / unavailable" from
  the last run, with the consequence and remedy for stale and unavailable.
- **B2-8** The page shows the interval the worker started with. When the configured value differs it says "Poll
  interval changed: restart Shoko to apply."

### Plex link flow

- **B2-9** The pages use `PlexLinkService` and `SameOrigin`. `POST /pxar/link/check` takes no parameters and acts on
  the pending PIN only. The PIN code is not printed as text.
  (Changed later: the check form carries the PIN id, and a check for another PIN than the pending one answers 409,
  see F-8 in `specs/audit-f-review-fixes.md`.)
- **B2-10** `PollPinAsync` throws `PlexPinExpiredException` (a `PlexException`) for a 404. `StartPinAsync` returns the
  PIN's `expiresAt` and `expiresIn` when plex.tv sends them. `PlexLinkService.CompleteAsync` returns `Expired` for a
  PIN plex.tv no longer knows and for the PIN that aged out here, and forgets it. `GET /pxar/auth/plex/poll` answers
  410 `{ linked: false, expired: true, code: "pin_expired", error }` for it. The pages tell three failures apart:
  plex.tv did not respond, the sign-in request expired, and the chosen Plex server could not be reached; each offers
  its next step. The pending page says "Approve within N minutes" and has "Start over".
- **B2-11** The server picker marks the current address "(current)", names the last column "Action" and has
  "Cancel". Saving first calls the Plex server at the chosen address; when that fails the answer is 502 "Shoko could
  not reach {uri}." and nothing is saved. An address plex.tv did not return is still refused.
  (Changed later: a plain `http` address that is not local gets no button and is refused with a 400, see G-P2 in
  `specs/audit-g-review-fixes.md`.)
- **B2-12** `GET /pxar/link/unlink` asks "Remove the stored Plex token? Server and library choices are kept." and
  removes nothing. After the POST the status page says the choices are kept for linking again.
  (Changed later: unlinking removes the server address too and keeps only the library choices, and the token is
  signed out at plex.tv. The page asks "Remove the stored Plex token and server address? Library choices are kept.",
  see G-P1 and G-X1 in `specs/audit-g-review-fixes.md`.)

### Reading results

- **B2-13** Run rows lead with the title and path, then a sentence for the action; ids follow.
- **B2-14** The run detail and Reported pages have a legend for R1, R2, R2b and R4. (Changed later: rule R2b is
  called R3 from `0.1.0-rc.6`, see `specs/rule-r3-rename.md`.) Statuses and reasons have a label
  and a one-line description, with the wire value in a `title` attribute or in small text. `no_shoko_match` names the
  Path map setting; `capped` names the Max writes setting. Column headers are words.
- **B2-15** The runs list has "Started (UTC)" from the run id and "Trigger" from the run meta. The worker passes the
  request's source to the runner. With no run in memory the status page shows the newest report. A dry run's header
  reads "Dry run. Nothing was changed. {n} writes would be made." and links to the apply confirmation. The Reported
  page compares with the previous full run of the same mode and says so.
- **B2-16** Times are `2026-12-07 18:04 UTC` inside `<time datetime="...">`.
- **B2-17** A run with no rows says "Nothing to change." when the MyList was ok, and names the cause when it was stale
  or unavailable.
- **B2-18** The ledger has readable headers, a "Run" column that links to the run, and "Watch date written (UTC)".
  An unavailable ledger is a 503 page with the cause, not an exception. Paging is computed in one place.
- **B2-19** The reason filter is a dropdown of the reasons in that run. A "Clear filters" link shows while a filter is
  set.
- **B2-20** The status page shows the path map entry count, the acting Shoko user, and the webhook and trigger URLs
  with `YOUR_WEBHOOK_TOKEN` in place of the token. With an empty token it says the webhook is disabled.

### Accessibility, layout, naming

- **B2-21** `:root{color-scheme:light dark}`; every text colour reaches 4.5:1 on its background in both schemes.
  (Changed later: the pages are dark only and do not follow `prefers-color-scheme`, see `specs/admin-ui-theme.md`.)
- **B2-22** `<nav aria-label>`; the current page has `aria-current="page"`, a page under it `aria-current="true"`;
  both are styled. Message pages name their section.
  (Changed later: the pages have no top navigation; Shoko's sidebar lists each page, see
  `specs/native-shoko-integration.md`.)
- **B2-23** `<th scope="col">`, `<th scope="row">` for key/value tables, no empty header cell, a `<main>` landmark,
  the library checkboxes in `<fieldset><legend>`, visible focus.
- **B2-24** Wide tables sit in a scrolling region with `tabindex="0"` and an accessible name.
- **B2-25** "libraries" throughout; "Plex AniDB Reconciler" as title and heading; the status page says once that PXAR
  is the short name.
- **B2-26** Table cells are encoded unless wrapped as `Markup`. `StatusView` is built by property name. The library
  form parsing is its own function. `RunFilters.Q` is `RunFilters.Search`.
- **B2-27** The CSP gains `form-action 'self'` and `base-uri 'none'`. UI responses carry `Referrer-Policy:
  same-origin`. `no-referrer` is not used: it makes browsers send `Origin: null` on the page's own form POSTs, which
  the same-origin check refuses.
