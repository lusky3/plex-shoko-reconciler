# Plex AniDB Reconciler (Shoko plugin)

A Shoko Server 6 plugin that keeps Plex and AniDB watch state in step, in both directions:

- When AniDB has every episode of a file as watched and the Plex item has never been played, the plugin marks the Plex item played (rule R1).
- When Plex shows a play and AniDB has the episode unwatched, the plugin saves the watch date on the exact Shoko file that Plex played (rule R2). A play of a different release of an episode that is already watched gets its own date (rule R3).
- Anything it can't decide safely is listed in the run report and not written (rule R4).

It never marks anything unwatched on Plex, Shoko or AniDB, and it never overwrites a watch date Shoko already has.

The plugin writes to Shoko, not to AniDB directly: it saves the file's watch data for a Shoko user through Shoko's plugin API. Passing that on to the AniDB MyList is Shoko's own job and follows Shoko's AniDB settings.

This is about the owner of the Plex server and one Shoko user. Other people who watch on the server can be synced too, each to their own Shoko user and from Plex to Shoko only. See [Other Plex users](docs/other-plex-users.md#other-plex-users).

"PXAR" is the name of the earlier standalone Python tool (`plex-anidb-reconciler`) that this plugin replaces. It survives as the short name in the plugin's URLs (`/pxar/...`) and in the `X-Pxar-Token` header.

## Prerequisites

- Shoko Server 6. The plugin targets .NET 10 and `Shoko.Abstractions` 6.0.0; Shoko 5 is not supported.
- A Shoko admin account. The plugin page and its API need Shoko's Admin policy. Open the page from Shoko's web UI while signed in: it picks up your Shoko session by itself and keeps its own sign-in until it has been idle for an hour, and for 12 hours at most. Shoko's web UI gives embedded pages no credentials of their own, so opening `/pxar` directly in a browser tab without going through the web UI sends you to the plugin's sign-in page, which signs you in only if it finds the web UI's sign-in in that browser tab (a script or `curl` gets a 401). When the sign-in expires, the next page you open signs in again by itself, and a form you submit after it expired tells you nothing was saved.
- A Plex Media Server that the Shoko host can reach over HTTP or HTTPS, and the Plex account that owns it. Play history is read for the server owner's account and for the accounts you pair with a Shoko user.
- Plex Pass, only if you want Plex webhooks. The [resume positions](docs/resume-positions.md#resume-positions) of paired users need them. Everything else works without them.

## Install

Add the plugin's repository to Shoko, then install from there:

1. In Shoko's Web UI, open Settings > Plugin Management > Repositories and press "Add Repository".
2. Enter a name, for example `Plex AniDB Reconciler`, and this manifest URL:

   ``` text
   https://raw.githubusercontent.com/lusky3/plex-shoko-reconciler/metadata/manifest.json
   ```

3. Open Settings > Plugin Management > Browse, find "Plex AniDB Reconciler" and press "Install". Shoko shows the release notes first; confirm there.
4. When the plugin is listed under Installed with a "Restart required" badge, restart Shoko. Plugins register their services when the server starts.

Shoko shows a release candidate by its number: `v0.1.0-rc.11` is `0.1.0-dev.11` or `0.1.0.11`.

### Updating to a newer release candidate

If you come from rc.8 or older and ticked a movie library there, read [Movie libraries](docs/movie-libraries.md#movie-libraries) when you update.

Install the new version from Browse as above and restart Shoko. All releases so far are release candidates, which Shoko files under its Dev channel. A stable Shoko server doesn't list those under "Check For Updates" and doesn't install them by itself. On Shoko 6.0.1 you can change that for all plugins with the environment variable `SHOKO_PLUGIN_UPDATE_CHANNEL=Dev`.

Update Shoko to 6.0.1 before you go from rc.7 or older to rc.8 or newer. Those candidates were all plain `0.1.0`, and Shoko 6.0.0 takes that for a newer version than `0.1.0.11`: it goes on loading the old one, and Browse lists the new one only under "Show older versions". If you stay on 6.0.0, uninstall the old version first, with "Remove plugin configuration" unticked, then install `0.1.0-dev.11` from "Show older versions". Uninstalling leaves the ledger and the reports in place.

### By hand

Every release on the [GitHub releases page](https://github.com/lusky3/plex-shoko-reconciler/releases) has a zip, with its checksum in `SHA256SUMS.txt`. Unpack it into a folder of its own in Shoko's `plugins` folder and restart Shoko. When you replace an older version, delete that version's folder, but keep `plugins/d043353b-3a04-449b-9dd8-71d7c039987b`: it holds the ledger and the reports (see [Where things live](docs/files-and-safety.md#where-things-live)).

To build the plugin yourself, see [Build and test](#build-and-test).

## First run

Nothing runs on its own after a fresh install. Polling and the Shoko event trigger are off by default, and a run is skipped until a Plex token, a Plex URL and at least one library are set.

1. Open "Plex AniDB Reconciler" in Shoko's Web UI sidebar. It is only offered to admins, and it has five entries: Status, Runs, Reported, Ledger and Users. Start on Status. Users pairs other Plex accounts with Shoko users (see [Other Plex users](docs/other-plex-users.md#other-plex-users)); until Plex is linked and a server is chosen it only says what to do first.
2. Press "Link with Plex". The next page has a link, "Open plex.tv and approve the link", that opens plex.tv in a new tab. Approve there, come back and press "Check link status". The page does not check by itself. If you start another sign-in request, in this tab or another, the older page says it was replaced.
3. Choose a server and press "Use this address". Only servers the linked account owns are offered, because the account token is sent to the server you pick. The address is tested before it is saved. An address marked "not encrypted" uses plain `http`; a remote one has no button, because the token would cross the internet in clear text. If you really want it, type it as the Plex URL in Shoko's settings.
4. Tick the TV and movie libraries that hold anime and save. Libraries of other types are not offered. For movies, see [Movie libraries](docs/movie-libraries.md#movie-libraries). You can come back to the picker with "Choose libraries" on the Status page. It refuses an empty selection, and with no library no run starts.
5. If Plex and Shoko see the same files under different folders (for example Plex `/data/anime` and Shoko `/mnt/anime`), add a path map entry in the Rules panel on the Status page.
6. On the Status page, press "Dry run (changes nothing)". Or run "Preview Plex and AniDB changes" under Settings > Scheduled Actions. A dry run plans everything and writes nothing. The page reloads every 10 seconds while a run is active or waiting, so save Rules changes before you start a run.
7. Read the result on the Runs page. Each row is one Plex item or Shoko file with the rule, the status and the reason. Rows with status `dry_run` are what an apply run would write; rows with status `reported` need your attention and are never written.
8. When the dry run looks right, follow "Apply changes…" on the Status page. It leads to a confirmation page that says what apply does and how many writes the newest full dry run would make; "Apply now" there starts the run. Apply plans again at that moment, so the result can differ from the dry run if something changed in between.
9. Optionally turn on polling, the Shoko event trigger or a webhook (below). All three start apply runs without asking.

## Running a reconcile

Under Settings > Scheduled Actions, Shoko lists two actions for this plugin:

- "Apply Plex and AniDB changes" plans and writes. It asks you to confirm first.
- "Preview Plex and AniDB changes" is a dry run and writes nothing.

Both are manual only: they never run on a timer (automatic runs use the poll interval below) and they show up in the Runs page with the source `scheduled_action`. While one runs, the Status page shows it as the current run, and its result counts in Last run and in the failed-run count `/pxar/healthz` reports, like any other run. If Plex isn't linked, the Plex URL is empty, no library is chosen or the settings can't be read, the run is refused and says why. A scheduled action waits for Shoko to finish starting first. If Shoko's database is still not ready, the run fails with "Shoko is still starting" and is marked failed in the Scheduled Actions list; run it again later. A run that can't read Shoko's files or the MyList for any other reason is marked failed there too, and so is a run in which a write failed, the Plex owner's watch dates were held back because a ledger row can't be read, or none of the selected Plex libraries could be read. The message names the run and says why. A failure to read the data of a paired user does not fail the run: that user is left out (see [Other Plex users](docs/other-plex-users.md#other-plex-users)). A run you cancel is reported to Shoko as cancelled, not as finished. The Status page has the same Dry run and Apply buttons.

## Quick actions

Shoko can list an action on a series, an episode and a file. The plugin adds one to each, named "Sync with Plex" (`SyncSeriesWithPlexAction`, `SyncEpisodeWithPlexAction` and `SyncVideoWithPlexAction`):

- It runs the normal comparison, but only acts on the AniDB episodes of that series, episode or file. A series covers all its episodes, an episode covers itself, and a file covers the episodes it is linked to. It covers the Plex owner and every paired user.
- It is for Shoko admins only and always applies: there is no preview and no confirmation prompt. For a preview, use "Preview Plex and AniDB changes" (see above). There is no action on a group.
- It appears wherever Shoko lists actions for those entities. This has not been confirmed in Shoko's web UI yet; if you don't see it there, please report it.
- Planning covers every Plex item whatever the scope, so a quick action costs about as much as one normal run. Only what is listed and written is narrowed.
- The run is recorded on the Runs page with the source `quick_action`, and a quick action waits its turn behind a run in progress like any other run.
- When it has nothing to change (the episodes are already in sync, or they are not in the chosen Plex libraries), it logs one Information line in Shoko's log that names the kind, the id and the run id. A series, episode or file with no AniDB episode logs one line too and starts no run. A run that wrote nothing but has rows (reported only, capped by `MaxWrites`, or skipped) logs one line with the number of rows per status. A run that ends not cleanly (a failed write, an unreadable ledger row, an unavailable MyList, no selected library that could be read) fails the job in Shoko's queue with the run id in its message; other failures, such as a Plex error while the owner's data is read, surface the underlying error without a run id. When reading a paired user's data fails, that user is left out and the run goes on.

## Movie libraries

Movie libraries are synced like TV libraries, for the Plex owner and for paired users. If you ticked a movie library in rc.8 or older, nothing is written for it until you save the library picker again. Read [Movie libraries](docs/movie-libraries.md) before you update or tick one.

## Safety summary

- A dry run changes nothing on Plex or Shoko. An apply run makes at most "Max writes per run" changes, and the plugin never marks anything unwatched or overwrites a watch date Shoko already has.
- Polling, the Shoko event trigger and webhooks start apply runs without asking. Leave them off until a dry run looks right.
- "Sync resume positions" copies positions without a run too, as soon as it is on.

The full list is in [Files and safety notes](docs/files-and-safety.md#safety-notes).

## More documentation

- [Movie libraries](docs/movie-libraries.md): confirming a movie library, mixed libraries, films with several files.
- [Resume positions](docs/resume-positions.md): copying half-watched positions between Plex and Shoko.
- [Other Plex users](docs/other-plex-users.md): syncing the plays of other people on your Plex server.
- [Running alongside Shoko Relay](docs/shoko-relay.md).
- [Settings](docs/settings.md).
- [Rules and reasons](docs/rules-and-reasons.md): R1 to R5 and the reasons in a report.
- [Triggers and API](docs/triggers-and-api.md): webhooks, Tautulli, the run API and the health check.
- [Files and safety notes](docs/files-and-safety.md): where the plugin stores things, safety notes and the MyList cache limit.
- [Moving over from PXAR](docs/moving-from-pxar.md), and upgrading from a build made before the code audit.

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

## License

[MIT](LICENSE)
