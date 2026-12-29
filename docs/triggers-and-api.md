# Triggers and API

All routes are on the Shoko server, under `/pxar`. Error responses are JSON `{ "error": "...", "code": "..." }`; `code` is stable for scripts.

## Shared token

`/pxar/webhook/plex` and `/pxar/trigger` take the webhook token as `?token=<token>` or as the `X-Pxar-Token` header. Use the header where you can; it stays out of URL logs. Plex can only send the query form. A request that sends both must have the right token in both, and one that repeats either is refused.

Both routes answer 503 with the code `settings_unavailable` while the plugin's settings can't be loaded. The body does not say why; the Shoko log names the kind of error.

## `POST /pxar/webhook/plex`

For a Plex webhook (Plex Pass). Set the webhook URL in Plex to `<shoko-address>/pxar/webhook/plex?token=<token>`. Plex can't send headers, so the token is in the URL and can appear in Shoko's request log; treat that log as sensitive. Webhooks must also be turned on in the settings of the Plex server itself, or it sends none.

- Needs the token. With an empty "Webhook token" setting the route answers 401 to everything: the webhook is disabled, not open.
- A `media.scrobble` event for a selected library queues a run: an apply run scoped to that one item.
- With "Sync resume positions" on, `media.pause` and `media.stop` for a selected library queue a copy of that item's [resume position](resume-positions.md#resume-positions), without a run. If `Account.id` is the account of a paired user, the position in the webhook is copied to their Shoko user. With any other id, or none, the plugin reads the owner's position from Plex 10 seconds later.
- Other events are accepted and ignored.
- The run after a scrobble covers the Plex owner and every paired user. If the webhook's `Account.id` is the Plex account id of a paired user, the plugin checks the item again for that person instead of the owner when Plex has not recorded the play yet (see [Webhook timing](#webhook-timing)). With any other id, or none, it checks again for the owner.
- Answers 202 with `{ "queued": ..., "coalesced": ... }` for a scrobble, `{ "queued": true }` for a pause or stop, or `{ "queued": false, "ignored": true, "reason": "..." }` when nothing is queued. The reasons are:
  - `not_a_scrobble`: an event the plugin does not use. A pause or stop gets it too while "Sync resume positions" is off.
  - `not_configured`: no library is selected yet. For a pause or stop also when the Plex URL or the Plex token is missing.
  - `other_library`: the item is in a library that is not selected.
  - `no_position`: a pause or stop of a paired user without a position that can be read.
- 400 for a body that is not the multipart form Plex sends, 413 for one over 2 MiB, 429 (with `Retry-After`) when the run queue is full or too many positions wait.

## `POST /pxar/trigger`

For Tautulli and scripts. In Tautulli, add a Webhook notification agent with the URL `<shoko-address>/pxar/trigger`, method POST, trigger on Watched, JSON Headers `{"X-Pxar-Token": "<token>"}` and JSON Data `{"rating_key": "{rating_key}", "account_id": "{user_id}"}`. The Status page shows these lines with your address and, right after you generate a token, the token.

Tautulli's Test Notifications button sends the header and data fields of the dialog itself, not the saved ones, so fill the header in there too. A test with empty data queues a full apply run.

`account_id` tells the plugin whose play it was. It matters only if you paired other Plex users. An agent you set up without it keeps working, but then the plugin checks only whether the owner has played the item. A play of another person that Plex records after the trigger can then wait for a later run.

Not yet confirmed on a live server: that Plex's webhook and Tautulli's `{user_id}` use the same account ids as the plugin's Users page, which shows the id of every account except the owner's. If they differ, nothing wrong is written, but the play is not checked again for that person and waits for a later run. A pause or stop of that person then counts as the owner's: the plugin compares the owner's own position, and the person's is not copied.

### Webhook timing

Tautulli's default "watched" point for TV episodes is 85%, but Plex records a play at about 90%. A webhook can therefore reach the plugin a minute before Plex lists the play, and the item still looks unplayed. When an apply run started by a webhook, or by `/pxar/trigger` with the webhook token, finds a requested item not played yet, the plugin reports it as `deferred_not_played_yet` and checks that item again after 90 seconds, then after 2 minutes, then after 5 minutes, in runs with the source `recheck`. Before the first and the second of these checks the plugin asks Plex for just those items; an item Plex still shows unplayed waits for its next check without a run and without a report row. The third check always runs in full. If the third check still finds no play it reports `recheck_gave_up` and stops. In the rare case that the run queue is full when a check comes due, that check counts as missed; an item given up that way shows only in Shoko's log, not in a report or in the Status notice. The waiting checks are kept in memory only, so a restart drops them. A play that Plex records after the last check, or after a restart, is picked up by the poll if `PollMinutes` is on, otherwise by the next manual or triggered run. Dry runs never re-check. The Status page shows a notice when webhooks named items Plex had no play for. If those were watched episodes, raise Watched Percent for TV Episodes in Tautulli to 90 or higher. A trigger that fires for an item that was not watched, such as Playback Stop on a half-watched episode, is deferred and counted in the same way, and ends as `recheck_gave_up`.

