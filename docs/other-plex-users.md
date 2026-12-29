# Other Plex users

Other people who watch on your Plex server can have their plays saved in Shoko, each for their own Shoko user. You pair a Plex account with a Shoko user on the plugin's Users page. Without pairs, only the Plex owner is synced.

Syncing paired users has not been tried on a live Plex and Shoko server yet. The open checks are listed in [the specification](../specs/multi-user-mapping.md#to-check-on-a-live-server).

1. Make sure the person has a Shoko user of their own.
2. Open Users in the sidebar, or follow "Pair users" on the Status page. The table is there once Plex is linked and a server is chosen; before that the page says what to do first.
3. If you want to look before anything is written, first turn off what starts apply runs by itself: polling, "Run when Shoko marks a file watched", and the webhook in Plex or Tautulli. Then restart Shoko: the polling change only applies after a restart, and re-checks that are already waiting can still start an apply run until then. Otherwise an apply run can start before your dry run. With "Sync resume positions" on, a pause or stop is copied without a run as soon as the pair is saved, so turn that off too. That only holds these positions back: no dry run lists a paired user's position. For your own positions, see how to look first in [Resume positions](resume-positions.md#resume-positions).
4. Choose a Shoko user for each Plex account you want to sync and press "Save users". "not synced" removes a pair.
5. Do a dry run and read the rows with the person's name in the User column. The name has the account id with it, for example `sam (id 20)`, when two paired accounts share it or it is "owner". The first apply run after pairing also writes the person's past plays, not only new ones.

What is synced for a paired user:

- Plex to Shoko only. Nothing is written to Plex for them and nothing is sent to AniDB.
- Plays, and with [Sync resume positions](resume-positions.md#resume-positions) on also the position where they pause or stop. The points below are about plays.
- Only plays in Plex's play history count, and only in the libraries you selected. A play that was removed from the history is not seen, and neither is an episode marked as played by hand, unless Plex lists it in the history.
- R2 and R3 apply as for the owner, but they compare with what Shoko has as watched for that Shoko user, not with the AniDB MyList. R1 never applies.
- The plugin uses the linked token of the Plex owner only. It never asks for a token of another person.
- Each run syncs the owner first and then the paired users in the order of their pairs. "Max writes per run" counts all of them together, so a long play history can take several runs.
- An empty MyList, an unreadable ledger row or a PXAR ledger that waits to be imported holds back the owner's watch dates only. A MyList that can't be read at all stops the run for everyone.
- Removing a pair leaves the watches that were already saved. If you move a pair to another Shoko user, the next apply run saves the plays for the new user too, and the old one keeps theirs.

About the Users page (`/pxar/users`):

- Accounts that have not played anything are not shown, and neither are accounts without a name. The page says how many have no name. An account that is already paired is always shown.
- Shoko's AniDB user and the Shoko user of the Plex owner can't be chosen, because another person's watches would then count as the owner's. A Shoko user can be paired only once.
- If the pairs were changed since you opened the page, for example in another tab, your save is refused and nothing changes. Open the page again and repeat your changes. Sending the same form twice, for example with a double click, is fine.
- A pair is marked "left out" when its Shoko user no longer exists, or is now the owner's or Shoko's AniDB user. Runs skip it. Choose another Shoko user for it or set it to "not synced": until then, nothing else on the page can be saved either.
- When Plex or Shoko's user list can't be read, the page shows the saved pairs but you can't change them.
- Unlinking Plex and linking again keeps the pairs, and so does choosing another server. The other server may use different account ids, so check the page after you choose one. The notice after you save the libraries says so too.

If a pair can't be used, or reading that person's data fails, the run leaves that person out and goes on with the others. The report then has one row with `user_mapping_invalid` or `user_read_failed`. "Synced users" on the Status page counts the owner and every saved pair, including pairs that are left out. The ones the last run left out are named below it. Reports contain the Plex account names of paired users.

To save a person's play soon after they watched, use a webhook or Tautulli; see [Triggers and API](triggers-and-api.md#triggers-and-api).

Limits you may run into:

- When Plex is slow, the re-check of a paired user's play can wait a few minutes behind the owner's (see [Webhook timing](triggers-and-api.md#webhook-timing)).
- If two files in Shoko have the same AniDB file id and one of them is watched, a play of the other is skipped and gets no row in the report. This also applies to the owner.
- If a paired person marks an episode as unwatched in Shoko, Shoko keeps its play count. The plugin still sees the file as watched, now without a date, so a later Plex play of the same file writes nothing and gets no row in the report. A later play of another file of the episode is not written either; it gets a `no_playback` row.
- If a paired person watches another file of the same episode in Shoko during a run, after the run has read that person's watches, an older Plex play can replace the date Shoko shows for the episode. The dates of the files stay right.
- Don't make a paired Shoko user Shoko's AniDB user later. The plugin then leaves the pair out, but Shoko's own MyList sync can send the watches stored for that person to AniDB. It can also clear them in Shoko where the MyList has the file as unwatched, because Shoko's setting for reading unwatched states is on by default.

If you go back to `0.1.0-rc.7`, paired users are no longer synced. That version does not take their ledger rows for the owner's, and the watches already saved stay in Shoko. It drops the pairs when it saves the libraries, the path map or the re-watch rule, so check the Users page after you upgrade again.
