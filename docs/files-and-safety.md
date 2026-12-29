# Where things live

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

# Safety notes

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
- "Sync resume positions" copies positions without a run too, as soon as it is on. See [Resume positions](resume-positions.md#resume-positions) for how to look first.

# Known limitation: the MyList cache

Shoko's MyList cache keeps one row per MyList id, so a file that covers several episodes loses a row in cached reads. About once a day, when the cache has expired, the first read refetches from AniDB and returns every row. The counts of that run, and some of its rows, therefore differ from the runs before and after it: `mylist_rows` is higher than `mylist_ids` on the run that refetched, and equal on the others (rows that carry no MyList id are left out of the id count, so the two can differ for those).

The plugin used to take a cached read at face value, which gave false `eid_mismatch` rows and could plan a wrong R2 write for an episode whose only watched row was dropped. It now notices a multi-episode file that has more episodes in Shoko than in the MyList, reports `snapshot_incomplete_multi_episode` for the affected items and writes nothing for them. The report names the file; the next refetch gives the real answer.

Two cases can't be seen from cached data and stay possible: a MyList-only file that Shoko no longer has, and a file that AniDB links to more episodes than Shoko does. For those a dropped row looks like an episode AniDB never had.
