# Multi-user mapping: other Plex users to their own Shoko users

Status: approved on 2026-12-22 and implemented. The live checks before a release are open (see "To check on a live server").

## Intent

The plugin syncs one person: the Plex server owner and one Shoko user. Everyone else who watches on the server is
ignored without a word. Shoko Relay already maps several users. This closes that gap for people who keep the default
Plex agent, and works the same for people who run both plugins.

After this change an admin can pair other Plex accounts with Shoko users. Their Plex plays are then saved as watched
for their own Shoko user.

## Decisions made by the maintainer

- Other users sync from Plex to Shoko only. Nothing is written to Plex for them.
- The owner keeps both directions, unchanged.

## Goals

- Pair a Plex account (Home, managed or shared) with a Shoko user on an admin page.
- Use only the linked owner token. No token of another user is asked for, fetched or stored.
- An install with no pairs behaves exactly as it does today.

## Non-goals

- Writing anything to another user's Plex account, or to AniDB on their behalf.
- Several Plex accounts into one Shoko user, or one account into several.
- Movies, ratings and resume position (separate specs).
- "Mark as played" by another user, unless Plex records it in the play history.

## Anti-goals

Any of these makes the feature a failure even if the sync works:

- Another person's watch counts as the owner's: it reaches AniDB, or marks an item played on the owner's Plex account.
- Going back to rc.7 causes either of those.

## Approaches

| Approach | Trade-off |
|---|---|
| **A. Owner token and per-account play history (chosen)** | One request family the plugin already uses, no new secrets. Only sees plays, not Plex's watched flag. |
| B. One token per user, as Shoko Relay does | Also sees the watched flag, but needs Home switching with PINs, and shared friends' tokens are limited. |
| C. Tautulli's history | Needs another service that many people do not run. |

For the decision engine, the existing planner is reused with the user's Shoko watch data in place of the MyList. A
second planner would have to repeat the path matching, R2 conflict and R3 date rules.

## Findings

Read in code or documentation, not tested on a live server unless stated.

- `PlexClient.GetHistoryAsync` already filters by `accountID`, fixed to 1 (the owner). python-plexapi uses the same
  parameter for any account, and lists the server's accounts from `/accounts`.
- Plex documents the owner's id as always 1. A forum report says other users carry their own account id in webhooks,
  and that id 0 is an unnamed account.
- Shoko 6.0.1 sends a saved watch to AniDB only when the user is its AniDB user (`UserDataService.cs:361`), and allows
  one such user at a time (`UserService.cs:155-163`).
- `LedgerStore.AppliedSets` returns every applied `SetFileWatched` row and `SeenSuccess` matches on the file id alone.
  Neither knows about users. A second user's row in that form would count as the owner's watch, and could plan an R1.
- `ReconcilePlanner` sends an item with no play to R1. For another user that must not happen.
- Checked on a live server on 2026-12-22: with the owner token, `accountID` returned the plays of a managed
  account and of one that is not managed, and both ids matched `/accounts`. Whether the second is a Home member or a
  shared friend was not recorded.
- The same server's `/accounts` lists about 60 accounts with an empty name next to 9 named ones.
- The re-check schedule and its probe ask about the owner's view count only.

## Acceptance criteria

"Owner" is Plex account 1 with the Shoko user of `ShokoUserId` (or its fallback). A "mapped user" is any other pair.

### Settings (S)

- **S-1** `ReconcileRules` gains a list of pairs: Plex account id, Plex account name (display only) and Shoko user id.
  It is empty by default, and a stored file without it loads as empty.
- **S-2** Saving is refused, with a reason and nothing changed, when a pair has account id 1 or lower, a Plex account or
  Shoko user appears twice, the Shoko user does not exist, is the owner's Shoko user, or is Shoko's AniDB user.
- **S-3** S-2's Shoko user checks run again at the start of each run, because Shoko's users can change. A pair that
  fails is skipped with one warning in the log and one report row (`user_mapping_invalid`). The other users still run.

### Planning (P)

- **P-1** For each mapped user, the run reads that account's play history for the selected libraries and plans only the
  items it holds a play for. Owner `ViewCount` and `LastViewedAt` are never used for a mapped user.
