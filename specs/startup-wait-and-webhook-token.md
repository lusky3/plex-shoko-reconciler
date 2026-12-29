# Wait for Shoko to start; webhook token on the Status page

Status: proposed. Target release: 0.1.0-rc.6. (Changed later: implemented; the code is in the repository.)

## 1. Runs wait for Shoko to start

### Problem

With polling on, the worker queues a run as soon as its hosted service starts. Shoko starts plugins and hosted services before it connects its database and fills its cache, so that run's first read throws `DatabaseNotReadyException` (Shoko 6.0.1; on 6.0.0 the same read fails differently). Every Shoko restart therefore records one failed run, raises `failedRuns`, and three restarts close together without a good run make `/pxar/healthz` answer 503.

### Behaviour

1. The worker waits for Shoko before it runs anything: `ISystemService.WaitForStartupAsync()` (Shoko.Abstractions 6.0.0, `Shoko.Abstractions.Core.Services`), which returns at once when Shoko has already started. The heartbeat starts before the wait, so `loop` stays `ok` while it waits.
2. While waiting, the worker status is `waiting` (`WorkerStatus.Waiting`). `/pxar/healthz` reports `"status":"waiting"`; the Status page shows "Waiting for Shoko to start". Waiting never changes `failedRuns`.
3. Requests that arrive while waiting (Plex webhook, `/pxar/trigger`, the Shoko event, the Run buttons) are queued as usual, with the usual coalescing and limits, and run once Shoko has started. The poll timer, and so the start-up run, starts after the wait. The poll interval setting is read after the wait.
4. A scheduled action that runs while Shoko is starting waits the same way before it runs.
5. If Shoko reports that its start-up failed (`StartupFailedException`), the worker logs an error, records `error:StartupFailedException` as a failed run, and runs nothing until Shoko is restarted. From then on `/pxar/healthz` answers 503 with `unhealthy` "Shoko failed to start; the plugin does not run", since one failed run alone would not reach the 3-run limit. (Changed later: from then on the queue is closed, so a new request is rejected and nothing waits, see G-R4 in `specs/audit-g-review-fixes.md`.)
6. Without an `ISystemService` (tests, or a host that doesn't provide one), the worker behaves as if Shoko had started.

### Safety net: "not ready" during a run

1. Shoko not ready means: the exception, or any exception in its `InnerException` chain, has the full type name `Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException`. The type is matched by name because it doesn't exist in Shoko.Abstractions 6.0.0, which the plugin builds against.
2. The snapshot reader rethrows such an exception as a `ShokoNotReadyException` instead of wrapping it in `ShokoException`, and the runner doesn't turn it into `snapshot_unavailable`. Nothing is reported or written for that attempt.
3. The worker treats a not-ready run (thrown directly, or found in the chain) as waiting: status `waiting`, no change to `failedRuns`, no `error:` status, logged at Information without a stack trace. It then retries the same request after 15 s, 30 s, then every 60 s, until a run gets past the not-ready point. A completed run resets the back-off.
4. A scheduled action that hits not-ready reports it to Shoko as a failed action with a plain message ("Shoko is still starting"); the worker status follows rule 3 but the action isn't retried.

### Acceptance criteria

1. A run queued before Shoko has started runs only after start-up completes; with polling on, exactly one poll run follows start-up.
2. While waiting, `/pxar/healthz` reports `"status":"waiting"` with `failedRuns` unchanged, and waiting alone never makes it unhealthy (it answers 200 unless an earlier streak of 3 failed runs already did); the Status page shows the waiting state.
3. A webhook or trigger request received while waiting is queued and runs after start-up.
4. A run that throws `DatabaseNotReadyException` (directly or as an inner exception) is retried after 15 s, then 30 s, then 60 s, does not raise `failedRuns`, and never shows `error:DatabaseNotReadyException`.
5. A `StartupFailedException` from Shoko is logged and recorded as a failed run, and no run starts.
6. With no `ISystemService`, behaviour is unchanged from before.

## 2. Webhook token on the Status page

### Problem

`WebhookToken` defaults to a random 32-hex value, but Shoko's settings form masks it and offers no way to see or regenerate it, so the default can't be used. Tautulli's Test Notifications also sends the test dialog's own headers and data rather than the saved ones, which caught the operator out.

### Behaviour

1. The Status page gets a "Webhook token" panel (admin only, like the rest of `/pxar`):
   - whether a token is set; when empty: "Webhook disabled. `/pxar/trigger` accepts only a Shoko admin API key.";
   - a "Generate new token" button that leads to a confirm page (GET, changes nothing) saying the current token stops working at once, so Tautulli and Plex must be updated;
   - ready-to-paste settings with the page's own address (`scheme://host` of the request), using `YOUR_WEBHOOK_TOKEN` as the placeholder:
     - Tautulli Webhook agent: URL `<address>/pxar/trigger`, method POST, Watched JSON Headers `{"X-Pxar-Token": "<token>"}`, JSON Data `{"rating_key": "{rating_key}"}`;
     - Plex webhook URL `<address>/pxar/webhook/plex?token=<token>`;
   - a note that Tautulli's Test Notifications sends the dialog's own header and data fields, so the header must be filled in there too, and that a test with empty data queues a full apply run.
2. Confirming posts to `/pxar/webhook-token` (same-origin rule as every `/pxar` POST). The plugin generates 16 random bytes from a cryptographic RNG as 32 lowercase hex characters (the same function as the setting's default), saves it as `WebhookToken` through the plugin settings, and answers 200 with the Status page showing the new token once, in the panel and in the examples. The answer is not a redirect, so the token never appears in a URL; `/pxar` responses are already `Cache-Control: no-store`.
3. The saved token takes effect on the next request; no restart.
4. In that answer, a "Copy" button next to the token copies it to the clipboard (the clipboard API on HTTPS or localhost, a select-and-copy fallback on plain HTTP) and says "Copied." in a status line. The button is a small fixed inline script that holds no secret. Only that answer's `Content-Security-Policy` allows it, by its SHA-256 hash; every other `/pxar` page keeps its no-script policy. The button starts `hidden` and the script reveals it, so without scripts there is no dead button. The token text also selects as a whole on one click (`user-select: all`), for copying by hand.
5. A save that fails validation answers 400 with the message; any other failure is logged (without the token) and answers 500 "See the Shoko log". The old token stays in place.
6. The existing token is never shown again: no "Reveal". The token never appears in a log line, a report, `/pxar/healthz`, the runs API, a redirect, or any page other than that one answer.

### Acceptance criteria

7. Posting the confirm form sets `WebhookToken` to a new 32-character lowercase hex value and the answer shows it once; a later GET of `/pxar` does not contain it.
8. Right after generating, `/pxar/trigger` accepts the new token and rejects the old one with 401.
9. The confirm GET changes nothing; a cross-origin POST is refused with 403 and an anonymous one is refused; neither changes the token.
10. The token appears in no captured log line, no report file, no `/pxar/healthz` or runs API body, and no `Location` header.
11. With an empty token the panel says the webhook is disabled.
12. README and SPEC.md describe the waiting state and the token panel, and [Triggers and API](../docs/triggers-and-api.md) has the Tautulli test-dialog note.
13. The token answer has a hidden "Copy" button for the new token and one inline script; its `Content-Security-Policy` is the usual `/pxar` policy plus `script-src` with that script's SHA-256 hash, and the script contains no token. Every other `/pxar` page has no script and the usual policy.
14. After a `StartupFailedException`, `/pxar/healthz` answers 503 with that reason although only one run failed.
15. When the start-up wait ends, it clears only its own `waiting`: if a run (such as a scheduled action) found Shoko not ready while start-up finished, the status stays `waiting`.
