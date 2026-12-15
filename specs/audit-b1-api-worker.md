# Audit batch B1: JSON API, worker, config and plugin wiring

## Scope

Fixes for the audit findings B1-1 to B1-20. Files in scope:

- `source/Shoko.Plugin.PlexReconciler/Web/PxarEndpoints.cs`, `TokenGuard.cs`, `PxarHealth.cs`, and the new
  `SameOrigin.cs`, `PlexLinkService.cs`
- `source/Shoko.Plugin.PlexReconciler/Runtime/ReconcileWorker.cs`
- `source/Shoko.Plugin.PlexReconciler/Config/PlexReconcilerConfig.cs`
- `source/Shoko.Plugin.PlexReconciler/Plugin.cs`
- their tests

Out of scope: the HTML UI (`PxarUiEndpoints.cs`, `PxarHtmlRenderer.cs`), the runner, the planner, the Plex and Shoko
adapters and storage. Existing members the UI calls keep their signatures.

Two guarantees are unchanged: nothing is ever marked unwatched, and a dry run never writes.

## Constraints

- `ReconcileWorker.Enqueue(TriggerRequest)` keeps returning `bool` (true only when a new queue entry was added).
- `WorkerStatus` only gains optional members at the end of its parameter list.
- No new production NuGet packages. The test project may reference `Microsoft.Extensions.TimeProvider.Testing`.
- Saved configurations keep their stored values; only the defaults of a fresh configuration change.

## Acceptance criteria

### Security

- **B1-1** With an empty `WebhookToken`, `POST /pxar/webhook/plex` answers 401 and queues nothing.
- **B1-2** `POST /pxar/trigger` without a valid token accepts only a caller that satisfies the `Admin` policy. An
  authenticated non-admin gets 403 and queues nothing.
- **B1-3** The worker queue is bounded (Changed later: the queue is its own class, `Runtime/TriggerQueue.cs`; the
  worker keeps `TryEnqueue` and the two constants, see G-X3 in `specs/audit-g-review-fixes.md`.):
  - at most `ReconcileWorker.MaxQueuedScopedRequests` scoped requests wait; one more is rejected;
  - a full run is coalesced into a waiting full run of the same mode, for apply and for dry runs, so a full run
    always fits;
  - a scoped request is merged into a waiting scoped request of the same mode while the merged request stays within
    `ReconcileWorker.MaxRatingKeysPerRequest`;
  - a request with more rating keys than that is rejected;
  - `TryEnqueue` reports `Queued`, `Coalesced` or `Rejected`;
  - `/pxar/trigger` and `/pxar/webhook/plex` answer 429 when the request is rejected, and `/pxar/trigger` answers 400
    for too many rating keys.
- **B1-4** Both token routes accept the secret as `?token=` or as the `X-Pxar-Token` header. A repeated value in either
  place is rejected, and when both are sent both must match.
- **B1-5** Every route under `/pxar/auth/plex`, GETs included, answers 403 to a request whose `Origin` or `Referer`
  names another origin or whose `Sec-Fetch-Site` is `cross-site`. A request without those headers passes.
- **B1-6** `PlexLinkService` owns the link state. `GET /pxar/auth/plex/poll` answers 409 for a `pinId` that is not the
  pending one and does not call plex.tv for it. Completing the pending PIN stores the token and clears the pending
  PIN; a repeat for the PIN just linked reports linked without another plex.tv call. Unlinking clears the token and
  the pending PIN. A pending PIN older than `PlexLinkService.PinLifetime` is no longer pending.
  (Changed later: `POST /pxar/auth/plex/poll` completes the link and the GET only reports what the server already
  knows, see F-9 in `specs/audit-f-review-fixes.md`. Unlinking also clears the saved server address and signs the
  token out at plex.tv, see G-P1 and G-X1 in `specs/audit-g-review-fixes.md`.)