When the webhook or trigger names a paired user, the same checks are made for that person: not played yet then means that this account has no play of the item, whatever the owner has played. All three of these checks run in full. If the person is left out of one of these runs, that check counts as missed. The checks of a paired user can start a few minutes late when Plex is slow to answer the question about the owner's items.

- Auth: the token, or a Shoko admin API key sent the way Shoko's own API takes it. No credentials: 401. A valid key of a non-admin user: 403.
- A request authorised as a Shoko admin (not by the token) is refused with 403 `cross_origin` when a browser says another site started it: `Sec-Fetch-Site: cross-site`, or an `Origin` or `Referer` on another host or port (or with `http` when the request came over HTTPS). Scripts and `curl` send none of these headers and are not affected.
- `apply=false` in the query queues a dry run. The default is an apply run.
- Scope: `rating_key` in the query (repeatable), or a JSON body with `rating_key` and/or `rating_keys` (an array). With no rating key, or an empty one, it queues a full run. At most 200 different rating keys per request; reading stops at the first one over the limit.
- `account_id` (optional), in the query or in the JSON body: the Plex account whose play it was, as one plain number. If that account is paired, the request used the webhook token and Plex has no play of the item by that account yet, the item is checked again for that person instead of the owner. Any other number changes nothing. A request with a Shoko admin API key and a dry run never start these checks, so the account has no effect there. An empty value counts as none, and a full run ignores it.
- Answers 202 with `{ "queued", "coalesced", "scope", "apply", "ratingKeys" }`. `scope` is `full` or `scoped`. `coalesced` is true when a waiting request already covers this one.
- 400 for an invalid `apply`, a rating key that is not a plain number, an `account_id` that is not one plain number (`invalid_account_id`), more than 200 rating keys (`too_many_rating_keys`), or a body that is not valid JSON or not a JSON object; 413 for a body over 1 MiB; 429 (with `Retry-After`) when the run queue is full.

Example of a scripted dry run:

``` bash
curl -X POST -H "X-Pxar-Token: <token>" "<shoko-address>/pxar/trigger?apply=false"
```

## Run API

Both need a Shoko admin and return JSON.

- `GET /pxar/api/runs`: the stored runs, newest first, with mode, scope, snapshot state, `source` (what started the run: `poll`, `shoko_event`, `plex_webhook`, `trigger_token`, `trigger_api_key`, `web_ui`, `scheduled_action`, `recheck` or `quick_action`; null when not recorded) and counts per status.
- `GET /pxar/api/runs/{id}`: one run and its rows. 404 for an unknown id.

## `GET /pxar/healthz`

Needs no login. Answers 200 while the background worker is alive, fewer than 3 runs in a row have failed, and Shoko has not reported a failed start-up; otherwise 503. The body has `status`, `loop`, `snapshot`, `lastRun`, `failedRuns` and `unhealthy`.

`status` is `waiting` while a run waits for Shoko to finish starting, or retries because Shoko's database is not ready yet (after 15 seconds, then 30 seconds, then every 60 seconds). Waiting is not a failure and does not by itself make healthz unhealthy: `failedRuns` does not change, but a failure streak from before the wait still counts, so healthz answers 503 if 3 runs had already failed.

## Plex link API

The admin pages use their own form routes. For scripts there are JSON routes under `/pxar/auth/plex`, all for a Shoko admin and all refused with 403 `cross_origin` when another site started the request. A failed call to plex.tv answers 502 `plex_unavailable`, and a token that can't be saved or removed answers 500 `settings_not_saved` and changes nothing:

- `POST /pxar/auth/plex/start`: starts a sign-in request and returns `{ "pinId", "code", "authUrl" }`.
- `POST /pxar/auth/plex/poll?pinId=<id>`: asks plex.tv whether the request was approved and, if so, stores the token. `{ "linked": true }` or `{ "linked": false }`; 410 `pin_expired` when the request ran out of time; 409 `unknown_pin` for any other id.
- `GET /pxar/auth/plex/poll?pinId=<id>`: the same answers from what the server already knows. It asks plex.tv nothing and stores nothing, so only the POST completes a link.
- `GET /pxar/auth/plex/resources`: the servers the linked account owns. 409 `not_linked` when no token is stored.
- `POST /pxar/auth/plex/unlink`: removes the stored token and the saved server address, then asks plex.tv to sign the token out. The removal comes first and does not depend on plex.tv. Answers `{ "linked": false, "signedOut": true }` when plex.tv accepted the request or already refuses the token. `signedOut` is false when no token was stored, or when plex.tv could not be reached or answered with an error; in the second case the token may still work, so remove the "Shoko Plex Reconciler" device by hand under authorised devices in your Plex account. Library choices and user pairs are kept. The same request is sent for a token you typed in by hand, so the browser or app it was copied from may have to sign in to Plex again. Only an unlink asks for the sign-out: a token that a new link replaces is not signed out.

Unlinking from the Status page ("Unlink Plex…", then "Remove the token") does the same, and the Status page then says whether the token was signed out at plex.tv.