- **P-2** Whether something is already watched comes from that Shoko user's own data, read during the run. A file is
  watched when its own record says so (as `ShokoUserStats.Watched` means it). An episode is watched when one of its
  files is, or when Shoko's episode record (`IEpisodeUserData`) says so. The episode record matters when the watched
  file was since replaced or deleted: without it the new file would get the old play's date as a first watch. The latest
  date of all these records is the cutoff for R3. The MyList and the ledger's watches are not consulted.
- **P-3** R2 and R3 apply as for the owner, including the re-watch policy, the earliest-file rule and never replacing an
  existing watch date. A watched entry without a date blocks R3, as today.
- **P-4** No R1 is ever planned for a mapped user.
- **P-5** Reasons that exist only because of the MyList (`not_in_snapshot`, `eid_mismatch`,
  `snapshot_incomplete_multi_episode`, `stale_snapshot`) never appear for a mapped user.
- **P-6** When Plex or Shoko fails while one mapped user's data is read, that user is left out of the run with one
  warning and one report row (`user_read_failed`). The owner and the other users still run, and the run counts as `ok`.
  A failure while the owner's data is read fails the run, as today.
- **P-7** With no pairs, the planned actions, Plex requests and Shoko calls are the same as before.

### Writing (W)

- **W-1** Reads and writes for a mapped user's action go to that Shoko user, never the owner's.
- **W-2** The AniDB generic sync never runs for a mapped user, also for a manually linked file.
- **W-3** The owner's actions run first, then each mapped user in the order of the list. All share `MaxWrites`.
- **W-4** A prerequisite (R3 waiting for an R2) is matched within one user only.
- **W-5** An unreadable owner row in the ledger, or a PXAR ledger waiting for import, holds back the owner's writes only.

### Ledger (L)

- **L-1** `actions` gains nullable `plex_account_id` and `shoko_user_id` columns through the existing add-column step.
  Rows without them are the owner's.
- **L-2** A mapped user's row is stored with its own `kind` value, not the owner's. rc.7 selects rows by kind, so after a
  downgrade it does not take them for the owner's watches. A test runs rc.7's own queries on such a ledger.
- **L-3** "Already written" for a mapped user means the same Shoko user and the same file. Counting repeated failures
  uses the same key.
- **L-4** `AppliedSets` and `R1MarkedKeys` return owner rows only.

### Triggers (T)

- **T-1** A webhook scrobble whose `Account.id` is mapped selects that user for the re-check. Any other id, or none, is
  handled as today. It is not ignored: if Plex ever gave the owner an id other than 1, ignoring unknown ids would drop
  the owner's own scrobbles, and all it would save is one run that changes nothing.
- **T-2** `/pxar/trigger` accepts an optional `account_id`, meant for Tautulli's `{user_id}`. A mapped id selects that
  user for the re-check. Any other id changes nothing, because Tautulli may give the owner an id other than 1. A value
  that is not a number is refused with 400.
- **T-3** A trigger for a mapped user counts as "not played yet" when that account has no play of the item, whatever the
  owner has. It is then re-checked on the existing 90, 120 and 300 second schedule.
  A run in which that user was left out (P-6) uses up one re-check attempt.
- **T-4** The same item can wait for two users at once. Requests for different users are not merged into one that loses
  either of them.
- **T-5** A triggered run still plans every synced user for the named items. The account only steers the re-check.

### Pages and reports (U)

- **U-1** A Users page, linked from Status, shows accounts from `/accounts` that have at least one play on the server,
  plus every account already paired. It asks Plex for one history row per account, not the full history. The owner is
  shown first and cannot be edited. Accounts without a name are not asked about or offered, unless already paired; the
  page says how many were left out.

```
Plex account         Shoko user         Direction
owner                (Shoko user)       both ways
partner              [ partner    v ]   Plex to Shoko
kid                  [ not synced v ]   -
                                        [ Save ]
```

- **U-2** Shoko's AniDB user and the owner's Shoko user are not offered. The page says why.
- **U-3** When Plex cannot be reached the page says so and still shows the saved pairs, and saving cannot drop them.
- **U-4** Status shows how many users are synced and names any pair the last run left out (S-3, P-6).
- **U-5** Reports gain a last column `user` with the Plex account name, empty for the owner. Older reports still open.
  Run, Reported and Ledger pages show the user. Counts of reasons stay totals over all users.
- **U-6** Account names come from Plex and are untrusted: encoded in HTML and guarded in CSV like titles.