- **B1-7** JSON responses under `/pxar/auth/plex` carry `Cache-Control: no-store`. An oversized multipart value is
  answered with 413 without reading exception message text. Handlers receive `TimeProvider` and the logger factory as
  parameters.

### Safe defaults and config

- **B1-8** A new `PlexReconcilerConfig` has `PollMinutes = 0` and `EnableR1EventTrigger = false`.
- **B1-9** `Validate` rejects `PollMinutes` outside 0 to `MaxPollMinutes` (7 days), `SnapshotMaxAgeHours` outside 1 to
  `MaxSnapshotAgeHours`, a negative `MaxWrites`, and a `PathMap` entry that is null or has a null or blank prefix. The
  `[Range]` attributes carry the same bounds. A poll interval above the maximum in a stored configuration is clamped
  by the worker instead of faulting the poll task. The descriptions say what each setting does without unexplained
  rule codes; the webhook token description says an empty token disables the webhook.
  (Changed later: of these, `Validate` rejects only a negative `PollMinutes`, a `SnapshotMaxAgeHours` below 1 and a
  negative `MaxWrites`; a poll interval above 7 days and a blank path map row load, see F-1a and F-1b in
  `specs/audit-f-review-fixes.md`.)

### Worker

- **B1-10** A run that throws logs the exception object. `WorkerStatus.LastError` holds the message of a
  `PlexException` or `ShokoException` and the type name of anything else. After a thrown run `LastRun` is null, so the
  failure time is not shown beside an older run's counts. `LastStatus` keeps its `error:Type` form.
- **B1-11** `WorkerStatus` exposes `ActiveApply` and `ActiveSource` while a run is active, `QueuedRequests`, and
  `EffectivePollMinutes` (the interval the loop started with; 0 when polling is off).
- **B1-12** With no Plex token, no Plex URL or no library sections the worker does not call the runner. `LastStatus`
  is `not_configured`, `LastError` names what is missing, and `ConsecutiveFailures` is 0.
- **B1-13** Comments match behaviour; the duplicated status update, poll enqueue and full-run test are single
  helpers. No behaviour change beyond B1-3.
- **B1-14** Worker tests use `FakeTimeProvider` and wait on worker status changes, not on wall-clock sleeps. The
  heartbeat, `NextPollAt` and the second poll tick are covered. Fakes throw on purpose.

### JSON API

- **B1-15** `/pxar/trigger` answers 400 for a body that is not valid JSON, a body that is not an object, a
  non-empty `rating_key` (query or body) that is not a plain decimal id, a `rating_keys` that is not an array or has
  an invalid entry, and an `apply` that is not `true` or `false`. Nothing is queued. No body, an empty body, `{}` and
  an empty `rating_key` mean a full run (the empty `rating_key` case is the documented Tautulli contract).
- **B1-16** `?apply=false` queues a dry run; the default is apply. The response is
  `{ queued, coalesced, scope, apply, ratingKeys }` and reports what the queue did. The request source is
  `trigger_token` or `trigger_api_key`.
- **B1-17** `GET /pxar/api/runs` lists runs and `GET /pxar/api/runs/{id}` returns one run's meta and rows, both behind
  the `Admin` policy, camelCase, `Cache-Control: no-store`; an unknown or malformed id is 404. Every JSON error
  response has a stable `code` beside the existing `error` text.
  (Changed later: these routes and `/pxar/auth/plex/*` require the `PxarAdmin` policy, which is Shoko's Admin policy
  or the plugin's session cookie, see `specs/embedded-admin-session.md`.)
- **B1-18** Webhook payload reading and scrobble parsing are separate functions from the handler (no behaviour
  change). `PxarHealth` uses `SnapshotState.Value()` and documents the real rule.

### Plugin wiring

- **B1-19** A test builds the container from `Plugin.RegisterServices` with fakes for the Shoko services and resolves
  the worker, the link service and the hosted service. Unused usings are removed.
- **B1-20** The plugin name and its page name are both "Plex AniDB Reconciler".
