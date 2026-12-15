# Admin pages: Shoko's look

## Problem

The `/pxar` pages used a plain light/dark browser style. Inside Shoko's web UI, which is dark only, they looked
foreign and dated (reported on v0.1.0-rc.3 after the iframe sign-in worked).

## Scope

Restyle and lightly restructure the server-rendered pages so they read as part of Shoko's web UI, following the Web
Interface Guidelines. Nothing about what the pages do changes: same routes, same forms, same wording except where a
rule below says otherwise. Still no script on the admin pages and no change to the CSP.
(Changed later: the one answer that shows a new webhook token has a Copy button, a small inline script that its CSP
allows by hash, see `specs/startup-wait-and-webhook-token.md`.)

Out of scope: loading Shoko's Sora font (the CSP allows no font source and the font files have hashed names; the
stylesheet asks for Sora and falls back to the system UI font), a light theme (Shoko's web UI has none), icons.

## Behaviour

1. **Colors** come from Shoko-WebUI's `theme-shoko-gray.css`: panel `#2c333e`, page `#282e38`, border `#21242b`,
   input `#1e2027`, text `#cfd8e3`, primary `#44a3ff`, ok `#10c469`, warning `#f9c851`, danger `#ff6c6c`, the secondary
   surface `#353d4a` (Shoko's top bar color, used for secondary buttons) and its menu-item tints. The pages declare `color-scheme: dark` and `theme-color` `#282e38` and do not
   follow `prefers-color-scheme`.
2. **Shell**: a skip link first, then `<main id="main">`. The pages no longer draw their own top navigation: Shoko's
   sidebar lists each page (Status, Runs, Reported, Ledger), see `specs/native-shoko-integration.md`. The links that
   stay are the ones inside pages (run detail, CSV).
3. **Status page**: four summary tiles (Plex, AniDB MyList, Last run, Next automatic run), then the Plex, AniDB MyList
   and Runs sections as titled cards. The Plex tile says "token stored" only while Plex has not rejected anything; a
   Plex problem makes it "needs attention", and it never says the account is "linked" (a stored token is not a checked
   link).
4. **Single-question pages** (messages, confirmation, unlink, library picker, link pending) are cards.
5. **Buttons**: the recommended action is primary (blue), a destructive one danger (red), everything else secondary.
   Links in an action group look like secondary buttons. The group is a `<div>`, because a browser closes a `<p>` at a
   `<form>`.
6. **Tables** scroll sideways inside their named region, keep numbers aligned (`tabular-nums`), do not break times or
   links, and give a title-and-path cell room to read.
7. **Guidelines**: visible `:focus-visible` rings, no `outline: none`, hover states, `touch-action: manipulation`,
   `overscroll-behavior`, safe-area padding, no `transition: all`, motion off under `prefers-reduced-motion`, `…` for
   an ellipsis, `text-wrap: balance`, a labelled, typed, non-autocompleting search field, and native selects colored
   for the dark theme. Headings and buttons stay in sentence case, as Shoko's web UI writes them, not Title Case.
8. **Sign-in page** (`/pxar/session`) uses the same background and text colors, so the iframe does not flash white.

## Acceptance tests

In `PxarUiEndpointsTests` and `PxarSessionTests`: the stylesheet declares the dark scheme, the theme's colors and
focus and reduced-motion rules and has no `transition: all`, `outline: none` or `prefers-color-scheme`; every page has
the skip link before `<main id="main">`; the action group is a `<div>`; the Plex tile turns to
"needs attention" when Plex rejects the token; single-question pages are cards; the sign-in page is dark and its
message is a polite live region.
