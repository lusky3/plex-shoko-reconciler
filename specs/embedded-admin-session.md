# Admin pages inside Shoko's web UI: sign-in for an embedded page

## Problem

Shoko's web UI shows the plugin page as `<iframe src="/pxar">`. Shoko has no cookie sessions: it authenticates a
request by an API key in the `apikey` header or query. A browser sends neither when it loads an iframe, so every
admin page answered 401 and the page showed "unauthorized" to a signed-in admin (reported on v0.1.0-rc.2).

The web UI keeps the signed-in user's API key in the tab's `sessionStorage` (key `state`, field `apiSession.apikey`)
and, when "remember me" is on, in `localStorage` (key `apiSession`, field `apikey`). Its iframe sandbox allows
scripts and same-origin access, and the page is served from Shoko's own origin.

## Scope

- The plugin page opens an anonymous bootstrap at `/pxar/session` that turns the web UI's API key into a short-lived
  session cookie for `/pxar`, then goes on to `/pxar`.
- The admin pages and JSON routes accept that cookie as well as Shoko's own authentication.
- The admin pages themselves stay script-free under the existing CSP.

Out of scope: the webhook and trigger routes (they keep their token or API-key rules), changing Shoko's
authentication, a login form, ending a session when the admin signs out of Shoko.

## Behaviour

1. The plugin page's URL is `/pxar/session`. (Changed later: there are four plugin pages, each at
   `/pxar/session?to=<key>`, and the redirect after sign-in goes to the named page, see
   `specs/native-shoko-integration.md`.)
2. `GET /pxar/session` is anonymous. With a valid session cookie it answers 303 to `/pxar`. Without one it answers 200
   with a small HTML page that loads `/pxar/session.js`. `GET /pxar/session.js` is anonymous static JavaScript.
3. The script looks for the API key in `sessionStorage` (`state`, `apiSession.apikey`), then `localStorage`
   (`apiSession`, `apikey`), sends `POST /pxar/session` with an `apikey` header, and on a 204 goes to `/pxar`. When there
   is no key, or the answer is not 204, it says so in the page and does not navigate.
4. `POST /pxar/session` is the only route that creates a session. It authenticates the way the trigger does (Shoko's
   own scheme, then the Admin policy): no authenticated caller is 401, a caller who is not an admin is 403, an admin is
   204 with `Set-Cookie`. A request that `Sec-Fetch-Site` or `Origin` marks as cross-site is 403.
5. The cookie is `pxar_session`: an unguessable random value, `HttpOnly`, `SameSite=Strict`, `Path=/pxar`, `Secure`
   when the request is HTTPS (Changed later: also when the request's `Origin` header has the scheme `https`, see G-P10
   in `specs/audit-g-review-fixes.md`.), living at most 12 hours. The server keeps the sessions in memory and forgets one after
   60 minutes without a request, or after 12 hours. At most 64 sessions exist; the oldest go first. A restart ends them
   all and the bootstrap signs in again.
6. The admin pages, `/pxar/auth/plex/*` and `/pxar/api/*` require the `PxarAdmin` policy: Shoko's Admin policy, or a
   valid session cookie. The answers for no login (401) and a non-admin (403) are unchanged. (Since audit batch G this holds for callers that do not ask for `text/html`; a browser gets the sign-in redirect or the expired-session page, see G-X2 in `specs/audit-g-review-fixes.md`.) State changes keep the
   same cross-site check. `/pxar/trigger` and `/pxar/webhook/plex` do not accept the cookie.
7. An unknown, forged or expired cookie is the same as no cookie.
8. The bootstrap page and `session.js` carry `Cache-Control: no-store` and `nosniff`. Only the bootstrap page's CSP
   allows scripts, and only from `'self'`; the admin pages keep `default-src 'none'`.

## Acceptance tests

`PxarSessionTests`, `PxarSessionStoreTests`:
- `/pxar/session` without a cookie is 200 HTML with `<script src="/pxar/session.js">` and a CSP of `script-src 'self'`;
  with a valid cookie it is 303 to `/pxar`; `/pxar/session.js` is JavaScript that mentions `sessionStorage` and `apikey`;
- an admin `POST /pxar/session` is 204 with an `HttpOnly; SameSite=Strict; Path=/pxar` cookie, an anonymous one is 401
  and a non-admin one 403, both without a cookie, and a cross-site one is 403;
- the cookie alone opens `/pxar`, `/pxar/api/runs` and the `/pxar/auth/plex` GET routes, and the admin page keeps the
  script-free CSP;
- a cookie-authenticated POST marked cross-site is 403;
- the cookie does not open `/pxar/trigger`;
- a forged cookie is 401; a cookie idle for 61 minutes is 401;
- the store hands out distinct unguessable tokens, forgets idle and old ones, and evicts the oldest past 64.
