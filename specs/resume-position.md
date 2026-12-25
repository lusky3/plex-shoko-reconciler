# Resume position

Status: approved on 2026-12-23 and implemented. The live checks 4 to 6 at the end are still open. Changed on 2026-12-24
while planning, also approved: I-1, I-2, I-6, W-1, B-3, A-6, T-2 and T-4. T-2 and T-3 got the limit
after a write to Plex on 2026-12-25, after a review. Target: `0.1.0-rc.10`.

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
| **A. Remember the last position seen on each side (proposed)** | The side that differs from it is the one that changed. Needs one stored row per item. |
| B. The newest time wins | Nothing to store, but the times can't be trusted alone (see Findings). |
| C. The furthest position wins | Simple, but wrong for anyone who went back. |

## Findings

Read in the source of Shoko 6.0.1, Shoko Relay 1.1.0 and python-plexapi. What was tested on a live
server is listed under "To check on a live server".

- Shoko stores a position per file and user. Its "last updated" time also moves when only the audio or subtitle choice
  changes, so it doesn't prove that the position changed.
- Saving a position with the reason `PlaybackProgress` skips Shoko's "95% is watched" rule. AniDB is told only when
  the watched state changes.
- A position can carry its own duration (`ProgressDuration`) when it belongs to another timeline than the file's. Shoko
  6.0.0 doesn't have this yet, and the plugin builds against its interfaces.
- A triggered run reads the MyList, every Shoko file and every selected library, and publishes a report. Only 200
  reports are kept. Pauses and stops come far too often for that.
- Plex has one position (`viewOffset`) per item, not per file. Shoko Relay writes it with `/:/timeline`,
  python-plexapi also with `/:/progress`. python-plexapi notes that time 0 does not work there.
- Shoko Relay reads `viewOffset` from the `media.pause` and `media.stop` webhooks.

## Acceptance criteria

### Which items (I)

- **I-1** Only an item whose Plex paths match exactly one Shoko file by full path. An item with several files is left
  out, because Plex does not say which one was played. A Shoko file that several Plex items use is left out too, for
  example a file with two episodes: each item has its own position, and they would overwrite each other.
- **I-2** Not when either side has the item as watched, or when Plex has a play of it in its history. For a paired user the
  history is that account's. When the history can't be read, nothing is copied for the item.
- **I-3** Not when Shoko's position carries its own duration. The plugin looks for that property at run time, so it
  keeps working on Shoko 6.0.0.
- **I-4** Positions under 60 seconds count as none. Two positions less than 5 seconds apart count as the same.
  A position that Plex sends and that can't be read is unknown, not none: the item is left out until it can be read, and
  an open conflict of it stays open.
- **I-5** A position at or past Plex's played threshold is not copied, in either direction. The threshold is read from
  the server. When it can't be read, 90% counts towards Shoko, and nothing is written to Plex in that run. Shoko's own
  threshold is a server setting that plugins can't read, and A-3 keeps it from being applied. By default Plex also counts
  an item as played from its first credits marker, if that comes earlier. So a position at or past the first credits
  marker is never written to Plex, whatever the server's setting is, and is listed as `position_in_credits`.
- **I-6** Not for a film of a movie library that is not confirmed (`specs/movie-libraries.md`). A dry run lists it, as
  it does for watch dates.

### Which position wins, for the owner (W)

For each Plex item and Shoko file the plugin stores the last position it saw on each side.

| Since then | Result |
|---|---|
| Only Plex changed | Copy to Shoko |
| Only Shoko changed | Copy to Plex |
| Neither changed | Nothing, or still the conflict that is open (W-3) |
| Both changed | Copy the one that is certainly newer (W-2), else report `position_conflict` |
| Nothing stored, one side has a position | Copy it |
| Nothing stored, both have one | As "both changed" |

- **W-1** A side that went back to none is stored as such, and nothing is copied. The other side's old position does not
  come back, and a later change on either side is again "only one changed". When the other side changed
  in the same time, W-2 decides: if the side without a position is the newer one, both are stored and nothing is copied.
