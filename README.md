# Plex AniDB Reconciler (Shoko plugin)

A Shoko Server 6 plugin that keeps Plex and AniDB watch state in step, in both directions:

- When AniDB has every episode of a file as watched and the Plex item has never been played, the plugin marks the Plex item played (rule R1).
- When Plex shows a play and AniDB has the episode unwatched, the plugin saves the watch date on the exact Shoko file that Plex played (rule R2). A play of a different release of an episode that is already watched gets its own date (rule R3).
- Anything it can't decide safely is listed in the run report and not written (rule R4).

It never marks anything unwatched on Plex, Shoko or AniDB, and it never overwrites a watch date Shoko already has.

The plugin writes to Shoko, not to AniDB directly: it saves the file's watch data for a Shoko user through Shoko's plugin API. Passing that on to the AniDB MyList is Shoko's own job and follows Shoko's AniDB settings.

This is about the owner of the Plex server and one Shoko user. Other people who watch on the server can be synced too, each to their own Shoko user and from Plex to Shoko only. See [Other Plex users](#other-plex-users).

"PXAR" is the name of the earlier standalone Python tool (`plex-anidb-reconciler`) that this plugin replaces. It survives as the short name in the plugin's URLs (`/pxar/...`) and in the `X-Pxar-Token` header.

## Prerequisites

- Shoko Server 6. The plugin targets .NET 10 and `Shoko.Abstractions` 6.0.0; Shoko 5 is not supported.
- A Shoko admin account. The plugin page and its API need Shoko's Admin policy. Open the page from Shoko's web UI while signed in: it picks up your Shoko session by itself and keeps its own sign-in until it has been idle for an hour, and for 12 hours at most. Shoko's web UI gives embedded pages no credentials of their own, so opening `/pxar` directly in a browser tab without going through the web UI sends you to the plugin's sign-in page, which signs you in only if it finds the web UI's sign-in in that browser tab (a script or `curl` gets a 401). When the sign-in expires, the next page you open signs in again by itself, and a form you submit after it expired tells you nothing was saved.
- A Plex Media Server that the Shoko host can reach over HTTP or HTTPS, and the Plex account that owns it. Play history is read for the server owner's account and for the accounts you pair with a Shoko user.
- Plex Pass, only if you want Plex webhooks. The [resume positions](#resume-positions) of paired users need them. Everything else works without them.

## Install

Add the plugin's repository to Shoko, then install from there:

1. In Shoko's Web UI, open Settings > Plugin Management > Repositories and press "Add Repository".
2. Enter a name, for example `Plex AniDB Reconciler`, and this manifest URL:

   ``` text
   https://raw.githubusercontent.com/lusky3/plex-shoko-reconciler/metadata/manifest.json
   ```

3. Open Settings > Plugin Management > Browse, find "Plex AniDB Reconciler" and press "Install". Shoko shows the release notes first; confirm there.
4. When the plugin is listed under Installed with a "Restart required" badge, restart Shoko. Plugins register their services when the server starts.

Shoko shows a release candidate by its number: `v0.1.0-rc.10` is `0.1.0-dev.10` or `0.1.0.10`.

### Updating to a newer release candidate

If you come from rc.8 or older and ticked a movie library there, read [Movie libraries](#movie-libraries) when you update.

Install the new version from Browse as above and restart Shoko. All releases so far are release candidates, which Shoko files under its Dev channel. A stable Shoko server doesn't list those under "Check For Updates" and doesn't install them by itself. On Shoko 6.0.1 you can change that for all plugins with the environment variable `SHOKO_PLUGIN_UPDATE_CHANNEL=Dev`.

Update Shoko to 6.0.1 before you go from rc.7 or older to rc.8 or newer. Those candidates were all plain `0.1.0`, and Shoko 6.0.0 takes that for a newer version than `0.1.0.10`: it goes on loading the old one, and Browse lists the new one only under "Show older versions". If you stay on 6.0.0, uninstall the old version first, with "Remove plugin configuration" unticked, then install `0.1.0-dev.10` from "Show older versions". Uninstalling leaves the ledger and the reports in place.

### By hand

Every release on the [GitHub releases page](https://github.com/lusky3/plex-shoko-reconciler/releases) has a zip, with its checksum in `SHA256SUMS.txt`. Unpack it into a folder of its own in Shoko's `plugins` folder and restart Shoko. When you replace an older version, delete that version's folder, but keep `plugins/d043353b-3a04-449b-9dd8-71d7c039987b`: it holds the ledger and the reports (see [Where things live](#where-things-live)).

To build the plugin yourself, see [Build and test](#build-and-test).

## First run

Nothing runs on its own after a fresh install. Polling and the Shoko event trigger are off by default, and a run is skipped until a Plex token, a Plex URL and at least one library are set.

1. Open "Plex AniDB Reconciler" in Shoko's Web UI sidebar. It is only offered to admins, and it has five entries: Status, Runs, Reported, Ledger and Users. Start on Status. Users pairs other Plex accounts with Shoko users (see [Other Plex users](#other-plex-users)); until Plex is linked and a server is chosen it only says what to do first.
2. Press "Link with Plex". The next page has a link, "Open plex.tv and approve the link", that opens plex.tv in a new tab. Approve there, come back and press "Check link status". The page does not check by itself. If you start another sign-in request, in this tab or another, the older page says it was replaced.
3. Choose a server and press "Use this address". Only servers the linked account owns are offered, because the account token is sent to the server you pick. The address is tested before it is saved. An address marked "not encrypted" uses plain `http`; a remote one has no button, because the token would cross the internet in clear text. If you really want it, type it as the Plex URL in Shoko's settings.
4. Tick the TV and movie libraries that hold anime and save. Libraries of other types are not offered. For movies, see [Movie libraries](#movie-libraries). You can come back to the picker with "Choose libraries" on the Status page. It refuses an empty selection, and with no library no run starts.
5. If Plex and Shoko see the same files under different folders (for example Plex `/data/anime` and Shoko `/mnt/anime`), add a path map entry in the Rules panel on the Status page.
6. On the Status page, press "Dry run (changes nothing)". Or run "Preview Plex and AniDB changes" under Settings > Scheduled Actions. A dry run plans everything and writes nothing. The page reloads every 10 seconds while a run is active or waiting, so save Rules changes before you start a run.
7. Read the result on the Runs page. Each row is one Plex item or Shoko file with the rule, the status and the reason. Rows with status `dry_run` are what an apply run would write; rows with status `reported` need your attention and are never written.
8. When the dry run looks right, follow "Apply changes…" on the Status page. It leads to a confirmation page that says what apply does and how many writes the newest full dry run would make; "Apply now" there starts the run. Apply plans again at that moment, so the result can differ from the dry run if something changed in between.
9. Optionally turn on polling, the Shoko event trigger or a webhook (below). All three start apply runs without asking.

## Running a reconcile

Under Settings > Scheduled Actions, Shoko lists two actions for this plugin:

- "Apply Plex and AniDB changes" plans and writes. It asks you to confirm first.
- "Preview Plex and AniDB changes" is a dry run and writes nothing.

Both are manual only: they never run on a timer (automatic runs use the poll interval below) and they show up in the Runs page with the source `scheduled_action`. While one runs, the Status page shows it as the current run, and its result counts in Last run and in the failed-run count `/pxar/healthz` reports, like any other run. If Plex isn't linked, the Plex URL is empty, no library is chosen or the settings can't be read, the run is refused and says why. A scheduled action waits for Shoko to finish starting first. If Shoko's database is still not ready, the run fails with "Shoko is still starting" and is marked failed in the Scheduled Actions list; run it again later. A run that can't read Shoko's files or the MyList for any other reason is marked failed there too, and so is a run in which a write failed, the Plex owner's watch dates were held back because a ledger row can't be read, or none of the selected Plex libraries could be read. The message names the run and says why. A failure to read the data of a paired user does not fail the run: that user is left out (see [Other Plex users](#other-plex-users)). A run you cancel is reported to Shoko as cancelled, not as finished. The Status page has the same Dry run and Apply buttons.

## Quick actions

Shoko can list an action on a series, an episode and a file. The plugin adds one to each, named "Sync with Plex" (`SyncSeriesWithPlexAction`, `SyncEpisodeWithPlexAction` and `SyncVideoWithPlexAction`):

- It runs the normal comparison, but only acts on the AniDB episodes of that series, episode or file. A series covers all its episodes, an episode covers itself, and a file covers the episodes it is linked to. It covers the Plex owner and every paired user.
- It is for Shoko admins only and always applies: there is no preview and no confirmation prompt. For a preview, use "Preview Plex and AniDB changes" (see above). There is no action on a group.
- It appears wherever Shoko lists actions for those entities. This has not been confirmed in Shoko's web UI yet; if you don't see it there, please report it.
- Planning covers every Plex item whatever the scope, so a quick action costs about as much as one normal run. Only what is listed and written is narrowed.
- The run is recorded on the Runs page with the source `quick_action`, and a quick action waits its turn behind a run in progress like any other run.
- When it has nothing to change (the episodes are already in sync, or they are not in the chosen Plex libraries), it logs one Information line in Shoko's log that names the kind, the id and the run id. A series, episode or file with no AniDB episode logs one line too and starts no run. A run that wrote nothing but has rows (reported only, capped by `MaxWrites`, or skipped) logs one line with the number of rows per status. A run that ends not cleanly (a failed write, an unreadable ledger row, an unavailable MyList, no selected library that could be read) fails the job in Shoko's queue with the run id in its message; other failures, such as a Plex error while the owner's data is read, surface the underlying error without a run id. When reading a paired user's data fails, that user is left out and the run goes on.

## Movie libraries

Movie libraries are synced like TV libraries, under the same [rules](#rules), for the Plex owner and for paired users. Films are matched to Shoko by their file path, so the path map applies to them too. Reports show a film as `Title (Year)`, or the title alone when Plex has no year.

Movie libraries have not been tried on a live Plex and Shoko server yet. The open checks are listed in [the specification](specs/movie-libraries.md#to-check-on-a-live-server).

### A movie library you ticked in rc.8 or older

rc.8 and older read nothing from a movie library. So that years of plays are not written before you have seen them, the plugin writes nothing for such a library until you save the library picker again:

1. Do a dry run from the Status page.
2. Read it on the Runs page. Rows with status `dry_run` are what would be written.
3. On the Status page, follow "Choose libraries" and press "Save libraries".

The Status page says that a movie library is not confirmed only after a run of rc.9 or newer. Don't take a Status page without that note to mean there is nothing to confirm.

Until you save, an apply run lists what it would write for these films as `skipped` with `library_not_confirmed`. An episode in a TV library also waits, with the same `library_not_confirmed`, in two cases: the movie library holds the same file, or the same person played a film of the same AniDB episode earlier and that play is still waiting. Written first, the later date would make the film's play impossible to write. If the waiting file holds more than one AniDB episode, later plays of its other episodes wait too. An earlier play is written right away. What waits is written after you save.

Press "Apply changes" on the Status page after you save, or let the next poll run. A webhook or Shoko action for a single episode can come first: a later play of the same AniDB episode then waits, as `prerequisite_not_applied`, until a full apply run has written the earlier play. The exception is `partial_episode` in [the list of reasons](#reasons-you-are-likely-to-see).

### After a change of the Plex URL

The confirmation counts only for the Plex URL that was set when you saved the library picker, because another server uses the same library ids for other libraries. When the URL changes, films wait again as described above, until you save the picker or set the earlier URL again. This also happens when you only choose another address of the same server. TV libraries need no confirmation.

### A movie library you tick now

Saving the picker confirms the movie libraries you ticked, so the next apply run writes their past plays. If you want to look first, do it in this order:

1. Turn off what starts apply runs by itself: polling, "Run when Shoko marks a file watched", and the webhook in Plex or Tautulli.
2. Restart Shoko. A changed poll interval only applies after a restart, and re-checks that are already waiting can still start an apply run until then.
3. Tick the library in the picker and press "Save libraries".
4. Do a dry run and read it on the Runs page. If it doesn't look right, untick the library and save before you go on.
5. When it looks right, turn on again what you turned off, and restart Shoko so that polling starts. With polling on, the first apply run starts right after that restart; with polling off, press "Apply changes" on the Status page first.

With "Sync resume positions" on, the positions of its films can be copied without a run as soon as you save the library. Turning that setting off as well holds them back, but then a dry run does not list them either. To look at them first, set "Max writes per run" to 0 as described in [Resume positions](#resume-positions).

### Going back to rc.8

If you go back to `0.1.0-rc.8`, films are no longer synced: that version finds nothing in a movie library. The plays already written stay. It does not know the confirmation either, and drops it when it saves the libraries, the path map, the re-watch rule or the user pairs. After you upgrade again, films then wait until you save the picker. If it saved none of these, the confirmation can still count, and the next apply run writes films.

### Libraries with other films

A movie library can also hold films that aren't anime. A film with no file that Shoko knows is reported as `film_not_in_shoko`, which is expected. The Reported page lists that reason last. When a movie library has films and Shoko knows none of them, not counting films that Plex lists without a file, the run adds one `library_without_match` row: if the library holds anime, check the path map.

### Films with several files

A played film whose Plex item holds several different Shoko files is reported as `multi_version`. If Shoko knows only some of the item's files, the film is reported as `no_shoko_match`. A film split over several files, or AniDB's "Part 1 of 2" entries, are not joined into the complete film.

## Resume positions

If you stop an episode or film halfway in Plex, the plugin can carry that position to Shoko, so that a player that reads Shoko picks up where you left off. It works the other way round too. Turn on "Sync resume positions" in the plugin's settings in Shoko; it is off by default, and while it is off the plugin neither asks for positions nor stores any.

What starts a copy:

| What happens | Whose position | Direction | When |
| --- | --- | --- | --- |
| An apply run over your whole library, such as "Apply changes", the poll or the scheduled action | the Plex owner's | both | after the run's watch dates and marks |
| A player saves a new position in Shoko | the Plex owner's | both | right away, then at most once a minute for each file |
| The owner pauses or stops in Plex | the Plex owner's | both | 10 seconds after the last pause or stop, but not within a minute after such a copy wrote the item's position to Plex |
| A paired user pauses or stops in Plex | theirs | Plex to Shoko only | right away |

The last two need a [Plex webhook](#post-pxarwebhookplex), and so Plex Pass. For the owner everything works without one, but a position from Plex then waits for the next full run or a save in Shoko.

A copy waits while a run is active. It also takes longer when the plugin has to list your libraries first, for example after a restart of Shoko or for an item that is new in Plex. It does that at most once an hour. Until the libraries are listed again, a pause, stop or save for such an item is not copied, and it is not tried again later. The owner's position is copied by the next full run, with a later pause or stop in Plex, or when a player saves a new position in Shoko, at least 5 seconds away from the last one. Saving the same position again starts nothing, apart from the first save after a restart of Shoko. A paired user's is copied only when they pause or stop again.

A dry run lists what it would copy for the owner. A run for single items, such as a quick action, leaves positions alone. The positions a run copies count towards its "Max writes per run". A copy without a run is one write for each pause, stop or save, and these are not counted together. With 0 there none is copied, with or without a run. So if you want to look first, set it to 0, turn on "Sync resume positions" and do a dry run.

With the setting on, the first run can take a while. Each position written to Plex takes at least a second, because the plugin reads the item back to check that Plex saved it.

What is copied:

- Items in the libraries you selected that neither side counts as watched and that have no play in Plex's history. For a paired user, their own Shoko user and their own history count.
- Positions of 60 seconds or more, and below Plex's played threshold. Two positions less than 5 seconds apart count as the same.
- Items with exactly one Shoko file that no other Plex item uses. If Plex shows a file as two episodes, for example, both are left out: each has its own position in Plex, and Shoko has only one for the file. A file that Plex shows as one episode is copied, also when AniDB counts it as several.
- A position that a player saved in Shoko with a duration of its own is left alone, because it belongs to another timeline.
- To Plex, only a position before the first credits marker, because Plex can count an item as played from there on.

Nothing is written for a film of a movie library that is [not confirmed](#a-movie-library-you-ticked-in-rc8-or-older), or to a Plex item while it is being played. Copying a position does not mark anything watched, change a watch date or send anything to AniDB.

### Paired users

If you paired [other Plex users](#other-plex-users), their positions are copied too, each to their own Shoko user:

- Only from Plex to Shoko, and only through the Plex webhook. Full runs don't copy them, because the owner's token doesn't show their positions. If a webhook gets lost, that position is not copied.
- The position replaces the one in Shoko, also when it is an earlier one, because people go back.
- It is dropped when something other than this plugin saved Shoko's data for that file and user less than 2 minutes before the webhook arrived, or after it.

This has not been tried on a live server yet: that the webhook for a paired user carries that person's position and account id is not confirmed.

### When both sides have a position

This is about the Plex owner. The plugin remembers the position it last saw on each side, for the Plex server and the Shoko user in its settings, and the side that changed since then is copied to the other. If you reset one side to the start and the other hasn't changed since, nothing is copied and the other side keeps its position. When both changed, the rule below decides, and a reset that wins copies nothing.

When both changed, or on a first look that finds two different positions, the newer one is copied if it is certain which one that is:

- Plex wins if you last played the item there at least 2 minutes after Shoko last saved its data for the file and, if the plugin saw the position in Shoko change, at least 2 minutes after that too.
- Shoko wins only if the plugin saw its position change. That change, and Shoko's last save for the file, must both be at least 2 minutes after you last played the item in Plex.

The plugin sees a change when a player saves a position in Shoko that differs from an earlier save. It knows only the saves since Shoko started, and only those made while the setting is on, so the first save of a file does not count. Shoko's own time is not enough, because a new subtitle or audio choice moves it too.

In every other case it is a conflict, `position_conflict`, and neither side is changed. Play the item again in either place and that position is copied.

Because the plugin only compares what it sees each time it looks, an older position can come back in rare cases: when a side moves by less than 5 seconds from the remembered position, or when it moves and is reset between two looks. A conflict that could not be stored can end the same way.

The times come from two machines. If the clocks of Plex and Shoko differ by more than 2 minutes, the wrong side can count as newer when both changed, so keep both clocks right.

### Where you see them

Copies made without a run are in no report. The "Resume positions" panel on the Status page shows them:

- The owner's last 10 copies and conflicts, with or without a run, and the number of open conflicts.
- Under "Paired users", the last 10 copies for paired users, also those that failed. This list is kept in memory only and is empty after a restart of Shoko.
- A warning when you have paired users but no webhook token, because their positions then don't arrive.

A conflict stops counting once an apply run over your whole library finds that the item has been watched or played, no longer pairs one Plex item with one Shoko file, has a position with a duration of its own in Shoko, or is gone from the selected libraries.

In the reports of full runs the owner's positions have the rule `R5`. Two reasons stand for rows of their own:

- `position_conflict`: the two positions differ and neither is certainly newer. It stays until you play the item again. The detail shows both positions.
- `positions_unreadable`: Shoko's positions could not be read, so the run copied none. The detail shows the error.

Other rows are copies. The detail shows both positions. A copy that was only planned has the status `dry_run`, and one over "Max writes per run" has `capped`. When a copy was skipped or failed, the detail starts with the reason or the error:

- `position_playing`: the item was being played in Plex.
- `position_in_credits`: the position is at or past the first credits marker, or Plex's answer didn't say where that marker starts. It is not copied to Plex.
- `position_changed`: one side moved between planning and writing.
- `position_not_saved`: Plex accepted the write but still showed the old position. After two writes in a row that Plex didn't save, the run writes no more positions to Plex.
- `position_plex_unknown`: Plex didn't say what was playing, or stopped answering. A single failed read shows its error instead.

The next full apply run tries these copies again, and so does the next pause or stop of the item in Plex. A save in Shoko does so only with a new position, at least 5 seconds away from the last one. A `position_in_credits` row comes back in every full apply run until you play the item on or finish it.

## Other Plex users

Other people who watch on your Plex server can have their plays saved in Shoko, each for their own Shoko user. You pair a Plex account with a Shoko user on the plugin's Users page. Without pairs, only the Plex owner is synced.

Syncing paired users has not been tried on a live Plex and Shoko server yet. The open checks are listed in [the specification](specs/multi-user-mapping.md#to-check-on-a-live-server).

1. Make sure the person has a Shoko user of their own.
2. Open Users in the sidebar, or follow "Pair users" on the Status page. The table is there once Plex is linked and a server is chosen; before that the page says what to do first.
3. If you want to look before anything is written, first turn off what starts apply runs by itself: polling, "Run when Shoko marks a file watched", and the webhook in Plex or Tautulli. Then restart Shoko: the polling change only applies after a restart, and re-checks that are already waiting can still start an apply run until then. Otherwise an apply run can start before your dry run. With "Sync resume positions" on, a pause or stop is copied without a run as soon as the pair is saved, so turn that off too. That only holds these positions back: no dry run lists a paired user's position. For your own positions, see how to look first in [Resume positions](#resume-positions).
4. Choose a Shoko user for each Plex account you want to sync and press "Save users". "not synced" removes a pair.
5. Do a dry run and read the rows with the person's name in the User column. The name has the account id with it, for example `sam (id 20)`, when two paired accounts share it or it is "owner". The first apply run after pairing also writes the person's past plays, not only new ones.

What is synced for a paired user:

- Plex to Shoko only. Nothing is written to Plex for them and nothing is sent to AniDB.
- Plays, and with [Sync resume positions](#resume-positions) on also the position where they pause or stop. The points below are about plays.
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

To save a person's play soon after they watched, use a webhook or Tautulli; see [Triggers and API](#triggers-and-api).

Limits you may run into:

- When Plex is slow, the re-check of a paired user's play can wait a few minutes behind the owner's (see [Webhook timing](#webhook-timing)).
- If two files in Shoko have the same AniDB file id and one of them is watched, a play of the other is skipped and gets no row in the report. This also applies to the owner.
- If a paired person marks an episode as unwatched in Shoko, Shoko keeps its play count. The plugin still sees the file as watched, now without a date, so a later Plex play of the same file writes nothing and gets no row in the report. A later play of another file of the episode is not written either; it gets a `no_playback` row.
- If a paired person watches another file of the same episode in Shoko during a run, after the run has read that person's watches, an older Plex play can replace the date Shoko shows for the episode. The dates of the files stay right.
- Don't make a paired Shoko user Shoko's AniDB user later. The plugin then leaves the pair out, but Shoko's own MyList sync can send the watches stored for that person to AniDB. It can also clear them in Shoko where the MyList has the file as unwatched, because Shoko's setting for reading unwatched states is on by default.

If you go back to `0.1.0-rc.7`, paired users are no longer synced. That version does not take their ledger rows for the owner's, and the watches already saved stay in Shoko. It drops the pairs when it saves the libraries, the path map or the re-watch rule, so check the Users page after you upgrade again.

## Running alongside Shoko Relay

[Shoko Relay](https://github.com/natyusha/ShokoRelay) is another Shoko plugin. It gives Plex its metadata from Shoko and has a watched sync of its own. This section is based on the source code of both (Relay 1.1.0); the two have not been tested together.

You don't need Relay for this plugin. This one works with TV and movie libraries that use any Plex agent, because it finds the Shoko file by its path.

Relay libraries are the exception: this plugin can't sync them. Relay has Plex scan a folder of links named `!ShokoRelayVFS`, and Shoko doesn't know the files by those paths. If you select such a library, its episodes are reported as `no_shoko_match` (films as `film_not_in_shoko`) and nothing is written for them. A path map entry doesn't help, because the file names differ too.

If you use both, give each plugin its own libraries:

- In this plugin, select only the libraries that don't use Relay.
- Let Relay sync its own libraries. Its sync leaves other libraries alone unless you fill in its "Temporary Library Filter", so don't enter a library there that this plugin syncs.

Watches then meet in Shoko. A play that this plugin saves can reach a Relay library with Relay's sync from Shoko to Plex, which you start by hand. A play in a Relay library is saved to Shoko by Relay, and this plugin marks the episode played in your other library once the AniDB MyList has it as watched. That last step is for the Plex owner only, and only for an episode never played there.

If you turn on [Sync resume positions](#resume-positions), Relay's "Include Progress" should not cover the same library, so that only one plugin copies its positions.

Two things to know when both save watches for the same Shoko user:

- This plugin never replaces a watch date that a file already has in Shoko. Relay can: with its "Ignore Rewatches" setting off, its webhook saves the date of a new play over the old one. Turn that setting on to keep the first date.
- Both can use a Plex webhook at the same time. Plex accepts several webhook addresses, and each plugin has its own.

## Settings

Most settings are on the plugin's entry in Shoko's settings page. Shoko's Web UI can't draw lists or choices there, so four settings live on the plugin's own pages instead: the Plex libraries, the path map, the re-watch rule and the user pairs. The libraries are chosen with "Choose libraries" on the Status page, the path map and the re-watch rule are edited in the Rules panel on the Status page (press "Save rules"), and the user pairs on the Users page (Users in the sidebar, or "Pair users" on the Status page). On the first start after an upgrade from `0.1.0-rc.3`, the libraries, path map and re-watch rule you had are copied across and a backup of those three settings (and nothing else, so no token) is kept as `plex-reconciler.legacy-rules.json` next to the plugin's configuration. Shoko keeps each plugin's configuration files in `configuration/<plugin id>/` under its data directory, so for this plugin that is `configuration/d043353b-3a04-449b-9dd8-71d7c039987b/`.

| Setting | Property | Default | What it does |
| --- | --- | --- | --- |
| Plex URL | `PlexUrl` | empty | Base URL of the Plex Media Server, for example `http://plex:32400`. Set by the server picker, or by hand. A URL with a query, a fragment or a user name in it is refused. Unlinking clears it, and so does a new link that stores a different token than the one it replaces. |
| Plex token | `PlexToken` | empty | The `X-Plex-Token`. Set by linking with Plex, or paste one. Masked in the settings page. Unlinking clears it. |
| Plex client identifier | `PlexClientIdentifier` | a new GUID | Sent to plex.tv and the Plex server as `X-Plex-Client-Identifier`. No need to change it. |
| Plex libraries | `PlexSections` | none | Ids of the Plex libraries to scan, each at least 1. Not in Shoko's settings form: set by "Choose libraries" on the Status page, which also records them as confirmed for the current Plex URL (see [Movie libraries](#movie-libraries)). Nothing runs while it is empty. |
| Path map | `PathMap` | none | Not in Shoko's settings form: edited in the Rules panel on the Status page. Pairs of a Plex path prefix and the Shoko prefix it stands for. The longest matching Plex prefix wins, and only on a folder boundary. `\` and `/` count as the same separator, repeated separators as one, and names are compared in the same Unicode form. An entry with an empty prefix on either side is ignored. |
| Re-watch of a newer release | `R2bPolicy` | `Record` | Not in Shoko's settings form: set in the Rules panel on the Status page. `Record`: a re-watch of a different release gets its own watch date (R3). `Ignore`: such re-watches are only listed in the report. Applies to paired users too. |
| User pairs | `UserMappings` | none | Not in Shoko's settings form: set on the Users page. Pairs of a Plex account and the Shoko user its plays are saved for. The Plex owner needs no pair. See [Other Plex users](#other-plex-users). |
| Max writes per run | `MaxWrites` | 500 | Most changes one apply run makes, Plex and Shoko, all users and copied resume positions together. The rest are reported as `capped` and wait for the next run. Resume positions copied without a run don't count here, but 0 stops them too. |
| Poll interval (minutes) | `PollMinutes` | 0 (off) | Minutes between automatic full apply runs. 0 turns polling off. Values above 10080 (7 days) are treated as 7 days. When on, a run also starts once Shoko has finished starting, and waits until then. A change needs a Shoko restart. |
| Run when Shoko marks a file watched | `EnableR1EventTrigger` | off | When the AniDB user in Shoko watches a file (a new watch, not a position saved later), waits until Shoko's AniDB MyList shows it as watched, then queues one full apply run. It checks Shoko's cache after 15 s, 1 min, 5 min, 15 min and 1 h and then gives up with one log line; it never asks AniDB itself. Watches imported from AniDB and the plugin's own writes don't need or cause a wait. What waits is kept in memory, so a restart of Shoko drops it (the next run, such as the poll, picks the watch up). Needs Shoko's MyList setting "SetWatched" (the default): with it off, the MyList never shows the watch and no run starts. |
| Sync resume positions | `SyncResumePositions` | off | Copies the position of a half-watched episode or film between Plex and Shoko, in full runs and soon after a pause, stop or save. For paired users from Plex to Shoko only, through the Plex webhook. See [Resume positions](#resume-positions). |
| Webhook token | `WebhookToken` | random, 32 hex characters | Shared secret for the Plex webhook and `/pxar/trigger`. Empty or only spaces: the webhook is disabled and `/pxar/trigger` accepts only a Shoko admin API key. Masked in the settings page, so you can't read it there. The "Webhook token" panel on the Status page generates a new one and shows it once, with a Copy button and the Tautulli and Plex settings to paste it into. |
| Shoko user id | `ShokoUserId` | empty | The Shoko user the Plex owner syncs with: its watch data is read and written. Empty uses the first admin user. |

The release after `0.1.0-rc.10` no longer has "Snapshot max age (hours)" (`SnapshotMaxAgeHours`). It never had an effect, because Shoko doesn't say when it fetched the MyList. A stored configuration that still has the key loads, Shoko ignores it and drops it the next time the file is saved, and going back to `0.1.0-rc.10` works.

## Rules

The rules are described for the Plex owner. For what differs for paired users, see [Other Plex users](#other-plex-users).

R3 was called R2b before 0.1.0-rc.6, in PXAR and in older ledgers and reports. Those still read correctly.

| Rule | When | What happens |
| --- | --- | --- |
| R1 | The Plex item has never been played (view count 0 and no play in Plex's history) and AniDB has every episode of its file as watched. | The Plex item is marked played. |
| R2 | The Plex item has been played and AniDB has none of the file's episodes as watched. | The watch date is saved on that Shoko file. The date is the earliest play in Plex's history, or Plex's "last viewed" date when there is no history. |
| R3 | The Plex item has been played, AniDB already has the episodes as watched, but not this file. | If the policy is `Record` and Plex has a play later than the latest known watch and later than the file's import, that play's date is saved on the file. Otherwise the item is reported. |
| R4 | The plugin can't tell which file or which date is right. | Reported only. Nothing is written. |
| R5 | Plex and Shoko have different resume positions, and "Sync resume positions" is on. | The newer one is copied, or the item is reported. See [Resume positions](#resume-positions). |

A Plex item that was played and then marked unwatched (view count 0, but with history) is not treated as unplayed: R1 won't mark it again, and its plays still count for R2 and R3.

### Reasons you are likely to see

In the `reason` column of a reported row:

- `no_shoko_match`: no Shoko file has the Plex item's path. Add or fix a path map entry. In a Shoko Relay library this is expected, see [Running alongside Shoko Relay](#running-alongside-shoko-relay).
- `film_not_in_shoko`: no file of a film is at a path Shoko knows. Expected for films that aren't anime; see [Movie libraries](#movie-libraries).
- `library_unavailable`: Plex no longer lists a selected library, so the run left it out. Open "Choose libraries" and save. That also confirms the movie libraries that are ticked, so read [Movie libraries](#movie-libraries) first.
- `library_unsupported`: a selected library is neither a TV nor a movie library, so the run left it out. Untick it under "Choose libraries" and save. That also confirms the movie libraries that are ticked, so read [Movie libraries](#movie-libraries) first.
- `library_without_match`: a movie library has films and Shoko knows none of their paths. If it holds anime, check the path map.
- `library_not_confirmed`: a movie library was ticked in rc.8 or older, or the Plex URL has changed since you saved the libraries. Nothing is written for it yet. See [Movie libraries](#movie-libraries).
- `fallback_match`: the file was only found by its folder name and file name, which could be another show's file of the same name. Add a path map entry so the full path matches.
- `ambiguous_path`: more than one Shoko file fits the path. Fix the path map or remove the duplicate.
- `unrecognised`: Shoko has no AniDB file id for the file and it isn't linked by hand.
- `manual_link`: older reports only. Manually linked files are now planned by episode; see [Manually linked files](#manually-linked-files).
- `no_episodes`: Shoko links the file to no AniDB episode.
- `eid_mismatch`: AniDB and Shoko link the file to different episodes. Nothing is written for the item until they agree.
- `multi_version`: one played Plex item holds several files that are different Shoko files, so the plugin can't tell which one was played.
- `partial_episode`: the file covers several episodes and AniDB has only some of them as watched. A play of such a file is not saved, and is lost for good once a later play of one of its episodes is written.
- `snapshot_incomplete_multi_episode`: the file covers several episodes, but the MyList Shoko returned has rows for only some of them, so whether AniDB has the rest as watched is not known. Nothing is written for the item, and the same goes for any other item that shares one of those episodes. The admin sees it as "Snapshot incomplete" on the Runs page, with a note that the next fresh read of the AniDB list should settle it. See [Known limitation](#known-limitation-the-mylist-cache).
- `not_in_snapshot`: the file is not in the AniDB MyList that Shoko holds.
- `stale_snapshot`: the MyList Shoko returned was empty, so nothing is written from Plex to Shoko for the Plex owner. Get Shoko to sync the MyList, then run again.
- `plex_marked_by_reconciler`: the item has no play in Plex's history and the plugin marked it played itself, so its "last viewed" date is not a real watch.
- `no_date`, `unknown_file_age`, `predates_file`: Plex has no usable date for the watch, Shoko has no import date for the file, or the only date is older than the file's import.
- `ignore_policy`: a re-watch that the "Re-watch of a newer release" setting says to ignore.
- `no_playback`: a re-watch candidate with no play after the latest known watch and the file's import.
- `multiple_prerequisites`: a re-watch that needs several other writes of the same run first. Later plays of the same episodes wait for it in that run. A later run writes it once all of those writes are made; if only some are, it becomes `partial_episode`.
- `deferred_not_played_yet`: a webhook or trigger named the item, but Plex has not recorded a play yet. The plugin checks again after 90 seconds, 2 minutes and 5 minutes (see Webhook timing).
- `recheck_gave_up`: the item was still not played after the last of those re-checks. A later run looks at it again: the poll, if `PollMinutes` is on, otherwise the next manual or triggered run.
- `user_mapping_invalid`: a paired user was left out of the run because the pair's Shoko user no longer exists, is the Plex owner's or is Shoko's AniDB user. The detail says which. Fix the pair on the Users page.
- `user_read_failed`: a paired user was left out of the run because Plex or Shoko failed while that person's plays or watches were read. The detail names the error. The next run tries again.

A row that plans a write has the reason `anidb_episode_watched` (R1), `new_watch` (R2) or `rewatch_new_release` (R3).

In the `status` and `detail` columns:

- `anidb_generic_queued`: for a manually linked file, the file's episodes were queued on AniDB as generic entries, with the watch date. Queued, not confirmed.
- `anidb_nothing_planned`: Shoko's MyList sync planned nothing for this file's episodes, so nothing was queued.
- `anidb_sync_busy`: another MyList sync was running in Shoko. The plugin does not retry a write it already made; Shoko's next MyList sync (with `AddFiles` on) or its Sync MyList action can add the entry.
- `anidb_sync_failed`: Shoko's MyList sync failed for this file's episodes. The Shoko log says why. The plugin does not retry a write it already made; Shoko's next MyList sync (with `AddFiles` on) or its Sync MyList action can add the entry.
- `anidb_not_anidb_user`: the reconciled Shoko user is not the user Shoko syncs with AniDB, so nothing was queued.
- `capped`: the run reached "Max writes per run". The row is written on a later run, or raise the setting.
- `skipped_ledger`: the ledger says this write was already made.
- `failed` with `shoko_changed`: the file changed in Shoko between planning and writing. It is planned again on the next run. Any other detail on a `failed` row is the error from Plex or Shoko, or the name of the error.
- `skipped` with `library_not_confirmed`: the action comes from a film in a movie library that is not confirmed, or it is a later play of the same AniDB episode that waits for the film. See [Movie libraries](#movie-libraries).
- `skipped` with `shoko_already_watched`: Shoko already has a watch date for the file. It is left alone.
- `skipped` with `prerequisite_not_applied`: an earlier play of the same AniDB episode by the same person (or one at exactly the same time, of a file that covers another episode too) is not written yet, because its write failed, was over the limit, or is not part of this run (a webhook or Shoko action covers only some items). If the later play were written first, the earlier one could not be written any more. A full apply run writes them in order. Without polling, that is the next time you press "Apply changes" on the Status page. An earlier play listed as `multiple_prerequisites` takes one more run. If the row keeps coming back, look in the report of a full run for the row of the earlier play: as long as that one fails or is over the limit, the later ones wait. If that row is a first watch with `shoko_already_watched`, Shoko has the watch and AniDB does not: the plays that depend on it, and later plays that share another episode with those, wait until AniDB shows it.
- `skipped` with `shutdown`: Shoko was stopping. Planned again on the next run.
- `skipped` with `plex_server_changed`: the Plex URL or token was changed while the run was marking episodes played, so the rest were not sent. Planned again on the next run.
- `skipped` with `ledger_row_unreadable`: a row of the plugin's ledger can't be read, so the run wrote no watch date of the Plex owner to Shoko. The Status page names the row. See [Safety notes](#safety-notes).
- `skipped` with `pxar_ledger_not_imported`: `pxar-ledger.sqlite` is in the plugin's folder and was not imported, so the run wrote no watch date of the Plex owner to Shoko. See [Moving over from the PXAR container](#moving-over-from-the-pxar-container).
- `applied` with `ledger_write_failed`: the change was made, then the ledger failed and the run stopped. The ledger has no row for this change.

### Manually linked files

A file you linked to its episode by hand in Shoko has no AniDB file id. The plugin plans it by episode, so R1 and R2 apply as for any other file. R3 never applies, because AniDB's generic entry belongs to the episode, not the file, so there is no newer release to compare. If its episodes are already watched through another file, a play of the manually linked file is skipped and gets no row in the report.

After the plugin saves a watch date of the Plex owner on a manually linked file, it asks Shoko to sync that file's episodes to AniDB as generic entries. It does the same when Shoko already has the watch date. It never does this for a paired user. For this to work:

- Shoko's `AddFiles` MyList setting must be on. The plugin doesn't change it.
- The Shoko user in "Shoko user id" must be the AniDB user.

The result is queued, not confirmed: Shoko sends the AniDB calls as jobs, so check the next MyList sync to see them land. The outcome is in the row's `detail`, or only in the log when Shoko already had the watch (the row is then `skipped` with `shoko_already_watched`). It never changes the row's status.

An applied write is not synced again. If the sync was busy or failed, Shoko's next MyList sync (with `AddFiles` on) or its Sync MyList action can add the entry. Only a `shoko_already_watched` file is tried again, at most once per 24 hours (and once more after a restart). Each sync on that path uses one unit of "Max writes per run", so a backlog of them is spread over several runs and the rest show as `capped`. Within the 24 hours the file shows as `shoko_already_watched` with no sync and no unit used, so a sync that changes nothing cannot hold up other writes run after run. If a Shoko update changes the MyList sync types in a way this plugin version does not know, the plugin stops syncing manual links to AniDB (`anidb_sync_failed`, with one warning in Shoko's log that names what changed) until it is updated; watch dates are still written to Shoko. If Shoko's own MyList sync is running, the result is `anidb_sync_busy`: that uses no unit and is tried again on the next run, and after the first busy answer the rest of that run asks Shoko once per file instead of waiting.

## Triggers and API

All routes are on the Shoko server, under `/pxar`. Error responses are JSON `{ "error": "...", "code": "..." }`; `code` is stable for scripts.

### Shared token

`/pxar/webhook/plex` and `/pxar/trigger` take the webhook token as `?token=<token>` or as the `X-Pxar-Token` header. Use the header where you can; it stays out of URL logs. Plex can only send the query form. A request that sends both must have the right token in both, and one that repeats either is refused.

Both routes answer 503 with the code `settings_unavailable` while the plugin's settings can't be loaded. The body does not say why; the Shoko log names the kind of error.

### `POST /pxar/webhook/plex`

For a Plex webhook (Plex Pass). Set the webhook URL in Plex to `<shoko-address>/pxar/webhook/plex?token=<token>`. Plex can't send headers, so the token is in the URL and can appear in Shoko's request log; treat that log as sensitive. Webhooks must also be turned on in the settings of the Plex server itself, or it sends none.

- Needs the token. With an empty "Webhook token" setting the route answers 401 to everything: the webhook is disabled, not open.
- A `media.scrobble` event for a selected library queues a run: an apply run scoped to that one item.
- With "Sync resume positions" on, `media.pause` and `media.stop` for a selected library queue a copy of that item's [resume position](#resume-positions), without a run. If `Account.id` is the account of a paired user, the position in the webhook is copied to their Shoko user. With any other id, or none, the plugin reads the owner's position from Plex 10 seconds later.
- Other events are accepted and ignored.
- The run after a scrobble covers the Plex owner and every paired user. If the webhook's `Account.id` is the Plex account id of a paired user, the plugin checks the item again for that person instead of the owner when Plex has not recorded the play yet (see [Webhook timing](#webhook-timing)). With any other id, or none, it checks again for the owner.
- Answers 202 with `{ "queued": ..., "coalesced": ... }` for a scrobble, `{ "queued": true }` for a pause or stop, or `{ "queued": false, "ignored": true, "reason": "..." }` when nothing is queued. The reasons are:
  - `not_a_scrobble`: an event the plugin does not use. A pause or stop gets it too while "Sync resume positions" is off.
  - `not_configured`: no library is selected yet. For a pause or stop also when the Plex URL or the Plex token is missing.
  - `other_library`: the item is in a library that is not selected.
  - `no_position`: a pause or stop of a paired user without a position that can be read.
- 400 for a body that is not the multipart form Plex sends, 413 for one over 2 MiB, 429 (with `Retry-After`) when the run queue is full or too many positions wait.

### `POST /pxar/trigger`

For Tautulli and scripts. In Tautulli, add a Webhook notification agent with the URL `<shoko-address>/pxar/trigger`, method POST, trigger on Watched, JSON Headers `{"X-Pxar-Token": "<token>"}` and JSON Data `{"rating_key": "{rating_key}", "account_id": "{user_id}"}`. The Status page shows these lines with your address and, right after you generate a token, the token.

Tautulli's Test Notifications button sends the header and data fields of the dialog itself, not the saved ones, so fill the header in there too. A test with empty data queues a full apply run.

`account_id` tells the plugin whose play it was. It matters only if you paired other Plex users. An agent you set up without it keeps working, but then the plugin checks only whether the owner has played the item. A play of another person that Plex records after the trigger can then wait for a later run.

Not yet confirmed on a live server: that Plex's webhook and Tautulli's `{user_id}` use the same account ids as the plugin's Users page, which shows the id of every account except the owner's. If they differ, nothing wrong is written, but the play is not checked again for that person and waits for a later run. A pause or stop of that person then counts as the owner's: the plugin compares the owner's own position, and the person's is not copied.

#### Webhook timing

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

### Run API

Both need a Shoko admin and return JSON.

- `GET /pxar/api/runs`: the stored runs, newest first, with mode, scope, snapshot state, `source` (what started the run: `poll`, `shoko_event`, `plex_webhook`, `trigger_token`, `trigger_api_key`, `web_ui`, `scheduled_action`, `recheck` or `quick_action`; null when not recorded) and counts per status.
- `GET /pxar/api/runs/{id}`: one run and its rows. 404 for an unknown id.

### `GET /pxar/healthz`

Needs no login. Answers 200 while the background worker is alive, fewer than 3 runs in a row have failed, and Shoko has not reported a failed start-up; otherwise 503. The body has `status`, `loop`, `snapshot`, `lastRun`, `failedRuns` and `unhealthy`.

`status` is `waiting` while a run waits for Shoko to finish starting, or retries because Shoko's database is not ready yet (after 15 seconds, then 30 seconds, then every 60 seconds). Waiting is not a failure and does not by itself make healthz unhealthy: `failedRuns` does not change, but a failure streak from before the wait still counts, so healthz answers 503 if 3 runs had already failed.

### Plex link API

The admin pages use their own form routes. For scripts there are JSON routes under `/pxar/auth/plex`, all for a Shoko admin and all refused with 403 `cross_origin` when another site started the request. A failed call to plex.tv answers 502 `plex_unavailable`, and a token that can't be saved or removed answers 500 `settings_not_saved` and changes nothing:

- `POST /pxar/auth/plex/start`: starts a sign-in request and returns `{ "pinId", "code", "authUrl" }`.
- `POST /pxar/auth/plex/poll?pinId=<id>`: asks plex.tv whether the request was approved and, if so, stores the token. `{ "linked": true }` or `{ "linked": false }`; 410 `pin_expired` when the request ran out of time; 409 `unknown_pin` for any other id.
- `GET /pxar/auth/plex/poll?pinId=<id>`: the same answers from what the server already knows. It asks plex.tv nothing and stores nothing, so only the POST completes a link.
- `GET /pxar/auth/plex/resources`: the servers the linked account owns. 409 `not_linked` when no token is stored.
- `POST /pxar/auth/plex/unlink`: removes the stored token and the saved server address, then asks plex.tv to sign the token out. The removal comes first and does not depend on plex.tv. Answers `{ "linked": false, "signedOut": true }` when plex.tv accepted the request or already refuses the token. `signedOut` is false when no token was stored, or when plex.tv could not be reached or answered with an error; in the second case the token may still work, so remove the "Shoko Plex Reconciler" device by hand under authorised devices in your Plex account. Library choices and user pairs are kept. The same request is sent for a token you typed in by hand, so the browser or app it was copied from may have to sign in to Plex again. Only an unlink asks for the sign-out: a token that a new link replaces is not signed out.

Unlinking from the Status page ("Unlink Plex…", then "Remove the token") does the same, and the Status page then says whether the token was signed out at plex.tv.

## Where things live

Everything the plugin stores is in its own folder under Shoko's data directory:

``` text
<Shoko data directory>/plugins/d043353b-3a04-449b-9dd8-71d7c039987b/
├── ledger.sqlite
├── pxar-ledger.sqlite      (only while a PXAR ledger waits to be imported)
├── pxar-ledger.sqlite.imported   (what it is renamed to after the import)
└── reports/
    ├── <run id>.csv
    ├── <run id>.json
    └── <run id>.html
```

- `reports/` gets three files per run: the rows as CSV, a small JSON file describing the run (it also records `mylist_rows` and `mylist_ids`, how many MyList rows and distinct MyList ids the run read, and the Run page shows them as "MyList read"), and a static HTML copy of the rows. Run ids look like `20261207T180411Z-ab12cd`. Only the newest 200 runs are kept. Other files you put in the folder are left alone.
- The CSV columns are `rule`, `kind`, `status`, `rating_key`, `file_id`, `fid`, `eids`, `when`, `reason`, `detail`, `aid`, `release_group`, `anidb_state`, `anidb_viewdate`, `title`, `path`, `user`. `user` is the Plex account name of a paired user and empty for the Plex owner. The account id is added when another paired account has the same name or the account is called "owner", for example `sam (id 20)`, and an account without a name is `Plex account <id>`. `anidb_state` and `anidb_viewdate` are empty for a paired user. Cells that a spreadsheet would run as a formula are prefixed with an apostrophe.
- `ledger.sqlite` records every write the plugin made or tried: one row per applied or failed write, with the state before and after. A write that fails the same way again is counted on its existing row. Planned, skipped and reported items are only in the reports. With "Sync resume positions" on, the same file also holds one row per item with the last position seen on each side and the last copy or conflict. Copied positions are not in the list of writes, and nothing is stored for the positions of paired users.

## Safety notes

- A dry run changes nothing on Plex or Shoko and adds no ledger row. It does write a report.
- An apply run makes at most "Max writes per run" changes. Failed writes count against the limit too, so a run stays bounded while Plex or Shoko is down. The one exception is a file that fails the last check before writing (`shoko_changed`): nothing was sent, so it doesn't count.
- Before each Shoko write the plugin reads the file again. If its AniDB file, its episodes or its path changed since planning, or it is now linked by hand, the write is dropped. If Shoko already has a watch date for it, the write is skipped.
- The ledger is what stops a write from being repeated, and what stops a date the plugin itself put on Plex from coming back as a watch. An item the plugin marked played, or may have, is remembered even when the Plex call failed or timed out.
- If the ledger file can't be opened (corrupt, locked, read-only or inaccessible), no run starts: nothing is read from Plex, nothing is written and no report is made. The plugin never recreates or replaces the file. Shoko still starts, and runs work again once the file can be opened.
- If one of the ledger's applied watch rows can't be read (a hand-edited or carried-over ledger), runs still start but write no watch date of the Plex owner to Shoko: without that row the plugin can't tell a re-watch of a newer release from a first watch. Those rows are listed as `skipped` with `ledger_row_unreadable`, the run counts as failed, and the Status page names the row id. Marking Plex items played (R1) goes on, and so do paired users. Repair or delete the row in `ledger.sqlite` to resume.
- If none of the selected Plex libraries can be read, because Plex no longer lists them or their type is not supported, the run counts as failed with the status `no_library_read`. Open "Choose libraries" on the Status page, select the libraries to sync and save. While at least one library can be read, the run goes on with that one and only lists the others in the report.
- If the plugin's settings can't be loaded, the worker keeps running, reports that on the Status page and tries again on the next request. Until they load, the webhook and `/pxar/trigger` answer 503.
- If the Plex URL or token is changed while a run is reading, the run stops and counts as failed: nothing is written and there is no report, because its data could come from two servers. This goes for a dry run too. The next run uses the new settings.
- Runs never overlap. Requests wait in a bounded queue and run one at a time.
- Webhooks, the poll timer and the Shoko event trigger start apply runs. Leave them off until a dry run looks right.
- "Sync resume positions" copies positions without a run too, as soon as it is on. See [Resume positions](#resume-positions) for how to look first.

## Known limitation: the MyList cache

Shoko's MyList cache keeps one row per MyList id, so a file that covers several episodes loses a row in cached reads. About once a day, when the cache has expired, the first read refetches from AniDB and returns every row. The counts of that run, and some of its rows, therefore differ from the runs before and after it: `mylist_rows` is higher than `mylist_ids` on the run that refetched, and equal on the others (rows that carry no MyList id are left out of the id count, so the two can differ for those).

The plugin used to take a cached read at face value, which gave false `eid_mismatch` rows and could plan a wrong R2 write for an episode whose only watched row was dropped. It now notices a multi-episode file that has more episodes in Shoko than in the MyList, reports `snapshot_incomplete_multi_episode` for the affected items and writes nothing for them. The report names the file; the next refetch gives the real answer.

Two cases can't be seen from cached data and stay possible: a MyList-only file that Shoko no longer has, and a file that AniDB links to more episodes than Shoko does. For those a dropped row looks like an episode AniDB never had.

## Upgrading

### Moving over from the PXAR container

Bring PXAR's ledger across before the first Apply. Otherwise every Plex item PXAR marked played itself (R1) looks like a real Plex watch. Its only date is PXAR's own scrobble time, and the plugin would send that date to AniDB as an R2 watch.

1. Stop the PXAR container, so its ledger isn't being written.
2. Copy its `ledger.sqlite` into the plugin's folder (see "Where things live") as `pxar-ledger.sqlite`. Make sure Shoko can read it. If a `ledger.sqlite-wal` or `ledger.sqlite-journal` file sits beside the original, the copy may miss recent rows; make it with `sqlite3 ledger.sqlite ".backup pxar-ledger.sqlite"` instead. Skip this if you already copied PXAR's file in as the plugin's own `ledger.sqlite`: its rows are there already.
3. Restart Shoko. While the plugin starts, it imports the file and renames it to `pxar-ledger.sqlite.imported`. The Shoko log says how many marks and watches it took over. If the import fails, the log says why and the file stays where it is for the next start. While it waits there, runs write no watch date of the Plex owner to Shoko (those rows say "Held back: PXAR ledger not imported"); marking Plex items played and syncing paired users go on. Fix the file and restart Shoko, or remove the file to give up the import.
4. Run a dry run. The items PXAR marked played now report `plex_marked_by_reconciler` instead of an R2.

The import takes the Plex items PXAR marked played (R1, including scrobbles that failed or never finished, since Plex may have applied them) and the watches it applied (R2 and R3, which PXAR called R2b). Failed watches and rows that can't be read are left out. Imported rows show on the Ledger page with run ids starting with `pxar:`, and importing the same file again adds nothing. Imported PXAR rows keep the name R2b for the re-watch rule. The Shoko file ids in PXAR's watches are only right when Shoko kept its database across the move, as an in-place upgrade from Shoko 5 to 6 does. If Shoko was set up afresh, remove them before the first Apply with `DELETE FROM actions WHERE run_id LIKE 'pxar:%' AND kind = 'set_file_watched'` on `ledger.sqlite`; the log repeats this whenever watches are imported. If you copied PXAR's file in as the plugin's own `ledger.sqlite` instead, PXAR's rows kept their run ids; they are the watch rows with no attempt count, so remove them with `DELETE FROM actions WHERE kind = 'set_file_watched' AND attempts IS NULL`, which leaves the plugin's own writes alone.

### From a build made before the code audit

From a build made before the code audit of this repository (see `specs/audit-*.md`):

- New defaults apply to fresh installs only. Polling now defaults to off and "Run when Shoko marks a file watched" to off; an existing install keeps the values it has stored.
- An empty "Webhook token" now disables the Plex webhook (it used to switch the check off). Set a token if you use the webhook.
- `/pxar/trigger` with a Shoko API key now needs the key of an admin. The webhook token works as before.
- The plugin no longer follows redirects from Plex, so that the Plex token is never sent to another address. If "Plex URL" redirects (for example an `http://` address behind a proxy that answers 301 to `https://`), runs fail and the Status page says that the Plex URL redirects. Choose the server's final address with "Choose server", or type it into the setting.
- Plex servers shared with the linked account by someone else are no longer offered in the server picker. Only servers the account owns are.
- Report CSV files have two more columns after `anidb_viewdate`, `title` and `path`. A later version added `user` after them. Older reports still open; those cells are empty.
- A stored path map row with an empty prefix, and a poll interval above 7 days, still load. The row is ignored and the interval is treated as 7 days.

## Build and test

You need the .NET SDK named in `global.json` (10.0.100 or a later 10.0 feature band), and Node.js 24 with pnpm 10.33.0 for the repository checks.

``` bash
dotnet build -c Release Shoko.Plugin.PlexReconciler.slnx -warnaserror
dotnet test --solution Shoko.Plugin.PlexReconciler.slnx
```

``` bash
pnpm install --frozen-lockfile
pnpm run check
```

NuGet packages are locked: each project has a `packages.lock.json`, CI restores with `--locked-mode`, and `nuget.config` allows nuget.org only. After you change a package, run `dotnet restore Shoko.Plugin.PlexReconciler.slnx` and commit the updated lock files.

`pnpm run check` runs `oxlint`, `tsc --noEmit`, `vitest run --coverage` and `node scripts/factory-guardrails.mjs`. `pnpm run check:all` runs that and then the .NET build and tests in Release.

The release zip is produced by `dotnet shoko-build` (from `Shoko.BuildTools`, restored with `dotnet tool restore`). The exact command is in `.github/workflows/release.yml`. To get a zip without publishing a release, run the Release workflow by hand with a tag: it uploads the package as a workflow artifact only. The `manifest.json` in the repository root is only a seed. The one that lists the releases is on the `metadata` branch, and the workflow updates it for each release.

## More

- `SPEC.md` is the design document: how the rules, the runner, the HTTP routes and the storage behave.
- `specs/` holds the per-change specifications.
- `docs/factory.md` describes the issue labels and GitHub workflows this repository uses for agent-written changes.
- `AGENTS.md` has the rules for anyone, human or agent, changing this repository.
