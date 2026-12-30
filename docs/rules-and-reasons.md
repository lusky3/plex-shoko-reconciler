# Rules

The rules are described for the Plex owner. For what differs for paired users, see [Other Plex users](other-plex-users.md#other-plex-users).

R3 was called R2b before 0.1.0-rc.6, in PXAR and in older ledgers and reports. Those still read correctly.

| Rule | When | What happens |
| --- | --- | --- |
| R1 | The Plex item has never been played (view count 0 and no play in Plex's history) and AniDB has every episode of its file as watched. | The Plex item is marked played. |
| R2 | The Plex item has been played and AniDB has none of the file's episodes as watched. | The watch date is saved on that Shoko file. The date is the earliest play in Plex's history, or Plex's "last viewed" date when there is no history. |
| R3 | The Plex item has been played, AniDB already has the episodes as watched, but not this file. | If the policy is `Record` and Plex has a play later than the latest known watch and later than the file's import, that play's date is saved on the file. Otherwise the item is reported. |
| R4 | The plugin can't tell which file or which date is right. | Reported only. Nothing is written. |
| R5 | Plex and Shoko have different resume positions, and "Sync resume positions" is on. | The newer one is copied, or the item is reported. See [Resume positions](resume-positions.md#resume-positions). |

A Plex item that was played and then marked unwatched (view count 0, but with history) is not treated as unplayed: R1 won't mark it again, and its plays still count for R2 and R3.

## Reasons you are likely to see

In the `reason` column of a reported row:

- `no_shoko_match`: no Shoko file has the Plex item's path. Add or fix a path map entry. In a Shoko Relay library this is expected, see [Running alongside Shoko Relay](shoko-relay.md#running-alongside-shoko-relay).
- `film_not_in_shoko`: no file of a film is at a path Shoko knows. Expected for films that aren't anime; see [Movie libraries](movie-libraries.md#movie-libraries).
- `library_unavailable`: Plex no longer lists a selected library, so the run left it out. Open "Choose libraries" and save. That also confirms the movie libraries that are ticked, so read [Movie libraries](movie-libraries.md#movie-libraries) first.
- `library_unsupported`: a selected library is neither a TV nor a movie library, so the run left it out. Untick it under "Choose libraries" and save. That also confirms the movie libraries that are ticked, so read [Movie libraries](movie-libraries.md#movie-libraries) first.
- `library_without_match`: a movie library has films and Shoko knows none of their paths. If it holds anime, check the path map.
- `library_not_confirmed`: a movie library was ticked in rc.8 or older, or the Plex URL has changed since you saved the libraries. Nothing is written for it yet. See [Movie libraries](movie-libraries.md#movie-libraries).
- `fallback_match`: the file was only found by its folder name and file name, which could be another show's file of the same name. Add a path map entry so the full path matches.
- `ambiguous_path`: more than one Shoko file fits the path. Fix the path map or remove the duplicate.
- `unrecognised`: Shoko has no AniDB file id for the file and it isn't linked by hand.
- `manual_link`: older reports only. Manually linked files are now planned by episode; see [Manually linked files](#manually-linked-files).
- `no_episodes`: Shoko links the file to no AniDB episode.
- `eid_mismatch`: AniDB and Shoko link the file to different episodes. Nothing is written for the item until they agree.
- `multi_version`: one played Plex item holds several files that are different Shoko files, so the plugin can't tell which one was played.
- `partial_episode`: the file covers several episodes and AniDB has only some of them as watched. A play of such a file is not saved, and is lost for good once a later play of one of its episodes is written.
- `snapshot_incomplete_multi_episode`: the file covers several episodes, but the MyList Shoko returned has rows for only some of them, so whether AniDB has the rest as watched is not known. Nothing is written for the item, and the same goes for any other item that shares one of those episodes. The admin sees it as "Snapshot incomplete" on the Runs page, with a note that the next fresh read of the AniDB list should settle it. See [Known limitation](files-and-safety.md#known-limitation-the-mylist-cache).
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
- `skipped` with `library_not_confirmed`: the action comes from a film in a movie library that is not confirmed, or it is a later play of the same AniDB episode that waits for the film. See [Movie libraries](movie-libraries.md#movie-libraries).
- `skipped` with `shoko_already_watched`: Shoko already has a watch date for the file. It is left alone.
- `skipped` with `prerequisite_not_applied`: an earlier play of the same AniDB episode by the same person (or one at exactly the same time, of a file that covers another episode too) is not written yet, because its write failed, was over the limit, or is not part of this run (a webhook or Shoko action covers only some items). If the later play were written first, the earlier one could not be written any more. A full apply run writes them in order. Without polling, that is the next time you press "Apply changes" on the Status page. An earlier play listed as `multiple_prerequisites` takes one more run. If the row keeps coming back, look in the report of a full run for the row of the earlier play: as long as that one fails or is over the limit, the later ones wait. If that row is a first watch with `shoko_already_watched`, Shoko has the watch and AniDB does not: the plays that depend on it, and later plays that share another episode with those, wait until AniDB shows it.
- `skipped` with `shutdown`: Shoko was stopping. Planned again on the next run.
- `skipped` with `plex_server_changed`: the Plex URL or token was changed while the run was marking episodes played, so the rest were not sent. Planned again on the next run.
- `skipped` with `ledger_row_unreadable`: a row of the plugin's ledger can't be read, so the run wrote no watch date of the Plex owner to Shoko. The Status page names the row. See [Safety notes](files-and-safety.md#safety-notes).
- `skipped` with `pxar_ledger_not_imported`: `pxar-ledger.sqlite` is in the plugin's folder and was not imported, so the run wrote no watch date of the Plex owner to Shoko. See [Moving over from the PXAR container](moving-from-pxar.md#moving-over-from-the-pxar-container).
- `applied` with `ledger_write_failed`: the change was made, then the ledger failed and the run stopped. The ledger has no row for this change.

## Manually linked files

A file you linked to its episode by hand in Shoko has no AniDB file id. The plugin plans it by episode, so R1 and R2 apply as for any other file. R3 never applies, because AniDB's generic entry belongs to the episode, not the file, so there is no newer release to compare. If its episodes are already watched through another file, a play of the manually linked file is skipped and gets no row in the report.

After the plugin saves a watch date of the Plex owner on a manually linked file, it asks Shoko to sync that file's episodes to AniDB as generic entries. It does the same when Shoko already has the watch date. It never does this for a paired user. For this to work:

- Shoko's `AddFiles` MyList setting must be on. The plugin doesn't change it.
- The Shoko user in "Shoko user id" must be the AniDB user.

The result is queued, not confirmed: Shoko sends the AniDB calls as jobs, so check the next MyList sync to see them land. The outcome is in the row's `detail`, or only in the log when Shoko already had the watch (the row is then `skipped` with `shoko_already_watched`). It never changes the row's status.

An applied write is not synced again. If the sync was busy or failed, Shoko's next MyList sync (with `AddFiles` on) or its Sync MyList action can add the entry. Only a `shoko_already_watched` file is tried again, at most once per 24 hours (and once more after a restart). Each sync on that path uses one unit of "Max writes per run", so a backlog of them is spread over several runs and the rest show as `capped`. Within the 24 hours the file shows as `shoko_already_watched` with no sync and no unit used, so a sync that changes nothing cannot hold up other writes run after run. If a Shoko update changes the MyList sync types in a way this plugin version does not know, the plugin stops syncing manual links to AniDB (`anidb_sync_failed`, with one warning in Shoko's log that names what changed) until it is updated; watch dates are still written to Shoko. If Shoko's own MyList sync is running, the result is `anidb_sync_busy`: that uses no unit and is tried again on the next run, and after the first busy answer the rest of that run asks Shoko once per file instead of waiting.