- **W-2** "Certainly newer" needs a time that can be trusted:
  - Plex is newer when its `lastViewedAt` is later than Shoko's "last updated", and also later than the change of
    Shoko's position if the plugin saw it. "Last updated" can be too late, which is safe. It is too early only when
    a position is saved with an older date of its own, as an import can do, and then only a change the plugin saw can
    tell.
  - Shoko is newer only when the plugin itself saw the position change, through Shoko's save event, and both that and
    Shoko's "last updated" are later than Plex's `lastViewedAt`. "Last updated" alone is not enough, because a new
    subtitle choice moves it too. The change the plugin saw is not enough either, because an import can save an old
    position now, with its own old date.
  - The difference must be at least 2 minutes. A missing time means a conflict.
- **W-3** What is stored changes after a successful write, when both sides agree, for W-1, for W-5 and for a conflict.
  For a conflict both sides are read again and decided on again, and if it is still a conflict, both positions are
  stored with a mark. It stays a conflict until someone plays the item again on either side: the side that then differs
  from what is stored is the one that changed, and the table applies as usual. Anything else that is stored removes the
  mark. If one side has gone back to none by the second reading and the other still has its position, W-1 applies and
  both are stored. Any other change found there waits for the next run.
- **W-4** What is stored belongs to one Plex server and one Shoko user. After a change of either it is ignored. A run
  finds out once who the owner's Shoko user is and reads and writes positions for that user only.
- **W-5** When one side wins but its position is not copied, whatever the reason (I-5, A-1, A-2, the write cap or a failed
  write), the position the other side had when that was decided, not one read later, is stored for that side, and the winner stays as it was stored (none, if
  nothing was). So the copy is tried again, and the other side's old position never counts as a new one, even when the
  winner goes back to where it was or to none. A dry run (A-5) and a film of a library that is not confirmed (I-6) store
  nothing.

Known limits. The plugin compares what it sees with what it stored, so in a few cases the older position can still come
back:

- a side ends within 5 seconds of the position stored for it, so it looks unchanged (I-4);
- a side moves and goes back to none between two looks, or both sides move between two looks and one goes back to none;
- a conflict is seen but can't be stored, because the run is stopped, the Plex server changes, a side can't be read
  again or moved again at that moment, and one side goes back to none before the next run;
- someone stops in Plex within about a second of a copy from Shoko, and Plex has not saved that stop yet when both sides
  are read again, so the copy overwrites it;
- the clocks of the Plex and the Shoko machine differ by more than 2 minutes, so W-2 compares wrong times;
- the Plex address in the settings is written differently, which counts as another server (W-4), and one side had gone
  back to none before that.

A file that a second Plex item uses in a library that could not be read is not recognised as shared (I-1) in that run,
and by the light path until the libraries are listed again.

### Paired users (B)

- **B-1** Their position comes from the webhook only and goes to Shoko only. Nothing is stored for them, and the W table
  does not apply.
- **B-2** The webhook is sent when they pause or stop, so its position is the current one. It is written also when it is
  earlier than Shoko's, because people go back.
- **B-3** It is dropped when Shoko has the file as watched, or when Shoko's data for it was saved later than 2 minutes
  before the webhook arrived. The 2 minutes cover a webhook that was delayed on its way. A save by the plugin itself does
  not count, so that a pause followed by a stop copies both. A webhook that is delayed for longer can't be recognised,
  because the design does not rely on a time inside it.

### Writing (A)

- **A-1** Both sides are read again right before a write; for a paired user only Shoko, as Plex doesn't show theirs. If either changed since planning, the write is dropped with
  `position_changed`. For the owner W-5 applies, and then the positions just read are decided on once more. What that
  asks to store is stored, but nothing is copied before the next run.
- **A-2** Nothing is written to a Plex item that is being played at that moment. If that can't be read, nothing is
  written to Plex in that run.
- **A-3** Shoko is saved with the reason `PlaybackProgress` and only the position. Tests check that the watched state
  and date stay as they were.
- **A-4** Positions are written after all watch dates and marks, and share "Max writes per run" with them.
- **A-5** A dry run lists what it would copy and stores nothing.
- **A-6** After a write to Plex the item is read again, at most twice, after 1 and after 4 more seconds. If Plex does not
  show the new position, the write counts as failed with `position_not_saved`. W-5 matters most here: even a
  write that changes no position can move `lastViewedAt`, and Plex's old position would then look newer than Shoko's.
  A write that ends in an error is read back too, on both sides, and counts as done when the new position is there.
  After two writes in a row that Plex did not save, a run writes no further position to Plex. After two items in a row
  for which Plex gave no answer when they were read again, a run copies no further position in either direction, so
  that a server that hangs does not hold up the run for each of them. An answer with an error does not count.