### Documentation (D)

- **D-1** README: how to pair users, the one-way rule, Tautulli's `account_id`, and that the first apply run after
  pairing writes the person's past plays too, so do a dry run first.
- **D-2** SPEC: the user model, ledger columns and new reasons.

## Added while building

- A save from an out-of-date Users page is refused and changes nothing: when a pair the page showed is stored
  differently by then, the admin has to open the page again and repeat the change. An account whose choice is already
  what is stored does not count, so the same form can be sent twice.
- A mapped user's R3 actions of one run are written oldest play first. Shoko gives an episode the date of the file that
  was written last, so the newest play has to come last. The owner's R3 actions, first left in rating-key order, are
  now written the same way. This is a later fix to the owner's sync, outside P-7.
- If the Plex address or token changes while a run is reading, the owner's data or a mapped user's, the whole run ends
  as failed before any write, because its plan could mix two servers. P-6 does not apply to this: no user is left out.
  This is a later fix, outside P-7.
- For P-2, a date on Shoko's episode record counts as a watch even when the record's play count is 0.
- Saving checks every pair, not only the changed ones. A pair whose Shoko user is gone, or is now the owner's or
  Shoko's AniDB user, must be changed or set to "not synced" before anything else on the page can be saved.
- The Tautulli data on Status always shows `account_id`, also without pairs. An existing setup without it keeps
  working, but another person's play is then not re-checked for them.
- A history row that names another account, or none that can be read, fails that user's read (P-6), so that nobody's
  plays are saved for somebody else. Such a row does not make an account count as having a play on the Users page (U-1).
- For U-4 and U-5, the account id stands with the name, as in `sam (id 20)`, when another paired account has the same
  name or the account is called "owner" (in any case). An account without a name is shown as `Plex account 20`. Reports,
  the Ledger page and Status use this one rule. An account whose real name is such a label, for example one called
  `sam (id 20)`, can still read like another.
- The search on a run's page finds the owner's rows by "owner", the word the page shows for them.
- The wire value of the new ledger kind is `set_user_file_watched`, and the page is `/pxar/users`.

## Left to the builder

Type and method names, how the user is carried on actions and requests, the wire value of the new kind, and the page's
route, within the existing patterns.

## To check on a live server

Checked before any code was written, because the whole approach rests on it:

1. `accountID` returns another user's plays with the owner token. Passed for a managed account and for one that is not
   managed (see Findings).
2. Those ids match the ones `/accounts` lists. Passed for the same two accounts.

If either fails for a kind of account, that kind is documented as unsupported. If it fails for all of them, this spec
goes back for a new choice of approach.

Before release:

3. The ids match the webhook's `Account.id`. Open: not verified yet.
4. The ids match Tautulli's `{user_id}`. Open: not verified yet.
5. A dry run lists another person's plays under their name, an apply run writes them to their Shoko user, and AniDB
   does not change. Open: not verified yet.

If 3 or 4 fails, nothing wrong is written: the play is not re-checked for that person and is picked up by a later run.

## Known limitations

- Plays removed from Plex's history cannot be synced.
- If the MyList cannot be read, the whole run stops, mapped users included, as today.
- When two Shoko videos have the same AniDB file id and one of them is watched, a play of the other is skipped without
  a report row, as for the owner.
- When the episodes of a manually linked file are already watched through another file, a play of the manually linked
  file is skipped without a report row, as for the owner.
- A mapped account's re-check can wait a few minutes behind the owner's check when Plex is slow. It is not lost.
- When a mapped user marks an episode as unwatched in Shoko, Shoko keeps the play count, which leaves a watch without a
  date. A later Plex play of the same file then writes nothing and gives no report row. A later play of another file of
  the episode is not written either (P-3) and gives a `no_playback` row.
- When a mapped user watches another file of an episode in Shoko after a run has read that person's watches, an older
  Plex play written by that run can replace the episode's date in Shoko. The window starts at that read, not at the
  first write. The dates of the files stay right.
- When a mapped Shoko user is made Shoko's AniDB user later, the plugin leaves the pair out, but Shoko's own MyList sync
  can send that person's stored watches to AniDB. It can also clear them in Shoko where the MyList has the file as
  unwatched (Shoko 6.0.1, `MylistSyncDecisions.cs:82`; `ReadUnwatched` is on by default).
