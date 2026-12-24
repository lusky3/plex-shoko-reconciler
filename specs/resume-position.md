# Resume position

Status: proposed on 2026-12-24, waiting for the maintainer's approval. Target: after movie libraries.

## Intent

Someone stops an episode halfway in Plex and wants to go on in another player that uses Shoko, or the other way
round. We don't know which players people use, so the plugin must not depend on one of them.

## Decisions made by the maintainer

- "We don't know what other users could be using. The more robust the better." Read here as: both directions for the
  Plex owner, and no write when it is unclear which position is right.
- Paired users sync from Plex to Shoko only (decided for `specs/multi-user-mapping.md`).

## Goals

- Copy the position of a half-watched item between Plex and Shoko, both ways for the owner.
- Off by default. While it is off, no extra request is made and nothing is stored.

## Non-goals

- AniDB. It has no resume position.
- Resetting a position to the start on the other side.
- Positions of something already watched (a re-watch in progress).
- Reading a paired user's position in a normal run. The owner's token does not show it.

## Anti-goals

Any of these makes the feature a failure even if positions sync:

- Someone loses their place because an older position replaced a newer one.
- A position marks something watched, or sends anything to AniDB.
- Two copies keep triggering each other.

## Approaches

| Approach | Trade-off |
|---|---|
| **A. Remember the last position both sides had (proposed)** | The side that differs from it is the one that changed. Needs one stored row per item. |
| B. The newest time wins | Nothing to store, but the times can't be trusted alone (see Findings). |
| C. The furthest position wins | Simple, but wrong for anyone who went back. |

## Findings

Read in the source of Shoko 6.0.1, Shoko Relay 1.1.0 and python-plexapi. Nothing was tested on a live server.

- Shoko stores a position per file and user. Its "last updated" time also moves when only the audio or subtitle choice
  changes, so it doesn't prove that the position changed.
- Saving a position with the reason `PlaybackProgress` skips Shoko's "95% is watched" rule. AniDB is told only when
  the watched state changes.
- A position can carry its own duration (`ProgressDuration`) when it belongs to another timeline than the file's.
- Plex has one position (`viewOffset`) per item, not per file. Shoko Relay writes it with `/:/timeline`,
  python-plexapi also with `/:/progress`. python-plexapi notes that time 0 does not work there.
- Shoko Relay reads `viewOffset` from the `media.pause` and `media.stop` webhooks.

## Acceptance criteria

### Which items (I)

- **I-1** Only an item whose Plex paths match exactly one Shoko file by full path. An item with several files is left
  out, because Plex does not say which one was played.
- **I-2** Not when either side has the item as watched, or when Plex has a play of it in its history.
- **I-3** Not when Shoko's position carries its own duration.
- **I-4** Positions under 60 seconds count as none. Two positions less than 5 seconds apart count as the same.
- **I-5** A position at or past Plex's played threshold is not copied, in either direction. The threshold is read from
  the server. When it can't be read, 90% counts towards Shoko, and nothing is written to Plex in that run. Shoko's own
  threshold is a server setting that plugins can't read, and A-3 keeps it from being applied.

### Which position wins (W)

The plugin stores, per user, Plex item and Shoko file, the last position both sides had.

| Since then | Result |
|---|---|
| Only Plex changed | Copy to Shoko |
| Only Shoko changed | Copy to Plex (owner only) |
| Neither changed | Nothing |
| Both changed | Copy the one whose time is newer by at least 2 minutes, else report `position_conflict` |
| Nothing stored, one side has a position | Copy it |
| Nothing stored, both have one | As "both changed" |

- **W-1** A side that went back to none counts as changed. Nothing is copied then, so a cleared position does not come
  back from the other side.
- **W-2** When a time needed for the comparison is missing, the result is `position_conflict`.
- **W-3** The stored position changes only after a successful write, or when both sides already agree.
- **W-4** A stored position belongs to one Plex server. After a change of server it is ignored.

### Writing (A)

- **A-1** Both sides are read again right before a write. If either changed since planning, the write is dropped with
  `position_changed`.
- **A-2** Nothing is written to a Plex item that is being played at that moment. If that can't be read, nothing is
  written to Plex in that run.
- **A-3** Shoko is saved with the reason `PlaybackProgress` and only the position. Tests check that the watched state
  and date stay as they were.
- **A-4** Positions are written after all watch dates and marks, and share "Max writes per run" with them.
- **A-5** A dry run lists what it would copy and stores nothing.

### Triggers (T)

- **T-1** Every run copies the owner's positions for the items in its scope.
- **T-2** The webhook accepts `media.pause` and `media.stop` while the feature is on. For the owner it starts a run for
  that item. For a paired user it copies the position in the webhook to their Shoko user.
- **T-3** For a paired user the webhook's position is the newest by definition, unless Shoko's changed after the
  webhook arrived.
- **T-4** A position saved in Shoko by something else queues a run for that item, at most once per minute per file. The
  plugin's own saves don't.
- **T-5** A run started by T-2 or T-4 handles positions only. It never writes a watch date or marks anything played.

### Settings, pages and storage (U)

- **U-1** One setting, "Sync resume positions", off by default.
- **U-2** Report rows use rule `R5`, with the old and the new position. Run and Reported pages show them as times.
- **U-3** Positions have their own ledger table with one row per item. They are not added to the list of writes, which
  would grow with every pause. An older version ignores the table.
- **U-4** Status says when paired users exist but no webhook token is set, because their positions then don't sync.

### Documentation (D)

- **D-1** README: what is copied, the conflict rule, that paired users need Plex webhooks and so Plex Pass, and that
  Shoko Relay's "Include Progress" should not cover the same library.
- **D-2** SPEC: R5, the table and the triggers.

## To check on a live server

Before any code is written, because the design rests on them:

1. Plex changes `lastViewedAt` when an unwatched item is stopped halfway. If not, every "both changed" case is reported.
2. Writing a position to Plex changes `viewOffset`, adds no play to the history and does not mark the item played.
   If it does either, the direction to Plex is dropped.
3. The server's settings give the played threshold to the owner's token.

Before release:

4. The pause and stop webhooks carry `viewOffset` and the account id, also for a paired user.
5. A position goes from Plex to Shoko and back without a further write in the next run.