### Triggers (T)

- **T-1** Every full run copies the owner's positions and lists them in its report. When the MyList can't be read the run
  ends before that, as today.
- **T-2** The webhook accepts `media.pause` and `media.stop` while the feature is on. One from the owner is handled 10
  seconds later, because Plex can send a webhook before it has saved what the webhook is about. A newer pause or stop of
  the same item starts the 10 seconds again.
  Outside runs the plugin writes to one Plex item at most once a minute. Plex may answer the plugin's own write with
  a stop, and while someone plays in a Shoko player each copy would then cause the next one 10 seconds later. So after
  such a write the owner's next pause or stop of that item is handled a minute after the write began at the earliest.
  It is held and not dropped, because it can be a real one.
- **T-3** A position saved in Shoko by something else is copied too, at most once per minute per file. The plugin's own
  saves don't count. The limit of T-2 applies here too.
- **T-4** T-2 and T-3 don't start a run. They use a light path that reads only the one Plex item with its history and the
  one Shoko file, needs no MyList, publishes no report, and can only copy a position. It never writes a watch date or
  marks anything played. It never overlaps a run: requests wait, and for one item and user the newest replaces an older one.
  A waiting webhook is dropped when the Plex address changes, because its item belongs to the old server (W-4).
- **T-5** To find the Plex item of a Shoko file, the light path uses the item list of the latest read of the libraries.
  The libraries are listed again, at most once an hour, when the file isn't in it, when its item is gone from Plex or has
  other paths, or when the Plex server, the selected libraries or the path map have changed since. Until then nothing is
  copied for the item. A file that several items of the list use does not make it list again.
- **T-6** The write cap counts per run. The light path writes at most one position per request, and none when "Max
  writes per run" is 0.

### Settings, pages and storage (U)

- **U-1** One setting, "Sync resume positions", off by default.
- **U-2** Report rows use rule `R5`, with the old and the new position. Run and Reported pages show them as times.
- **U-3** Positions have their own ledger table with one row per item, which also holds the time and result of the last copy. They are not added to the list of writes, which
  would grow with every pause. An older version ignores the table.
- **U-4** Status shows the latest copies and open conflicts, including those of the light path. The copies for paired
  users come from memory, the last 10 since the start, because nothing is stored for them (B-1). A conflict is no longer open
  once a full apply run finds the item watched or played, left out by I-1 or I-3, or gone from the selected libraries. An item that is only
  held back in that run, or whose library could not be read, keeps it. It also says when paired users exist but no webhook token is set, because their positions then don't sync.

### Documentation (D)

- **D-1** README: what is copied, the conflict rule, that paired users need Plex webhooks and so Plex Pass, and that
  Shoko Relay's "Include Progress" should not cover the same library.
- **D-2** SPEC: R5, the table and the triggers.

## To check on a live server

Checked before any code was written, because the design rests on them. All three passed on 2026-12-23, on one server
with one unwatched episode and the owner's token:

1. Plex changes `lastViewedAt` when an unwatched item is stopped partway. Passed: it was empty before and set after.
2. Writing a position with `POST /:/timeline` changes `viewOffset`, adds no play to the history and does not mark the
   item played. Passed for a position at half of the item. The write also moves `lastViewedAt`.
3. The server's settings give the played threshold to the owner's token. Passed: `LibraryVideoPlayedThreshold`.

Because of the second result, `lastViewedAt` can be the time of the plugin's own write. W-2 stays safe: at that moment
both sides hold the same position, and any later change in Shoko has a later time. A test covers this, also for the
case that the stored position was lost.

Before release:

4. The pause and stop webhooks carry `viewOffset` and the account id, also for a paired user, and the history of one
   item can be asked for with `metadataItemID`.
5. A position goes from Plex to Shoko and back without a further write in the next run.
6. An item with credits markers gives them with `includeMarkers=1`, as `Marker` entries of type `credits` with
   `startTimeOffset` in milliseconds.
