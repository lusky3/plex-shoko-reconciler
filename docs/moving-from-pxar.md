# Upgrading

## Moving over from the PXAR container

Bring PXAR's ledger across before the first Apply. Otherwise every Plex item PXAR marked played itself (R1) looks like a real Plex watch. Its only date is PXAR's own scrobble time, and the plugin would send that date to AniDB as an R2 watch.

1. Stop the PXAR container, so its ledger isn't being written.
2. Copy its `ledger.sqlite` into the plugin's folder (see "Where things live") as `pxar-ledger.sqlite`. Make sure Shoko can read it. If a `ledger.sqlite-wal` or `ledger.sqlite-journal` file sits beside the original, the copy may miss recent rows; make it with `sqlite3 ledger.sqlite ".backup pxar-ledger.sqlite"` instead. Skip this if you already copied PXAR's file in as the plugin's own `ledger.sqlite`: its rows are there already.
3. Restart Shoko. While the plugin starts, it imports the file and renames it to `pxar-ledger.sqlite.imported`. The Shoko log says how many marks and watches it took over. If the import fails, the log says why and the file stays where it is for the next start. While it waits there, runs write no watch date of the Plex owner to Shoko (those rows say "Held back: PXAR ledger not imported"); marking Plex items played and syncing paired users go on. Fix the file and restart Shoko, or remove the file to give up the import.
4. Run a dry run. The items PXAR marked played now report `plex_marked_by_reconciler` instead of an R2.

The import takes the Plex items PXAR marked played (R1, including scrobbles that failed or never finished, since Plex may have applied them) and the watches it applied (R2 and R3, which PXAR called R2b). Failed watches and rows that can't be read are left out. Imported rows show on the Ledger page with run ids starting with `pxar:`, and importing the same file again adds nothing. Imported PXAR rows keep the name R2b for the re-watch rule. The Shoko file ids in PXAR's watches are only right when Shoko kept its database across the move, as an in-place upgrade from Shoko 5 to 6 does. If Shoko was set up afresh, remove them before the first Apply with `DELETE FROM actions WHERE run_id LIKE 'pxar:%' AND kind = 'set_file_watched'` on `ledger.sqlite`; the log repeats this whenever watches are imported. If you copied PXAR's file in as the plugin's own `ledger.sqlite` instead, PXAR's rows kept their run ids; they are the watch rows with no attempt count, so remove them with `DELETE FROM actions WHERE kind = 'set_file_watched' AND attempts IS NULL`, which leaves the plugin's own writes alone.

## From a build made before the code audit

From a build made before the code audit of this repository (see `specs/audit-*.md`):

- New defaults apply to fresh installs only. Polling now defaults to off and "Run when Shoko marks a file watched" to off; an existing install keeps the values it has stored.
- An empty "Webhook token" now disables the Plex webhook (it used to switch the check off). Set a token if you use the webhook.
- `/pxar/trigger` with a Shoko API key now needs the key of an admin. The webhook token works as before.
- The plugin no longer follows redirects from Plex, so that the Plex token is never sent to another address. If "Plex URL" redirects (for example an `http://` address behind a proxy that answers 301 to `https://`), runs fail and the Status page says that the Plex URL redirects. Choose the server's final address with "Choose server", or type it into the setting.
- Plex servers shared with the linked account by someone else are no longer offered in the server picker. Only servers the account owns are.
- Report CSV files have two more columns after `anidb_viewdate`, `title` and `path`. A later version added `user` after them. Older reports still open; those cells are empty.
- A stored path map row with an empty prefix, and a poll interval above 7 days, still load. The row is ignored and the interval is treated as 7 days.
