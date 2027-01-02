# Design: `Shoko.Plugin.PlexReconciler`

This document describes how the plugin behaves. It is kept in line with the code; where the two disagree, the code and its tests win and this document needs fixing.

## 1. Purpose and scope

`Shoko.Plugin.PlexReconciler` is a Shoko Server 6 plugin (.NET 10, `Shoko.Abstractions` 6) that reconciles watch state between a Plex Media Server and the AniDB MyList that Shoko manages. It replaces PXAR (`plex-anidb-reconciler`), a standalone Python container, and keeps PXAR's rules and reason strings. Its report format and ledger schema are PXAR's with columns appended. "PXAR" remains the short name in URLs (`/pxar/...`).

What the plugin does:

- Reads Shoko's files and the AniDB MyList in-process through `Shoko.Abstractions`, and reads episodes, films and play history from Plex over HTTP.
- Marks a Plex item played when AniDB has its episodes as watched (R1).
- Saves a watch date on the exact Shoko file when Plex shows a play that AniDB doesn't have (R2, and R3 for a re-watch of a different release).
- Reports anything it can't decide (R4) and writes nothing for it.
- Saves the plays of other Plex accounts for the Shoko users they are paired with, from Plex to Shoko only.
- With "Sync resume positions" on, copies the Plex owner's resume positions between Plex and Shoko (R5), and those of mapped users from Plex to Shoko (section 5.7).
- Links to a Plex account with the plex.tv PIN flow.
- Exposes most settings in Shoko's settings page (the Plex libraries, path map and re-watch rule are edited on the plugin's Status page, the user pairs on its Users page), Apply and Preview as Shoko scheduled actions, "Sync with Plex" as a quick action on a series, an episode and a file (section 5.6), and an admin UI as a page inside Shoko's Web UI. The admin UI starts runs and links or unlinks Plex; it is not read-only.
- Accepts Plex webhooks and a Tautulli-compatible trigger.

Guarantees that hold everywhere:

- Nothing is ever marked unwatched on Plex, Shoko or AniDB.
- A resume position never changes a watched state or a watch date, and is never sent to AniDB.
- A watch date that Shoko already has is never overwritten.
- A dry run never writes to Plex or Shoko.
- Nothing is written to Plex for a mapped user, and nothing is sent to AniDB on their behalf.

Users. The owner is Plex account 1, the account that owns the server, with the Shoko user of `ShokoUserId` (section 4). A mapped user is any other Plex account that an admin has paired with a Shoko user (`UserMappings`, section 4). Only the linked token of the owner is used. Where this document does not name a user, it describes the owner; with no pairs, there is nobody else. See `specs/multi-user-mapping.md`.

### Non-goals

- Shoko 5.x.
- Coupling to `Shoko.Server` internals or to `Shoko.Plugin.LegacyPlex`. The plugin uses `Shoko.Abstractions` only and has its own Plex link flow.
- Writing to AniDB directly. The plugin saves Shoko user data; syncing that to AniDB is Shoko's concern. For manually linked files it also asks Shoko to sync the generic entries of the written file's episodes, and Shoko makes the AniDB calls.

## 2. Repository layout

``` text
.
├── .config/dotnet-tools.json            # shoko-build (Shoko.BuildTools)
├── .github/workflows/                   # ci.yml, release.yml, factory-*.yml
├── global.json
├── manifest.json                        # id matches Plugin.PluginId
├── Shoko.Plugin.PlexReconciler.slnx
├── design/branding/                     # icon.svg and thumbnail.svg for Shoko's plugin list
├── specs/                               # per-change specifications
├── docs/factory.md                      # the agent workflows
└── source/
    ├── Shoko.Plugin.PlexReconciler/
    │   ├── Shoko.Plugin.PlexReconciler.csproj   # net10.0, Shoko.Abstractions, Shoko.BuildTools.Targets, Microsoft.EntityFrameworkCore.Sqlite (compile only)
    │   ├── Plugin.cs                            # entry point, service and route registration
    │   ├── Actions/
    │   │   ├── ActionRuns.cs                    # what every action shares: Validate and RunAsync (not ready, cancelled, not ok)
    │   │   ├── ReconcileScheduledActions.cs     # Apply and Preview as Shoko scheduled actions
    │   │   └── SyncWithPlexActions.cs           # "Sync with Plex" on a series, an episode and a file
    │   ├── Config/
    │   │   ├── PlexReconcilerConfig.cs          # visible settings, validation, IReconcileSettings
    │   │   ├── ReconcileRules.cs                # libraries, path map, re-watch rule and user pairs; migration from rc.3
    │   │   └── UserMapping.cs                   # one pair of a Plex account and a Shoko user
    │   ├── Domain/
    │   │   ├── EquatableArray.cs                # immutable array with value equality
    │   │   ├── MappedUserPlanner.cs             # plans one mapped user with the decision engine
    │   │   ├── Models.cs                        # ShokoVideoEntry, PlexItem, ReconcileAction, SyncUser, Outcome, RunMeta, RunSources, enums and wire values
    │   │   ├── MyListIndex.cs                   # lookups over the MyList snapshot
    │   │   ├── PathMatcher.cs                   # path map and Plex path to Shoko file lookup
    │   │   ├── PlexFileIndex.cs                 # which Plex items use a Shoko path
    │   │   ├── PositionPlanner.cs               # which way a resume position goes
    │   │   ├── Reasons.cs                       # reason and detail strings
    │   │   └── ReconcilePlanner.cs              # WatchState and the pure decision engine
    │   ├── Plex/
    │   │   ├── IPlexClient.cs                   # IPlexClient, PlexSection, PlexSectionTypes, PlexException, PlexFailureKind
    │   │   ├── IPlexOAuthClient.cs              # IPlexOAuthClient and its records
    │   │   ├── IPlexPositions.cs                # the requests resume positions need
    │   │   ├── PlexClient.cs                    # Plex Media Server HTTP client
    │   │   ├── PlexClient.Positions.cs          # PlexClient as IPlexPositions
    │   │   ├── PlexHeaders.cs                   # header value check
    │   │   ├── PlexOAuthClient.cs               # plex.tv PINs, resources and sign-out
    │   │   └── PlexServiceCollectionExtensions.cs  # HttpClient registration
    │   ├── Runtime/
    │   │   ├── LibraryReading.cs                # what a run read from the selected libraries, and its rows
    │   │   ├── MappedUsers.cs                   # reads and plans the mapped users of a run
    │   │   ├── PairedCopies.cs                  # the latest position copies for mapped users, in memory
    │   │   ├── PairedPositions.cs               # saves the positions of mapped users, without a PositionStore
    │   │   ├── PlexListing.cs                   # the items of one read of the libraries, by file, and the settings it was made with
    │   │   ├── PositionCandidates.cs            # which items may have their position copied
    │   │   ├── PositionDecider.cs               # asks PositionPlanner, with the played threshold
    │   │   ├── PositionLookup.cs                # finds the item and file of a position request in the latest listing
    │   │   ├── PositionLoop.cs                  # background loop that copies single positions without a run
    │   │   ├── PositionMemory.cs                # what a run stores for the next decision
    │   │   ├── PositionQueue.cs                 # the position requests that wait for their time
    │   │   ├── PositionRows.cs                  # the R5 report rows
    │   │   ├── PositionSync.cs                  # copies resume positions, in a run or for one request
    │   │   ├── PositionWriter.cs                # re-checks, writes and reads back
    │   │   ├── RecheckCoordinator.cs            # waiting keys per account; queues the due re-checks and records what each run saw
    │   │   ├── RecheckSchedule.cs               # the in-memory re-check queue of the webhook (section 5.6)
    │   │   ├── ReconcileRunner.cs               # one run: read, plan, write under the cap, report
    │   │   ├── ReconcileWorker.cs               # background loop, start-up wait, run recording
    │   │   ├── RunModels.cs                     # RunScope, RunResult, LeftOutUser, TriggerRequest
    │   │   ├── SeenShokoPositions.cs            # when positions in Shoko changed, as far as the plugin saw it
    │   │   ├── ShokoWatchTrigger.cs             # remembers new watches saved in Shoko and queues a run once Shoko's MyList shows them
    │   │   ├── ShokoWatchTriggerLoop.cs         # hosted service that runs the trigger's checks when they are due
    │   │   ├── TriggerQueue.cs                  # bounded queue of run requests, coalescing, closing, EnqueueOutcome
    │   │   └── WorkerStatus.cs                  # the worker's health snapshot
    │   ├── Shoko/
    │   │   ├── IShokoPorts.cs                   # IShokoSnapshotReader, IMyListCache, IShokoUserReader, IShokoWatchWriter, ShokoSnapshot, ShokoException
    │   │   ├── OwnWrites.cs                     # marks the plugin's own saves in Shoko
    │   │   ├── ShokoPositions.cs                # IUserDataService adapter for resume positions
    │   │   ├── ShokoReadiness.cs                # ShokoNotReadyException and the "database not ready" check
    │   │   ├── ShokoSnapshotReader.cs           # IVideoService + IMylistService adapter
    │   │   ├── ShokoTime.cs                     # Shoko DateTime to UTC
    │   │   ├── ShokoUserReader.cs               # Shoko's users, and what one of them has watched
    │   │   ├── ShokoWatchWriter.cs              # IUserDataService adapter
    │   │   └── UserMappingCheck.cs              # why a pair cannot be used
    │   ├── Storage/
    │   │   ├── LedgerStore.cs                   # SQLite ledger
    │   │   ├── PositionStore.cs                 # the positions table in the ledger file
    │   │   ├── LedgerUnavailableException.cs
    │   │   ├── PxarLedgerDropIn.cs              # imports a dropped-in pxar-ledger.sqlite at start
    │   │   ├── PxarLedgerImporter.cs            # reads a PXAR ledger and copies its importable rows
    │   │   ├── PythonJson.cs                    # JSON as Python's json.dumps(sort_keys=True) writes it
    │   │   ├── ReportReader.cs                  # reads reports for the UI and the run API
    │   │   └── ReportWriter.cs                  # CSV, run meta and HTML reports, pruning
    │   └── Web/
    │       ├── LimitedReadStream.cs             # request body size limit
    │       ├── Markup.cs                        # HTML that is already encoded, and the encoder
    │       ├── PlexLinkService.cs               # the pending PIN, the stored link, unlink and sign-out
    │       ├── PlexServerProbe.cs               # checks a server address before it is saved
    │       ├── PositionsPanel.cs                # the Resume positions panel of the Status page
    │       ├── PxarAdminSession.cs              # the PxarAdmin policy: Shoko admin or session cookie
    │       ├── PxarEndpoints.cs                 # JSON routes: link, webhook, trigger, run API, health
    │       ├── PxarHealth.cs                    # the /pxar/healthz verdict
    │       ├── PxarHtmlRenderer.cs              # HTML for the admin pages
    │       ├── PxarLabels.cs                    # words for the wire values the pages show
    │       ├── PxarPageRefusal.cs               # how the page routes answer a caller the policy refused
    │       ├── PxarSessionEndpoints.cs          # /pxar/session: sign-in page, script and cookie
    │       ├── PxarSessions.cs                  # the in-memory admin sessions
    │       ├── PxarStyle.cs                     # the stylesheet of the admin pages
    │       ├── PxarUiEndpoints.cs               # admin page routes
    │       ├── PxarViews.cs                     # the data each page is rendered from
    │       ├── SameOrigin.cs                    # cross-site request check
    │       ├── TokenGuard.cs                    # shared-secret check
    │       └── UsersPage.cs                     # /pxar/users: the page that pairs Plex accounts with Shoko users
    └── Shoko.Plugin.PlexReconciler.Tests/
        ├── Shoko.Plugin.PlexReconciler.Tests.csproj  # net10.0, xunit.v3, Moq, Microsoft.AspNetCore.TestHost, Microsoft.Data.Sqlite
        ├── LedgerStoreTests.cs                  # LedgerStore, and the CapturingLogger other tests use
        ├── ManifestTests.cs                     # manifest.json id equals Plugin.PluginId
        ├── MappedUserPlannerTests.cs            # MappedUserPlanner
        ├── MappedUserRunTests.cs                # whole runs with mapped users
        ├── MovieLibraryRunTests.cs              # whole runs with movie libraries
        ├── MyListIndexTests.cs                  # MyListIndex
        ├── PairedCopiesTests.cs                 # PairedCopies
        ├── PathMatcherTests.cs                  # PathMatcher
        ├── PlexFileIndexTests.cs                # PlexFileIndex
        ├── PlexClientTests.cs                   # PlexClient
        ├── PlexLinkServiceTests.cs              # PlexLinkService
        ├── PlexOAuthClientTests.cs              # PlexOAuthClient
        ├── PlexPositionTests.cs                 # the position requests of PlexClient
        ├── PlexReconcilerConfigTests.cs         # PlexReconcilerConfig
        ├── PluginBrandingTests.cs               # the overview and images Shoko's plugin list reads
        ├── PluginPackagingTests.cs              # server-shipped packages are compile-only references
        ├── PluginRegistrationTests.cs           # the service container, the pages and Setup
        ├── PositionLoopTests.cs                 # positions copied without a run, from the event or webhook to the save
        ├── PositionPlannerTests.cs              # PositionPlanner
        ├── PositionQueueTests.cs                # PositionQueue
        ├── PositionRunTests.cs                  # resume positions in whole runs
        ├── PositionStoreTests.cs                # PositionStore
        ├── PositionsPanelTests.cs               # PositionsPanel
        ├── PxarExpiredSessionTests.cs           # page routes for a caller without a valid session
        ├── PxarLedgerImportTests.cs             # the PXAR ledger import and the drop-in
        ├── PxarPlayTimingTests.cs               # the Status page notice about webhooks that arrive early
        ├── PxarSessionStoreTests.cs             # PxarSessions
        ├── PxarSessionTests.cs                  # /pxar/session and the session cookie
        ├── PxarTestHost.cs                      # in-memory host, test authentication and plex.tv double for route tests
        ├── PxarUiEndpointsTests.cs              # admin page routes
        ├── PxarUiPartsTests.cs                  # Markup, labels, notices, form parsing, the copy script, the server probe
        ├── PythonJsonTests.cs                   # PythonJson
        ├── ReconcilePlannerTests.cs             # ReconcilePlanner, and the builders other tests use
        ├── ReconcileRulesTests.cs               # ReconcileRules, its migration and the backup Setup writes
        ├── RecheckScheduleTests.cs              # RecheckSchedule
        ├── ReconcileRunnerTests.cs              # ReconcileRunner
        ├── ReconcileScheduledActionTests.cs     # the scheduled actions
        ├── ReconcileWorkerTests.cs              # ReconcileWorker
        ├── ReportReaderTests.cs                 # ReportReader
        ├── ReportWriterTests.cs                 # ReportWriter
        ├── RunScopeTests.cs                     # which actions a RunScope lists and executes
        ├── RunnerHarness.cs                     # Plex, Shoko, settings and clock doubles around a real runner
        ├── SameOriginTests.cs                   # SameOrigin
        ├── ScenarioTests.cs                     # PXAR's scenarios over several consecutive runs
        ├── SeenShokoPositionsTests.cs           # SeenShokoPositions
        ├── ShokoAdapterTests.cs                 # ShokoSnapshotReader, ShokoUserReader and ShokoWatchWriter
        ├── ShokoPositionTests.cs                # ShokoPositions
        ├── ShokoReadinessTests.cs               # ShokoReadiness
        ├── ShokoTimeTests.cs                    # ShokoTime
        ├── ShokoWatchTriggerTests.cs            # ShokoWatchTrigger and ShokoWatchTriggerLoop
        ├── SyncWithPlexActionsTests.cs          # the quick actions
        ├── TempDirectory.cs                     # a temporary directory removed on dispose
        ├── TokenGuardTests.cs                   # TokenGuard
        ├── TriggerQueueTests.cs                 # TriggerQueue
        ├── UserMappingCheckTests.cs             # UserMappingCheck
        ├── UsersPageTests.cs                    # the Users page, and what the Status page says about the pairs
        └── WebEndpointsTests.cs                 # JSON routes, and PxarHealth
```

The repository root also holds the TypeScript tooling of the template it was created from (`package.json`, `scripts/factory-guardrails.mjs`, `src/`, `tests/`); see `docs/factory.md`.

## 3. Plugin entry point and wiring

`Plugin` implements `IPlugin<PlexReconcilerConfig>`, `IPluginServiceRegistration` and `IPluginApplicationRegistration`.

- It has a public parameterless constructor and holds no state, because Shoko instantiates it twice (discovery, then load).
- `ID` is `Plugin.PluginId` and must match `id` in `manifest.json`. CI and the release workflow check this.
- `Name` is "Plex AniDB Reconciler".
- `GetPages()` returns five `PluginPage`s, named Status, Runs, Reported, Ledger and Users, so Shoko's sidebar lists each under the plugin. Each has URL `/pxar/session?to=<key>` (`status`, `runs`, `reported`, `ledger`, `users`; the key is checked against that fixed list and never used as a URL), `CanEmbed = true` and `Visibility = PluginPageVisibility.Admin`.

Service registration (`RegisterServices(IServiceCollection, IApplicationPaths)`):

- The data directory is `<applicationPaths.DataPath>/plugins/<PluginId>/` and is created at registration.
- `IReconcileSettings` (`ProviderReconcileSettings`, a singleton) reads the live Shoko-managed configurations through `ConfigurationProvider<PlexReconcilerConfig>` and `ConfigurationProvider<ReconcileRules>`, so a settings change applies to the next run without a restart (the poll interval is the exception, see section 5.6).
- `IPlexClient` is a singleton `PlexClient` over a named `HttpClient` (`PlexReconciler.Plex`) with no client timeout; `PlexClient` applies its own per-request timeouts, 60 seconds for reads and 25 seconds for the scrobble write. One timeout covers a whole exchange, the body included. Its connection details (URL, token, client identifier) are read from the settings on every request. A run therefore checks, while it reads and before each "mark played" call, that the URL and token are still the ones it started with (section 5.4). A base URL with a query, a fragment or user info is refused as an invalid Plex URL, and a token or client identifier with a character outside printable ASCII (0x21 to 0x7E) is refused before any request is sent; whitespace around the value is trimmed first. A blank client identifier is sent as `Shoko.Plugin.PlexReconciler`. Buffered responses are capped at 64 MiB for the Plex server and 4 MiB for plex.tv; a larger body fails as a `PlexException`. So does a body that is not the JSON Plex documents, or that holds text that is not valid Unicode where the client reads it.
- `IPlexOAuthClient` is a typed `HttpClient` for `https://plex.tv/` with a 30 second timeout.
- Neither client follows redirects, so the `X-Plex-Token` header can't be carried to another host. A 3xx answer is a `PlexException` of kind `Redirect`. From the Plex server its message says that the Plex URL redirects and that the final address must be set; the `Location` value is never included.
- `PlexException` carries a `PlexFailureKind` (`TokenRejected` for HTTP 401, `NoAnswer` for a timeout or a connection failure, `Redirect` for a 3xx, `ServerChanged` for a run that stopped because the Plex address or token changed while it was reading (section 5.4), `Other` for the rest) and the HTTP status when there was an answer. The worker keeps the kind of the failure that ended a run (`WorkerStatus.LastPlexFailure`), and the admin pages choose their explanation from it, not from message text.
- Singletons: `LedgerStore` (`ledger.sqlite` in the data directory), `PxarLedgerDropIn` (the data directory, section 5.5), `ReportWriter` (`reports/` in the data directory, keeping 200 runs), `ReportReader`, `ShokoSnapshotReader` (also as `IShokoSnapshotReader` and `IMyListCache`), `ShokoWatchWriter` (also as `IShokoWatchWriter`), `ShokoUserReader` (as `IShokoUserReader`), `ShokoPositions` (also as `IShokoPositions`), `PositionStore`, `SeenShokoPositions`, `PairedCopies`, `PairedPositions`, `PositionLookup`, `PositionSync`, `PositionQueue`, `ReconcileRunner`, `ShokoWatchTrigger`, `ReconcileWorker` and `PositionLoop` (both also registered as hosted services, as is `ShokoWatchTriggerLoop`), `PlexLinkService`, `IPlexServerProbe` (`PlexServerProbe`, which asks a candidate address for its libraries with a 10 second timeout) and `PxarSessions`. `TimeProvider.System` is registered unless a `TimeProvider` already is.
- `AddPxarAdminSessions` also adds the `PxarAdmin` authorization policy and the `PxarPage` authentication scheme (section 8). It adds a scheme of the plugin's own and sets no default scheme.

Route registration (`RegisterServices(IApplicationBuilder, IApplicationPaths)`) maps the JSON routes (`MapPxarEndpoints`) and the admin pages (`MapPxarUiEndpoints`, which also maps the `/pxar/session` routes).

`Setup` does four things in order. It backs up the rule keys of an `0.1.0-rc.3` configuration (section 4), loads the rules once so that their file exists before anything saves the visible configuration, and imports a dropped-in PXAR ledger (section 5.5). A failure in any of these is logged and never thrown. It then always subscribes to `IUserDataService.VideoUserDataSaved`. The handler checks the settings on every event. First it hands a saved position of the owner to section 5.7. Then, when `EnableR1EventTrigger` is on, it hands the save to `ShokoWatchTrigger` (section 5.6), which queues a full apply run with source `shoko_event` only after Shoko's MyList shows the watch. Turning either setting on or off therefore takes effect without a restart. If the settings can't be loaded, the handler queues nothing and does not throw into Shoko's save. A hosted service, `ShokoWatchTriggerLoop`, runs the checks.

## 4. Configuration (`PlexReconcilerConfig`)

Implements `IPluginConfiguration`, `IVisibleConfiguration` and `IConfigurationWithCustomValidation<PlexReconcilerConfig>`, so Shoko renders it in its settings page and calls `Validate` when it saves a configuration and when it loads a stored one.

| Property | Display name | Type | Default | Purpose and bounds |
| --- | --- | --- | --- | --- |
| `PlexUrl` | Plex URL | `string` | `""` | Base URL of the Plex Media Server. Set by the server picker or by hand. |
| `PlexToken` | Plex token | `string` | `""` | The `X-Plex-Token`. Password field; never logged. Set by the link flow or by hand. |
| `PlexClientIdentifier` | Plex client identifier | `string` | new GUID | `X-Plex-Client-Identifier` for plex.tv and the Plex server. Regenerated by the link flow if blank. |
| `MaxWrites` | Max writes per run | `int` | `500` | Write cap of one apply run, resume positions included; 0 or more. 0 also stops the resume positions copied without a run. |
| `PollMinutes` | Poll interval (minutes) | `int` | `0` | 0 turns polling off. A value above 10080 (7 days) is valid and treated as 10080. `[RequiresRestart]`. |
| `EnableR1EventTrigger` | Run when Shoko marks a file watched | `bool` | `false` | See section 3. |
| `SyncResumePositions` | Sync resume positions | `bool` | `false` | Copies resume positions, in full runs and without a run. See section 5.7. |
| `WebhookToken` | Webhook token | `string` | 16 random bytes as hex | Shared secret for the webhook and the trigger. Password field. Empty or only whitespace disables the webhook; see section 7. Generated on the Status page (section 8). |
| `ShokoUserId` | Shoko user id | `int?` | `null` | The owner's Shoko user, whose watch data is read and written. Null: the first admin user by id, else the first user. |

Validation. Because `Validate` also runs when a stored configuration is loaded, it rejects only what was never accepted, so that a configuration saved by an earlier version keeps loading: a negative `PollMinutes` and a negative `MaxWrites`. The same lower bounds are `[Range]` attributes; there are no upper bounds. Values the runtime can work with are accepted and handled there: a poll interval above 7 days is treated as 7 days.

### Reconcile rules (`ReconcileRules`)

Shoko 6's Web UI (2.6.1) can't draw a list or an enum, so four settings are kept outside the settings form in `ReconcileRules`, an `IPluginConfiguration` (with `IConfigurationWithNewFactory` and `IConfigurationWithCustomValidation`) that is not an `IVisibleConfiguration` (Shoko keeps it in a file of its own beside the plugin's other configuration, named by Shoko, and never lists it). `IReconcileSettings.Rules` reads it and `UpdateRules` changes it.

| Property | Type | Default | Purpose and bounds |
| --- | --- | --- | --- |
| `PlexSections` | `List<int>` | `[]` | Plex library ids to scan; each at least 1. Nothing runs while empty. |
| `PathMap` | `List<PathMapEntry>` | `[]` | `(PlexPrefix, ShokoPrefix)` pairs. A null entry or one with a blank prefix is valid and maps nothing. |
| `R2bPolicy` | `Record` or `Ignore` | `Record` | Whether an R3 is written or only reported. Any other value is refused when the rules are loaded or saved. |
| `UserMappings` | `List<UserMapping>` | `[]` | `(PlexAccountId, PlexAccountName, ShokoUserId)` pairs. The name is for display only and is never logged. A stored file without the list loads as an empty one, and a null entry is ignored. |
| `ConfirmedSections` | `List<int>` | `[]` | Ids of the libraries, of any type, saved in the library picker since films are synced. Nothing is written for a selected movie library that is not listed (section 5.4). |
| `ConfirmedServer` | `string` | `""` | The `PlexUrl` the library picker listed those libraries from. `ConfirmedSections` counts only while `PlexUrl` is exactly this text. |

`ConfirmedSections` and `ConfirmedServer` are written only by the library picker. One save stores the ticked ids in `PlexSections` and `ConfirmedSections`, and in `ConfirmedServer` the `PlexUrl` it had read before it asked Plex for the library list. Both start empty, also for a selection taken over from an older version, because that selection was made before films were synced.

A movie library is confirmed when its id is in `ConfirmedSections` and `ConfirmedServer` equals `PlexUrl`, compared exactly (`ReconcileRules.Confirms`). An empty `ConfirmedServer`, or a null value in a file edited by hand, confirms nothing. Library ids belong to one server, so a change of `PlexUrl` in any way (the server picker, Shoko's settings, or an unlink and a new link) ends the confirmation, and nothing has to be cleared. The same server under another address also needs a new save of the library picker. A change back to the saved address makes the confirmation count again. TV libraries need no confirmation.

Validation rejects only what was never accepted: a library id below 1, an `R2bPolicy` that is not a defined value (the message names the allowed ones), and in `UserMappings` an account id below 2, an account that is paired twice or a Shoko user that is paired twice. A path map entry without a prefix is accepted and ignored. Whether the Shoko user of a pair can be used is not checked here, because Shoko's users can change after the rules were saved: the Users page checks it when it saves, and each run checks it again (`UserMappingCheck.ProblemWithShokoUser`). The user must exist, must not be the owner's and must not be Shoko's AniDB user, whose watches Shoko sends on to AniDB.

Migration from `0.1.0-rc.3`, where the first three of these keys sat in the visible configuration's file. Before the first load, `Setup` writes the three keys it finds in that file, and nothing else (no token), to a file beside it with the same name and `.legacy-rules.json` in place of the extension (`plex-reconciler.legacy-rules.json` for a visible file named `plex-reconciler.json`), but only when no rules file exists yet, no backup exists yet, and the old file still has at least one of the three keys. When the rules file is first created, the values are read from the visible file, and any key it no longer has from the backup; anything unreadable gives that value's default, and a library id below 1 is dropped. The backup is never overwritten and is kept after the rules load. The rules are edited on the plugin's pages: the path map and the re-watch rule on the Status page (`POST /pxar/rules`), the libraries in the library picker, the pairs on the Users page.

A fresh configuration starts nothing on its own: polling and the event trigger are off, and a run is skipped until a token, a URL and at least one library are set (section 5.6).

## 5. Reconciliation

### 5.1 Reading Shoko (`ShokoSnapshotReader`)

Files come from `IVideoService.GetAllVideos()`. Each `IVideo` becomes a `ShokoVideoEntry`:

- `VideoId`: `IVideo.LocalID` (`file_id` in reports and the ledger).
- `AniDBFileId` (`fid`): taken from the release's `ReleaseURI` when it is an AniDB file URL (`https://anidb.net/file/<fid>`, or the legacy `animedb.pl?show=file&fid=<fid>` form). With no `ReleaseURI`, a release whose provider name includes `AniDB` and whose `ID` is a positive integer supplies it. Otherwise null. See `specs/shoko6-releaseinfo-audit.md`.
- `EpisodeIds` (`eids`): the AniDB episode ids of the video's cross-references.
- `ManualLink`: `IVideo.IsManuallyLinked`.
- `AbsolutePaths`: the path of every file location. A location whose `Path` throws (its managed folder was deleted) is left out.
- `CreatedAt`: `IVideo.ImportedAt`.
- `AnimeId` and `ReleaseGroup`: for reports only.

The MyList comes from `IMylistService.GetEntriesAsync(MylistFetchMode.Auto)`, which serves Shoko's cache or refetches from AniDB by Shoko's own policy. `MyListIndex` holds:

- every file id in the list, and the episodes AniDB links each to;
- watched file ids and watched episode ids, where watched means `IsViewed` or a `ViewedAt` date;
- the view dates per episode, and which episodes have a watched entry without a date;
- per file: state, latest view date and anime id, for the report columns.

Dates (`ShokoTime`). Shoko hands out `DateTime` values and the plugin works in UTC. A file's import date and the MyList view dates are read as UTC: a value without a kind is taken as UTC and a local one is converted. A file's last-played date (read before a write, section 5.4) is read with `ShokoTime.FromServerLocal`: a UTC value as it is, a local value converted, and a value without a kind as the server's local time; a wall-clock time the server's zone skipped is read with the zone's standard offset and never throws. A watch date is written with `DateTimeKind.Utc`. Why each date is read this way is recorded under "Shoko date kinds" in `specs/audit-g-review-fixes.md`.

If `GetEntriesAsync` throws, or listing Shoko's videos fails, the reader throws `ShokoException` (its message names the exception type only) and the run ends as `snapshot_unavailable`: an empty report is published and nothing is planned. A cancellation and a database that is not ready are not treated this way (section 5.6).

Freshness. Shoko exposes no time at which the MyList was fetched, so the plugin can't measure the age of the cache. A non-empty MyList counts as fresh and an empty one as stale. The setting `SnapshotMaxAgeHours` and `SnapshotFreshness` were removed because they never had an effect; a stored configuration that still has the key loads, since Shoko reads configurations with unknown members ignored (`specs/users-sidebar-and-snapshot-setting.md`). A max age can come back once Shoko exposes a fetch time. A stale snapshot blocks the owner's R2 and R3 (`stale_snapshot`); R1 and the mapped users are not affected.

Mapped users (`ShokoUserReader`). For a mapped user the plugin reads that Shoko user's own watch data instead of the MyList: the record of each file (`GetVideoUserDataForUser`) and the episodes Shoko has as watched (`GetEpisodeUserDataForUser`). A file counts as watched when its record has a last-played date or a play count above 0. Last-played dates are read with `ShokoTime.FromServerLocal`.

### 5.2 Path matching (`PathMatcher`)

1. `\` and `/` are the same separator in Plex paths, Shoko paths and both path map prefixes. All four are compared in Unicode form C, and repeated separators count as one, except a leading `//`.
2. Null path map entries and entries with a blank prefix on either side are skipped. Trailing separators on prefixes are ignored. The longest Plex prefix is tried first; entries of equal length keep their configured order.
3. A prefix matches only on a path-component boundary: the path equals the prefix or starts with the prefix plus a separator. The matched prefix is replaced by the Shoko prefix.
4. Exact lookup of the rewritten path among Shoko's paths (case-sensitive). A hit is a `Match` carrying the Shoko path as Shoko spells it.
5. If there is no exact hit, a fallback lookup by parent folder name plus file name (case-insensitive). A hit is a `Match` with a null path, which the planner reports as `fallback_match` and never writes for.
6. More than one Shoko file for the path is `Ambiguous`; none is `NoMatch`.

### 5.3 Decision engine (`ReconcilePlanner`)

The planner is pure: no I/O, no clock, no logging. Its inputs are the Plex items, the play history per rating key, a `PathMatcher`, the `MyListIndex`, the re-watch policy (`R2bPolicy`), the freshness flag, and two things from the ledger: the rating keys the plugin has marked played, and the file watches it has already applied (the snapshot may not show those yet).

Per Plex item, the first check that applies decides:

1. Any path with no match: R4 `no_shoko_match`. A film (`PlexItem.IsFilm`) with at least one path and no match for any of them is R4 `film_not_in_shoko` instead; a film with only some paths unmatched stays `no_shoko_match`.
2. Any ambiguous path: R4 `ambiguous_path`.
3. Any fallback match: R4 `fallback_match`, one row per file.
4. No file path at all, or any file without a `fid` that is not a manual link: R4 `unrecognised`.
5. (Retired.) Manually linked files are no longer reported here; they are planned by episode like any other file. The `manual_link` reason stays defined and labelled so older reports still read, but the planner doesn't emit it.
6. Any file without episodes: R4 `no_episodes`.
7. Any file whose episodes in the MyList differ from Shoko's: R4 `eid_mismatch`, one row per such file. A file the MyList links to no episode is not a mismatch, and neither is a file the MyList holds only some of (step 8). A manual link is never a mismatch and never snapshot incomplete: its `fid` is ignored. A MyList set that is a superset of Shoko's, or shares only some or none of its episodes, is a mismatch. This blocks everything for the item, R1 included.
8. Any file of the item whose episodes intersect `UncertainEids`: R4 `snapshot_incomplete_multi_episode`, one row per such file. This blocks everything for the item, R1 included. It comes after step 7, so `eid_mismatch` wins when both apply.

Snapshot incomplete. Shoko's MyList cache keeps one row per MyList id, so a file that covers several episodes loses rows in cached reads until the next fetch from AniDB (about daily). A file is snapshot incomplete when it has more than one Shoko episode and the MyList has rows for it (by `fid`) whose episode ids are a non-empty proper subset of the file's Shoko episodes. `UncertainEids` is the union of the Shoko episode ids of every snapshot incomplete file among all Shoko files (not only the ones a Plex item matched), computed once per plan; it is empty when the snapshot has every row, and the plan is then the same as before. An item is affected when any of its files shares an episode with that set, so a file that is complete itself is held back too if another file of one of its episodes is incomplete: a dropped row may be the only watched one. Cases that can't be seen from cached data (a MyList-only file Shoko no longer has, a file AniDB links to more episodes than Shoko) are not detected. Planning never depends on the scope, so scoped runs apply this exactly like full runs.

Then the item is either never played or played.

Never played means `viewCount == 0` and no play in the history. Such an item follows R1:

- every episode of its files is watched (in the snapshot or by an applied write from the ledger): `MARK_PLEX_PLAYED`, reason `anidb_episode_watched`;
- some are watched: R4 `partial_episode`;
- none: no action.

An item with `viewCount == 0` but with history was played and later marked unwatched by the user. It is not R1 material (the plugin would be undoing the user's choice) and its plays still count, so it continues as a played item.

A played item:

- with more than one distinct Shoko file: R4 `multi_version`, one row per file. Several parts that are locations of one Shoko video count as one file, and the item is planned once for it;
- whose file is already watched (in the snapshot, the ledger, or planned earlier in this plan): no action;
- whose `fid` is not in the MyList: R4 `not_in_snapshot` (this check skips manually linked files, which have no `fid` and are judged by episode);
- with none of the file's episodes watched: R2;
- with some but not all watched: R4 `partial_episode`;
- with all watched: R3, except for a manually linked file. A generic AniDB entry belongs to the episode, not the file, so there is no newer release to compare and a manual link never gets R3. When all its episodes are already watched, nothing is planned.

A manually linked file (`ManualLink` is true; its `fid` is ignored) goes through R1 and R2 like a recognised file, judged by its episodes. Its SET action carries `ManualLink = true` and `Fid = null`.

R2:

- The date is the earliest play in the history. R2 deliberately has no file-age check on history plays. The import date is when Shoko imported the file, not when the release appeared, so such a check would lose the real first-watched date during a first run over an existing library. A later watch of a replacement file gets its own date through R3.
- Without history: if the plugin marked this item played itself, R4 `plex_marked_by_reconciler`. Otherwise the date is `lastViewedAt`; a missing one is R4 `no_date`, a file without an import date is R4 `unknown_file_age`, and a date before the import is R4 `predates_file`.
- A stale snapshot: R4 `stale_snapshot`.
- Otherwise `SET_FILE_WATCHED`, reason `new_watch`.

R3, each a report under rule R3 when it stops:

- no import date: `unknown_file_age`;
- policy `Ignore`: `ignore_policy`;
- the candidate plays are those later than the latest known watch of the episodes and later than the file's import. The latest known watch is unknown when any watched entry of an episode has no date (the undated watch guard), and then there are no candidates. No candidates: `no_playback`;
- a stale snapshot: `stale_snapshot`;
- more than one R2 of this plan would have to be written first: `multiple_prerequisites`, with the date of the play. In that run later dates wait for it (section 5.4). A later run plans it as an R3 only once all of those R2s are written;
- otherwise `SET_FILE_WATCHED` with the earliest candidate play, reason `rewatch_new_release`. If exactly one R2 of this plan is what makes the episode count as watched, the action carries that file as `DependsOnFileId`.

Merging. Several Plex items can resolve to one Shoko file. The plan keeps one SET per file, with the earliest date (ties go to the smallest rating key), and records every contributing item in `SourceRatingKeys`. It keeps one R1 per rating key.

Settling R2 conflicts. Two different files of one episode must not both get an R2 in one run, because Plex history can't say which file was played and both would claim the same first-watch date. So planning repeats: after each pass, R2s of different files that share an episode are grouped, the earliest R2 of each group is committed as if written, and everything is planned again with those in the watch state. The other files of the episode then go through the R3 path, where only later plays count. This repeats until a pass finds no conflict. It is not a fixed two passes.

R1 only looks at watches that exist (snapshot and ledger), never at SETs planned in the same run.

Mapped users (`MappedUserPlanner`). Each mapped user is planned with the same engine and other inputs:

- Items: only those the account has a play of in Plex's history. The view count is the number of those plays, and the last-viewed date is left out, because Plex reports both for the owner. So R1 is never planned and an R2 date is always a play from the history.
- Watches: an index built from the Shoko user's data (section 5.1) in place of the MyList. An episode is watched when one of its files is, or when Shoko's episode record says so or holds a last-played date (Shoko can hold a date with a play count of 0); the record still counts after the watched file was replaced or deleted. The latest date of all of them is the cutoff for R3, and a watch without a date blocks R3 as it does for the owner.
- The index holds every Shoko file and links none to an episode, and it counts as fresh, so `not_in_snapshot`, `eid_mismatch`, `snapshot_incomplete_multi_episode` and `stale_snapshot` never appear.
- The ledger's marks and applied SETs are not used. They are the owner's.

The planned actions carry the user (`ReconcileAction.User`; null is the owner).

Two cases are skipped without a row, for the owner and for mapped users alike. When two Shoko videos have the same AniDB file id and one is watched, a play of the other counts as already watched. When every episode of a manually linked file is already watched through another file, a play of the manual link plans nothing.

### 5.4 Running (`ReconcileRunner`)

Runs are serialized by a semaphore. One run:

1. Reads the ledger (marked rating keys, applied SETs). If the ledger can't be opened the run throws `LedgerUnavailableException` before it reads Plex or Shoko: nothing is written and no report is published. Applied SET rows that can't be read are left out of the list and remembered by row id; see "Unreadable ledger rows" below.
2. Reads the Shoko snapshot (5.1). Unavailable: publish an empty report and return.
3. Reads the list of libraries from Plex once (`/library/sections`), then each configured library in turn: episodes of a `show` library (`/library/sections/{id}/all?type=4`) or films of a `movie` library (`type=1`), and the owner account's history (`/status/sessions/history/all`), both paged. See "Libraries" below. The history of each mapped user's account is read after the owner is planned (see "Mapped users" below).
4. Plans (5.3) every user over everything, then keeps the actions the scope lists. Planning never depends on the scope, so a scoped run decides exactly what a full run would.
5. Gives every report action the status `reported`, and executes the rest in this order: the owner's R1, then every R2, then every R3 of the owner, then each mapped user's R2 and R3 in the order of the pairs. Shoko gives an episode the date of the file that was written last, so each user's R3s, the owner's included, are written oldest play first (of equal dates the file with the most episodes first, then in rating-key order). When the write cap cuts R3s off, the ones left are therefore the newest, and a later run plans them again because they are later than the watches already written. An R3 of the same episode with exactly the same date as a written one is not planned again: its play no longer counts as a later one. A newer R3 waits while an older one of its episode is planned and not written; see "Order of the watch dates" below, also for the plays that can still be lost.
6. With `SyncResumePositions` on and no scope, copies the owner's resume positions with what is left of the cap (section 5.7).
7. Publishes the report and returns counts per status.

Libraries (`LibraryReading`). A configured library that Plex no longer lists (`library_unavailable`), or whose type is neither `show` nor `movie` (`library_unsupported`), is not read. The run goes on with the others and logs one warning per library, which names the id and never the title. When no library at all was read, the run still publishes its report with those rows, and sets `RunResult.NoLibraryRead`: the worker then records it as `no_library_read` (section 5.6). When the list of libraries cannot be read, the run fails as for any other Plex error while planning.

A movie library that is not confirmed for the Plex address the run started with (section 4) is read and planned like any other. An apply run writes nothing for its films, for the owner or a mapped user: an action is held back when its rating key, or any of its `SourceRatingKeys`, is such a film. A file that is also in a TV library is therefore held back too, because its date may be the film's. This check comes before the ones for held-back watch dates and prerequisites, so an action of such a film that the ledger does not already have as applied always has the detail `library_not_confirmed`.

A later watch date of the same episode waits as well (`UnconfirmedHold`), by the rule in "Order of the watch dates" below. A SET that waits for such a film, directly or through another SET that does, has the detail `library_not_confirmed` too, also when the film is outside the run's scope, because confirming the library is what lets it go on.

A dry run holds nothing back for this reason and lists the actions as it would for a confirmed library. This is not logged, because it would repeat on every poll.

An id that is in the settings twice is read and noted once.

After planning, a movie library that has films with a path, none of which Shoko knows, is noted as `library_without_match`. Films that Plex lists without a path do not count.

Each note (`library_unavailable`, `library_unsupported`, `library_not_confirmed`, `library_without_match`) is one report row: rule R4, kind report, status `reported`, the library's title when Plex lists it in `title`, and `id <n>` in `detail`. A run with `Eids` in its scope, which is what a quick action queues, leaves these rows out: it covers a few episodes, and a row about something else would hide that it had nothing to change. Its actions are still held back.

Mapped users (`MappedUsers`). After the owner is read and planned, the run lists Shoko's users once and takes the pairs in their order. For each one it checks the Shoko user (section 4), reads the account's history in every library the run read (`accountID=<id>`) and the Shoko user's watches, and plans. A history row that names another account, or no readable account id, fails that read, so nobody's plays are saved for somebody else. A pair that fails the check is left out with reason `user_mapping_invalid`, and one whose data cannot be read with `user_read_failed`; when Shoko's users cannot be listed, every pair is left out with `user_read_failed`. Each user left out gets one warning in the log, which names the account id and never the name, and one R4 row that is listed whatever the scope is. The others still run, and the run can still end `ok`. A failure to read the owner's data fails the run, and an unavailable snapshot ends it before any mapped user is read.

The Plex client reads its address and token from the settings on every request. A change while a run is reading could therefore mix the items of one server with a history of another. So after the list of libraries, after each library's reads for the owner, and once more after all planning reads (the mapped users' included), the run compares the address and token in the settings with the ones it started with. When either differs, or the settings cannot be read, the run ends before any write with a `PlexException`: "The Plex address or token changed while the run was reading. Nothing was written; the next run uses the new settings." It is recorded like any other Plex failure while planning: a failed run with no report and no ledger row, and a re-check uses one attempt. A dry run ends the same way. A change after the reads does not end the run: the plan comes from one server, the watch dates still go to Shoko, and only R1 marks are held back (`plex_server_changed`, below).

Scope (`RunScope`). Rating keys limit which actions are listed and executed; a merged SET is in scope when any of its source items is. `Eids`, a set of AniDB episode ids, does the same by episode: an action is listed when any of its episodes is in the set, and a report row planned with no episode ids is not listed. Two kinds of row are outside the scope, as they have neither a rating key nor episode ids: that of a mapped user who was left out of the run, which is always listed, and the library rows above, which are listed unless the scope has `Eids`. A scope with no `Eids` behaves as before, and an empty set lists nothing. Rules and a file id limit execution only. A run with `Eids` is not a full run. `RunScope` also carries `RecheckAttempts` and `PendingRechecks`, and for mapped users `PlexAccountId` and `UserPendingRechecks`, for the re-check (section 5.6). None of these changes what is listed or executed.

Order of the watch dates (`WatchDateOrder`). A SET is not written while an earlier SET, by date, is planned and not written, when both are for the same user (the owner or that Shoko user) and have an AniDB episode in common. Written first, the later date would become the last known watch of the episode, and the planner counts only plays after that (R3), so the earlier play would be lost for good. A report `multiple_prerequisites` counts as such an earlier SET, because a later run can plan it; it stays a report and is not executed. No other report counts. The earlier SET is looked for in everything the run planned for the user, before its scope leaves anything out, so the rule also holds for a run for one rating key, a quick action, or a run limited to a rule or a file.

- The earlier SET counts as written when it was applied in this run, when the ledger has it as applied, or in a dry run when it is listed as `dry_run`.
- One that ended as `shoko_already_watched` holds nothing back either: its file has a date and never gets this one, so the wait would not end.
- Nor does one that shares an episode with a planned R2 the ledger already had as applied before the run. That R2 is `skipped_ledger` on every run, so a SET that depends on it is never written. This happens when the watch data of a paired user is gone from Shoko, or when a written file was identified anew as another AniDB file of another episode. The cost: if such a SET can be written again later and a later date was written meanwhile, its play is lost.
- With any other outcome it can still be written by a later run, so the later SET waits: `failed` (`shoko_changed` included), `capped`, every other `skipped`, and no outcome because the scope leaves it out or it is a `multiple_prerequisites` report. In a dry run such a report makes the later SET wait too. A SET that waits holds back later ones in the same way, because its file can have episodes the first one does not have.
- Of two equal dates, the one that is written second (step 5) waits for the first when the first has an episode the second does not have. Otherwise it does not wait, because the episodes get the same date from either. When two files with equal dates each have an episode the other does not have, the second is still lost if it is not written in the same run as the first.
- An earlier SET is written whatever the later ones do, and other episodes and other users are not affected.

What waits is written by the next full apply run that writes the earlier SET. When the write of the earlier SET keeps failing, the later ones keep waiting, and every full run that tries the write lists the failure. When an R2 is `shoko_already_watched` because Shoko has the watch and AniDB does not, the R3 that depends on it waits until AniDB shows the watch, and so do later SETs that share another episode with that R3.

Known limit: nothing waits for a play that is reported as `partial_episode`, because the missing episode may never be watched. Once a later date of any episode of its file is written, also a re-watch of the one already watched, the play no longer counts and is lost. A play that was planned as an R3 or put off as `multiple_prerequisites` becomes `partial_episode` too, when only some of the first watches it needs were written: one of them failed, or the run covered only one.

For each executable action, the first of these that applies decides its status:

- the ledger already has it as applied (for a mapped user: for the same Shoko user and the same file): `skipped_ledger`;
- the run is an apply run and the action comes from a film in a movie library that is not confirmed, or is a SET that waits for one (see "Libraries" above): `skipped`, detail `library_not_confirmed`;
- it is a SET of the owner and the run holds back the owner's watch dates: `skipped`, detail `ledger_row_unreadable` when the ledger has an unreadable applied row, else `pxar_ledger_not_imported` when a dropped-in PXAR ledger waits to be imported (section 5.5);
- it depends on an R2 that did not get the matching status in this run (`applied` in an apply run, `dry_run` in a dry run): `skipped`, detail `prerequisite_not_applied`. This includes a prerequisite outside the run's scope, which never executed. Only an R2 of the same user counts. For this R2, `shoko_already_watched` and `skipped_ledger` do not count as written;
- it is a SET and an earlier one of the same episode is not written yet (see "Order of the watch dates" above): `skipped`, detail `prerequisite_not_applied`;
- the run is a dry run: `dry_run`;
- shutdown was requested: `skipped`, detail `shutdown`;
- the write budget is used up: `capped`;
- an R1 mark when the Plex URL or token is no longer the one the run started with: `skipped`, detail `plex_server_changed`, and so is every later R1 mark of that run that reaches this check. No call is made, so a mark never goes to a server the run did not read from. Settings that cannot be read at that point count as changed. Watch dates (R2, R3) are not affected;
- otherwise it is written.

The write budget is `MaxWrites`, or the smaller of that and a per-run limit when one is passed. All users share it. Applied and failed writes use it. A SET that fails the pre-write re-check (`shoko_changed`) does not, because nothing was sent. Skipped writes do not.

R1 write:

1. A `pending` ledger row is stored before the request.
2. `GET /:/scrobble?identifier=com.plexapp.plugins.library&key={ratingKey}` on the Plex server.
3. The row becomes `applied` or `failed`.

R2 and R3 write:

1. Re-read the video. If Shoko no longer has it, its manual-link flag differs from the planned one, its episodes or matched path changed, or (recognised files only) its `fid` changed: `failed`, detail `shoko_changed`.
2. Read the user's data for the file: the owner's Shoko user, or the mapped user of the action. A mapped user who has become the owner's or Shoko's AniDB user since planning is refused, and the action is `failed`. If it has a last-played date or a play count above 0: `skipped`, detail `shoko_already_watched`. No ledger row. For a manual link of the owner, the generic-entry sync below still runs and its result is logged; it uses one unit of the write budget. Because this action leaves no ledger row and is planned again on every run, a file is synced on this path at most once per 24 hours (`ManualLinkResyncs`, in memory, so once more after a restart), whatever the sync answered; within that time there is no sync and no unit is used. A busy answer (`anidb_sync_busy`) tried nothing: it uses no unit and is not remembered. After one busy answer in a run, later syncs of that run ask Shoko once without the 2-second retries, until one gets through.
3. `IUserDataService.SaveVideoUserData` with `PlaybackCount = 1` and `LastPlayedAt` set to the date in UTC, truncated to whole seconds.
4. Record `applied` or `failed` in the ledger.
5. For a manual link of the owner whose write was applied, run the generic-entry sync below. It never runs for a mapped user. The result goes in the action's `detail`. It never changes the status.

Generic-entry sync. A manually linked file has no AniDB file entry, but AniDB keeps a generic MyList entry per episode. After a manual-link write, the plugin asks Shoko to bring those entries up to date:

1. If the configured Shoko user is not the AniDB user (`IUser.IsAnidbUser`): `anidb_not_anidb_user`, and Shoko is not called.
2. Take the video's Shoko episodes (`IVideo.Episodes`) and ask for a plan only: `IMylistService.SyncAsync` with `PlanOnly = true`, `Targets = Episodes`, `ReadWatched = false`, `ReadUnwatched = false`, `SetWatched = true`, `SetUnwatched = false`, `WatchedSyncMode = TrustLocal`, `UpdateStates = false`, `DeleteType = DeleteLocalOnly`, and `FetchMode` unset.
3. Keep only the steps that are `ExportEntryAddition` or `ExportWatchedState`, name no video, name an AniDB episode linked to this video, and carry a watched date. None left: `anidb_nothing_planned`.
4. Apply the kept steps with `IMylistService.ApplySyncPlanAsync`: `anidb_generic_queued`.
5. If either Shoko call returns null, another MyList sync holds Shoko's lock. The whole sequence is tried up to 3 times, 2 seconds apart, then `anidb_sync_busy`.
6. Any exception: `anidb_sync_failed`, logged as a warning. It never fails the action.

`anidb_generic_queued` means queued, not confirmed: Shoko sends the AniDB calls as jobs, and the next MyList snapshot shows the result. Whether Shoko adds generic entries at all depends on its `AniDb.MyList.AddFiles` setting, which the plugin doesn't change.

An applied write is never synced again: its ledger row is `applied`, so a busy or failed sync (`anidb_sync_busy`, `anidb_sync_failed`) is not retried by the plugin. Shoko's next MyList sync (with `AddFiles` on) or its Sync MyList action can add the entry. Only the `shoko_already_watched` path runs the sync again on later runs, because it leaves no ledger row. Each sync on that path uses one unit of the write budget (`MaxWrites`); once the budget is spent the action is `capped` and waits for a later run.

Failures and shutdown:

- An exception from one Plex or Shoko write fails that action only; the run continues. The detail is the message of a `PlexException` or `ShokoException`, and the type name of anything else.
- A ledger failure during execution stops the run. The outcomes so far are published as a partial report before the exception leaves the runner. The action that was being recorded keeps its real outcome in that report: `applied` with detail `ledger_write_failed` when the Plex or Shoko write had succeeded, the write's own failure when it had failed, and `failed` with the exception's type name when the ledger failed before any write.
- The cancellation token is the graceful-stop signal. No write starts after it; the remaining actions are `skipped`/`shutdown`. A write in flight is not cancelled, so a pending R1 row always gets its outcome. Cancellation while still reading throws `OperationCanceledException`.

Unreadable ledger rows. The planner needs every applied SET to tell a re-watch of a newer release (R3, gated by the latest known watch) from a first watch (R2). An applied SET row whose file id, episode ids or time is missing or malformed, or whose AniDB file id is malformed (a null one is valid: manual links have none), can't be used, so the run fails closed: it plans as usual, executes no SET of the owner (every R2 and R3 of the owner is `skipped` with `ledger_row_unreadable`, in a dry run too), logs the row ids and returns them in `RunResult.UnreadableLedgerRows`. R1 actions still execute, and so do the SETs of mapped users, who are planned without the ledger. R1 actions are planned from the same incomplete list, but an R1 needs every episode of the item to be watched, so a missing watch can only make the planner plan fewer R1s, never a wrong one.

### 5.5 Reports and ledger

Reports (`ReportWriter`). Each run writes three files named after its run id (`yyyyMMddTHHmmssZ-` plus six hex characters) into `reports/`:

- `<run id>.csv`: one row per outcome. Columns, in order: `rule`, `kind`, `status`, `rating_key`, `file_id`, `fid`, `eids`, `when`, `reason`, `detail`, `aid`, `release_group`, `anidb_state`, `anidb_viewdate`, `title`, `path`, `user`. New columns are only ever appended. `title` is the Plex item's display title (`Show S01E05 Episode title`, with missing parts left out, or `Title (Year)` for a film, the title alone without a year); on a library row (section 5.4) it is the library's title. `path` is the Shoko path the item matched when the row is about a Shoko file, else the item's first Plex path. `user` is the name of a mapped user (`UserMapping.ToUsers`) and empty for the owner: the Plex account name, `Plex account <id>` when it has none, and the name with the id, as in `sam (id 20)`, when another paired account has the same name or the name is "owner" in any case. `anidb_state` and `anidb_viewdate` are empty on a mapped user's row, because the MyList is the owner's. Every non-integer cell that starts with a formula character gets a leading apostrophe; `ReportReader` removes it again.
- `<run id>.json`: the run meta: `run_id`, `mode` (`apply` or `plan`), `full`, `snapshot` (`ok`, `stale`, `unavailable`), `rules`, `file_id`, `source` when the caller named what started the run, `no_library_read` (`true`, and left out otherwise) when none of the selected libraries was read, and `mylist_rows` and `mylist_ids` (how many rows and distinct non-zero MyList ids the snapshot held) on a run that read a snapshot. The two counts are left out when the run had no snapshot and when an older meta file has none. They differ on the run that refetched the MyList from AniDB (rows above ids), because the cache keeps one row per id. The run page shows them as "MyList read".
- `<run id>.html`: a static, escaped HTML table of the same rows.

The CSV is written under a temporary name and renamed after the meta file exists, so a reader never sees a report without its meta. The HTML file is written last; if that fails, a warning is logged and the publish still succeeds. After each publish the directory is pruned to the newest 200 runs. Only a file named `<run id>.csv`, `.json` or `.html` with a valid run id is a report: any other file is left alone and does not count. Older runs are removed a run at a time, all their files together, and the run just published is never removed. A `<run id>.csv.partial` left by a crash is removed too, except the newest one.

`ReportReader` reads reports written before `title`, `path` and `user` existed; those cells are empty.

Rule names. The re-watch rule was called `R2b` before 0.1.0-rc.6, in PXAR and in the ledgers and reports the plugin wrote until then. Those still read correctly: a ledger row with `rule` `R2b` counts like `R3`, a reported `R2b` row in an old CSV is counted and filtered as R3, and imported PXAR rows keep the name `R2b`. The `R2bPolicy` setting key keeps its name.

Ledger (`LedgerStore`). A SQLite file whose table `actions` has the schema of PXAR's `ledger.sqlite`, so an existing ledger can be carried over. Columns: `id`, `run_id`, `rule`, `kind`, `rating_key`, `file_id`, `fid`, `eids`, `when_ts`, `status`, `detail`, `created_at`, `before`, `after`, `attempts`, `last_attempt_at`, `plex_account_id`, `shoko_user_id`. Opening the ledger adds the columns an older ledger lacks, creates five indexes if they are missing (`(kind, status, rating_key)`, `(kind, status, file_id)`, `(kind, rating_key, id)`, `(kind, file_id, id)` and `(kind, shoko_user_id, file_id, id)`), and deletes rows whose status is not `applied`, `failed` or `pending` (a carried-over PXAR ledger can hold such rows). The number of rows removed is logged once at Warning; nothing is logged when there are none. A second table, `positions`, belongs to resume positions (section 5.7).

- It holds `applied` and `failed` rows, plus `pending` for an R1 whose result was never recorded. Planned, skipped, capped and reported actions are only in the reports.
- A mapped user's row has `plex_account_id` and `shoko_user_id`, and the `kind` `set_user_file_watched` instead of `set_file_watched`. A row without the two ids is the owner's. `0.1.0-rc.7` selects rows by `kind`, so after a downgrade it does not take a mapped user's watch for the owner's; it also does not know `UserMappings` and drops the list when it saves the rules.
- `before` and `after` are JSON: before a write, `anidb_state`, `anidb_viewdate`, `plex_view_count`, `shoko_last_watched_at` and `shoko_watched_count`; after it, `plex_played` for R1 or `shoko_last_watched_at` for a SET. The two `anidb_` values are null for a mapped user.
- A write that fails the same way as its previous attempt (same kind, same rating key or file id, same Shoko user for a mapped user, same detail) adds no row. The existing row's `attempts` goes up by one and its `last_attempt_at` is set. A failure with a different detail, or one after an applied row, gets a new row.
- The rating keys of applied, pending and failed R1 rows all count as "marked by the reconciler", because Plex may have applied a scrobble whose response was lost.
- `AppliedSets` returns the owner's applied SET rows in write order and the ids of the ones it could not read (a hand-edited or carried-over ledger). An unreadable row is logged and left out; the runner then holds back every SET of the owner (section 5.4).
- The store opens the database on first use, not in its constructor, so a broken ledger doesn't stop Shoko from starting. When the file can't be opened or used (corrupt, locked, read-only, inaccessible), the operation throws `LedgerUnavailableException`, whose message names the cause and not the path. The next operation tries again. The store never recreates, replaces or truncates the file.

PXAR import (`LedgerStore.ImportPxar`, `PxarLedgerImporter`, `PxarLedgerDropIn`). During `Setup`, a `pxar-ledger.sqlite` in the plugin's data directory is imported and then renamed to `pxar-ledger.sqlite.imported`. A UTC timestamp is added when that name is taken. The PXAR file is opened read-only, and a file without an `actions` table or without one of PXAR's required columns is refused. Only the rows of an importable kind and status are read from it; the rest are counted by a separate query. The import copies these rows, in one transaction:

- R1 `mark_plex_played` rows that are `applied`, `pending` or `failed` and have a rating key.
- R2 and R3 (`R2b` in PXAR) `set_file_watched` rows that are `applied` and readable by the planner.

Everything else is skipped and counted. Imported rows keep PXAR's columns, get a `pxar:` run id prefix and `attempts` 1, and are not added twice. A file that can't be imported is logged and kept, and `Setup` never throws. When watches were imported, the log warns that their Shoko file ids are only right if Shoko kept its database. While a dropped-in file has not been imported since Shoko started (the import failed, or the file arrived later), runs write no watch date of the owner: the owner's R2 and R3 actions are skipped with detail `pxar_ledger_not_imported`, and R1 and the mapped users go on. Removing the file ends this. A file that was imported but could not be renamed holds nothing back. See `specs/pxar-ledger-import.md`.

### 5.6 Background worker (`ReconcileWorker`)

A hosted service with one consumer loop, so runs never overlap.

Queue. Requests (`TriggerRequest`: rating keys or none, apply or dry run, source, and the mapped Plex account whose play was announced, if any) wait in a bounded queue (`TriggerQueue`):

- A full run is coalesced into a waiting full run of the same mode. At most one full apply run and one full dry run wait, so a full run always fits.
- A scoped request is merged into a waiting scoped request of the same mode while the merged request names at most 200 rating keys. Requests are merged only when their sources mean the same for re-checks: `recheck` with `recheck`, `trigger_token` and `plex_webhook` with each other, and every other source with each other. A merged request runs under the waiting request's source, so a webhook merged into a `trigger_api_key` request would lose its re-check. For the same reason both must name the same Plex account.
- Otherwise a scoped request takes one of 32 places, or is rejected. A request naming more than 200 rating keys is rejected.
- `TryEnqueue` reports `Queued`, `Coalesced` or `Rejected`. A closed queue rejects everything.

Sources in use, as the constants of `RunSources`: `poll`, `shoko_event`, `plex_webhook`, `trigger_token`, `trigger_api_key`, `web_ui`, `scheduled_action`, `recheck`, `quick_action`.

Polling. The worker first waits for Shoko to finish starting (`ISystemService.WaitForStartupAsync`), with status `waiting`. Only then does it read the poll interval: with `PollMinutes` above 0 it queues a full apply run and then one per interval. The interval is read once, after that wait (a stored value above 7 days is treated as 7 days), which is why a change needs a restart. `WorkerStatus.EffectivePollMinutes` is the interval in use. If Shoko fails to start, or the wait itself throws, that is recorded as one failed run (`error:<exception type>`), the worker logs it at Error, the queue is emptied and stops taking requests in one step (webhooks and triggers get the queue-full answer) and the worker does nothing more until Shoko restarts. Scheduled actions wait for Shoko to start in the same way.

Not configured. Before each run the worker checks for a Plex token, a Plex URL and at least one library. If any is missing the run is skipped: status `not_configured`, an error text naming what is missing ("Plex token", "Plex URL", "Plex libraries"), and it does not count as a failure.

Unloadable settings. Every read of the settings by the worker is inside error handling, because Shoko validates a stored configuration when it loads it and that can throw. At start, a failed read leaves the loop running with polling off until Shoko restarts. Before a run, a failed read ends that request with status `error:<ExceptionType>` and an error text that starts with "The plugin settings could not be loaded"; it counts as a failed run and the next request reads the settings again. The text names the exception type only, never its message.

Database not ready. A run that reads Shoko while its database is not ready throws `DatabaseNotReadyException`, matched by its full type name because Shoko.Abstractions 6.0.0 lacks the type. The snapshot reader rethrows it as `ShokoNotReadyException`, which is not a `ShokoException`, so the runner does not turn it into `snapshot_unavailable`. The worker records status `waiting` without counting a failure, logs at Information and retries the same request after 15 s, then 30 s, then every 60 s, until a run gets past it. A scheduled action that hits it fails with "Shoko is still starting; the action was not run." and is not retried.

Re-check (`RecheckSchedule`). Plex can record a play a minute after Tautulli's webhook arrives (Tautulli's default watched point is 85%, Plex's is about 90%). For an apply run with source `plex_webhook` or `trigger_token` and a rating-key scope, each requested key that Plex has no play for is added to an in-memory set of waiting keys (at most 200, one entry per key, so a burst of webhooks for one key keeps one). The runner reports such a key as an R4 row with reason `deferred_not_played_yet` and the detail `attempt 1/3`; it is no write and no failure. One loop in the worker, driven by the earliest due time of the schedule (`NextDueAt`) and woken whenever the schedule changes, then queues a scoped apply run with source `recheck` after 90 s, then 120 s, then 300 s. The limit of 200 waiting keys is `TriggerQueue.MaxRatingKeysPerRequest`, so every key due at once fits one request. Before queueing that run the loop probes Plex (`RecheckCoordinator.ProbeDueAsync`, `IPlexClient.GetViewCountsAsync`: `GET /library/metadata/{key,key,...}`, at most 50 keys a request, keys of 1 to 20 digits only) for the due keys that are not on their last re-check. A probed key with a view count of 0 is a miss without a run and without a report row; a key Plex has played or did not return, and every key on its last re-check, gets the run, so `recheck_gave_up` is always reported by a run. A failed probe is logged at Debug with the exception type only and every due key gets its run. An item with a history play but a view count of 0 looks unplayed to the probe and is only seen by the last, full re-check. A re-check never starts re-checks of its own, and neither does a `poll`, `quick_action`, `web_ui`, `trigger_api_key` or `scheduled_action` run: it only continues the keys it carries, so a key that is still unplayed after the third re-check is reported as R4 `recheck_gave_up` (detail `after 3 re-checks`), logged at Information, and dropped. A key that Plex has played by then is resolved by the run in the normal way. Dry runs and full runs never re-check. A run without a snapshot, or that read none of the selected libraries, saw nothing: it resolves no waiting key, and a re-check uses one attempt. Stopping the worker ends that loop, and no re-check starts afterwards. The set is not stored: after a restart, or for a play Plex records after the third re-check, the poll (when `PollMinutes` is on) or the next manual or triggered run picks it up.

Re-check for a mapped user. An apply run with source `plex_webhook` or `trigger_token` that names a paired account (section 7) asks about that account instead of the owner. With source `trigger_api_key`, or in a dry run, the account has no effect, because such a run starts no re-check. The run still plans every user for the named items; the account only decides whose missing play is deferred. A key is unplayed when that account has no play of it, whatever the owner has. Each account has its own schedule with the same delays, attempts and limit of 200 keys, so one item can wait for two people, and each account's due keys get a run of their own. These keys skip the probe, which asks for the owner's view count, and always get the full run. A re-check run that left the user out uses up one attempt; a first trigger whose user was left out starts no re-check. One loop serves every account and waits for the owner's probe to finish, so a mapped account's re-check that comes due during a slow probe can start up to about 4 minutes late (200 keys, 50 a request, 60 seconds each). It is delayed, not lost.

Scheduled actions (`ReconcileScheduledActions`). Two `IScheduledAction`s: "Apply Plex and AniDB changes" (`ApplyChangesAction`, which asks for confirmation) and "Preview Plex and AniDB changes" (`PreviewChangesAction`, a dry run). They declare no default trigger; `PollMinutes` stays the automatic schedule. `Validate` refuses what the worker would skip: a missing token, URL or library, or settings that cannot be read. `Execute` starts a full run with source `scheduled_action` through `ReconcileWorker.RunAndRecordAsync`, so the run waits its turn behind a run in progress and is recorded in `WorkerStatus` like any other.

Quick actions (`SyncWithPlexActions`). Three public sealed classes, `SyncSeriesWithPlexAction`, `SyncEpisodeWithPlexAction` and `SyncVideoWithPlexAction`, derive from Shoko's `SeriesAction`, `EpisodeAction` and `VideoAction` (`IExecutableAction`, found by Shoko's assembly scan and built from DI with the worker and the settings). The class names are permanent: Shoko derives an action's id from the full type name and the plugin id. Each is named "Sync with Plex", declares `ActionPermission.Admin` on the type, has no confirmation, the category `PluginInferred` and `IsPrimaryAction` true. There is no group action, and the scheduled Preview stays the only dry run. `Validate` is the scheduled actions' (`ActionRuns.Validate`). `Execute` collects the AniDB episode ids of the target (a series' episodes, the episode, a file's linked episodes), drops ids that are 0 or less (no AniDB link) and calls `ReconcileWorker.RunScopedAsync(eids, "quick_action", token)`, which is `RunAndRecordAsync` with an apply run and `RunScope(Eids: eids)`: the same run lock and `WorkerStatus` recording as any run, no queue and no coalescing. A target with no AniDB episode logs one Information line (kind and Shoko id) and starts no run. A run whose counts are all zero logs one Information line with the kind, the id, the episode count and the run id, because Shoko's actions report by logging. A run that applied and failed nothing but reported N rows (for example `snapshot_incomplete_multi_episode`) logs one Information line with the kind, the id, N and the run id. Results are judged by `ActionRuns.RunAsync`, the same code as the scheduled actions (below). A quick action never takes part in the re-check bookkeeping. Planning reads every Plex item whatever the scope, so a quick action costs about as much as a full run.

Scheduled action results. A scheduled action fails in Shoko's queue (it throws `InvalidOperationException` naming the run id and the reason) whenever its run did not end with the worker status `ok`: writes failed, the owner's watch dates were held back because of unreadable ledger rows, or none of the selected libraries could be read, as well as an unavailable snapshot. Quick actions read the result the same way, although their report has no rows about libraries. If its cancellation token is cancelled by the time the run returns, it throws `OperationCanceledException` instead, as `IScheduledAction.Execute` asks, so Shoko shows it as cancelled or queues it again after a shutdown.

Status. `WorkerStatus` is an immutable snapshot: last result and its time, last status (`waiting`, `ok`, `failed`, `snapshot_unavailable`, `ledger_unreadable`, `no_library_read`, `not_configured` or `error:<ExceptionType>`), last error text, the kind of Plex failure when there was one, consecutive failures, heartbeat, the active run's start, mode and source, queue length, next poll time. A run counts as failed when it throws, when any write failed, when the snapshot was unavailable, when it held back the owner's SETs for an unreadable ledger row (status `ledger_unreadable`, with an error text that names the first row id), or when it read none of the selected libraries (status `no_library_read`, with an error text that says to open "Choose libraries"). When several apply, the snapshot comes first, then the ledger, then the libraries. A run that read at least one library is not failed by the others. After a run that threw or was skipped, the last result is null so old counts are not shown beside a new failure. The loop refreshes its heartbeat every minute.

#### Run when Shoko marks a file watched (`ShokoWatchTrigger`)

Specification: `specs/shoko-watch-trigger.md`. Shoko raises `VideoUserDataSaved` inside its save, before its MyList job has told AniDB (Shoko 6.0.0 and 6.0.1), so a run queued at once reads a MyList without the watch. The handler therefore only remembers the watch, and a loop checks Shoko's MyList cache later:

- Only the Shoko user with `IsAnidbUser` counts. A save is a new watch when `LastPlayedAt` or `PlaybackCount` differs from what the plugin last saw for that user and file (kept in memory, at most 10,000 files). On first sight since Shoko started, a `PlaybackStart`, `PlaybackPause`, `PlaybackResume` or `PlaybackProgress` save counts only when `LastPlayedAt` is within 5 minutes of now; any other reason counts. Position saves of an old watch start nothing.
- A new watch waits (at most 500 files) and is checked 15 s, 1 min, 5 min, 15 min and 1 h after the save. One read of the cache (`GetEntriesAsync(Cache | IgnoreTimeCheck)`, which Shoko answers without HTTP or UDP) serves all files due in a pass. A file counts as watched by its AniDB file id, or by episode when it is manually linked or has no file id. When one or more are, one full apply run is queued. After the last check the file is given up with one log line.
- An import from AniDB already shows on the MyList: it waits for nothing, and a burst of them queues one run 15 s after the last (at most 5 minutes after the first). When 500 files already wait, one run is queued 5 minutes after the first watch that did not fit.
- Nothing is kept while the setting is off. A restart of Shoko drops what waits. When Shoko's MyList setting `SetWatched` is off, Shoko never sends the watch to AniDB, the MyList never shows it, and the wait ends with the log line and no run.

### 5.7 Resume positions (`PositionSync`, rule R5)

See `specs/resume-position.md`. With `SyncResumePositions` off, no request is made for positions and nothing is stored or read. With it on, a run without a scope copies the Plex owner's positions after every other write. A run that ends at the Shoko snapshot (5.1) copies none. Rows have rule `R5`. Between runs the light path (below) copies single positions. Up to there this section is about the owner, and what it says about a run goes for a request of the light path too, unless noted.

Items. An item takes part when its Plex view count is 0, Plex's history has no play of it, the same run plans no mark or watch date for it, and all its paths match one Shoko file by full path that no other Plex item uses. Shoko must not have the file as watched, and its position must not carry a duration of its own (`ProgressDuration`, looked up at run time). Positions under 60 seconds count as none, and two positions less than 5 seconds apart as the same. An item whose `viewOffset` can't be read, is negative or is above 2147483647 ms is left out of the run, and keeps an open conflict.

The table. The plugin stores the last position it saw on each side, per Plex item, Shoko file, Plex server and Shoko user. What belongs to another server, user or file is ignored, and replaced whole by the next write. The user is the one the Plex owner syncs with (`ShokoUserId`, else the first admin). A run looks it up once and reads, saves and stores for that user, even when the setting changes meanwhile.

| Since then | Result |
| --- | --- |
| Only Plex changed | Copy to Shoko |
| Only Shoko changed | Copy to Plex |
| Neither changed | Nothing, or still the open conflict |
| Both changed | Copy the certainly newer one, else `position_conflict` |
| Nothing stored, one side has a position | Copy it |
| Nothing stored, both have one | As "both changed" |

Certainly newer needs a difference of at least 2 minutes, and a missing time never wins:

- Plex, when its `lastViewedAt` is that much later than Shoko's "last updated" for the file, and also than the change of Shoko's position if the plugin saw it.
- Shoko, when the plugin saw its position change, and both that change and "last updated" are that much later than Plex's `lastViewedAt`. "Last updated" alone is not enough because a new audio or subtitle choice moves it, and the change alone is not enough because an import can save an old position now with its own old date.

`SeenShokoPositions` holds those changes, from `VideoUserDataSaved`: per user and file the last position that counted as a change and when it was seen. The first save seen of a file and the plugin's own saves have no time, and a save within 5 seconds of the kept position is no change. It is in memory only, for at most 500 files; the one seen longest ago makes room.

A side that was reset to none is stored as such and nothing is copied; if the other side changed too, the newer one decides. A conflict stays until a side differs from the stored positions.

Threshold. A position at or past Plex's `LibraryVideoPlayedThreshold` is not copied, and gets no row. When the server's value can't be read, 90% counts towards Shoko and nothing is written to Plex in that run.

Credits. A position at or past the first credits marker is not written to Plex, whatever the threshold is. The marker is the smallest `startTimeOffset` of the item's `Marker` entries of type `credits`. When a marker can't be read, its start is unknown and nothing is written to Plex for the item. Without markers the threshold alone decides.

Order of a copy, for each item in turn:

1. A dry run lists the copy as `dry_run` and stops there, storing nothing. An apply run lists a film of an unconfirmed movie library as `skipped` with `library_not_confirmed`, and stores nothing for it either.
2. No write is tried after shutdown was requested (`shutdown`), over the cap (`capped`) or after the Plex URL or token changed (`plex_server_changed`).
3. Before a write to Plex, `/status/sessions` is read. An item being played is left alone (`position_playing`), and an unreadable answer ends writes to Plex for the run (`position_plex_unknown`).
4. Both sides are read again, Plex with `includeMarkers=1`. If a position or the verdict differs, the copy is dropped with `position_changed`, and what was read is decided on once more for what to store. A position in the credits is not written to Plex (`skipped`, `position_in_credits`).
5. Shoko is saved with the reason `PlaybackProgress` and the position alone. Plex is written with `POST /:/timeline` (`state=stopped`).
6. Read-back. After a write to Plex the item is read again after 1 second and, if needed, 4 seconds later. If Plex doesn't show the position, the copy is `failed` with `position_not_saved` or the write's own error. A write that ended in an error counts as done when the position is there; for Shoko it is read back once.

After two writes in a row that Plex did not save, the run writes no more positions to Plex. After two items in a row for which Plex gave no answer (`NoAnswer`) when they were read again, it copies no further position in either direction and lists them as `position_plex_unknown`; an HTTP error is an answer and starts that count again. Applied and failed copies use the write cap.

What is stored. After a successful copy, the new positions. When a side wins and is not copied, the other side's position is stored and the winner's stays as it was, so the next run tries again. A conflict is read again before it is stored with its mark. A dry run stores nothing.

Closing conflicts. An apply run without a scope, and never the light path, removes the mark, and keeps the stored positions, of every conflict whose item no longer takes part: watched or played in Plex, watched in Shoko, a position with a duration of its own, paths that are no longer one Shoko file used by this item alone, or gone from the selected libraries. It adds no row for this. An item that is only held back in this run, by a planned mark or watch date or an unconfirmed library, keeps its conflict. An item that was not read counts as gone only when every selected library was read. A run that is stopped, or that can't read Shoko's positions, closes nothing.

The `positions` table has one row per rating key: `file_id`, `server`, `shoko_user_id`, `plex_ms`, `shoko_ms`, `seen_at`, `result` (`applied`, `failed` or `position_conflict`), `direction` (`to_shoko` or `to_plex`), `from_ms`, `to_ms` and `result_at`. Copies are not rows of `actions`.

Report rows. A copy has the kind `copy_position` and the reason `position_plex_newer` or `position_shoko_newer`; a conflict has `report` and `position_conflict`. The detail is `Plex h:mm:ss, Shoko h:mm:ss` (`none` for no position), after the reason or error and `; ` when there is one. When Shoko's positions can't be read, or the owner's Shoko user can't be found, the run adds one row, `positions_unreadable`, and copies nothing.

Light path (`PositionLoop`, `PositionQueue`, `PositionLookup`, `PositionSync.SyncOneAsync`). It copies one position at a time without a run: it needs no MyList, never writes a watch date or marks anything played, and publishes no report. A result is logged at Debug and a failure at Warning, with the rating key or file id only. For the owner, copies (applied or failed) and conflicts are in the `positions` table as well. A copy that is skipped or capped can change the stored positions, but it stores no result and shows only in the Debug log. A request takes the worker's run turn (`ReconcileWorker.RunExclusiveAsync`), so it waits for Shoko's start and never overlaps a run, and it does not change `WorkerStatus`. A failed request is dropped, not retried.

| Trigger | Request | Due |
| --- | --- | --- |
| `VideoUserDataSaved` for the owner's Shoko user, with a position that is new to `SeenShokoPositions`, not watched and without a duration of its own. Not for the plugin's own save, nor for the first save seen of a file when it has no position | Shoko file | at once, but not within a minute after the last attempt for the file, or the light path's last write to its Plex item, began |
| `media.pause` or `media.stop` webhook of the owner | rating key and Plex URL | 10 seconds after the webhook, because Plex can send it before it saves the position, but not within a minute after the light path's last write to the item began |
| the same of a mapped user | rating key, Plex URL, account and position | at once |

- Queue. In memory, at most 200 requests, of which at most 150 with a rating key, so that webhooks leave room for Shoko's events. For the same item or file and account the request that arrived last stays. It replaces the other whatever their times say, because the clock can be set back. One by rating key has its own due time, so a new pause or stop starts the 10 seconds again. One by file gets the earlier due time of both, so a player that saves every few seconds can't put it off. A request that finds no room is dropped, which a webhook answers with 429. A request that is due stays in the queue until the loop has the run turn, so while a run goes on a newer one can still replace it. The loop then takes the first one that is due and not held, one per turn, so that a waiting run gets in between.
- After a write to Plex. Plex may answer the plugin's `POST /:/timeline` with a `media.stop`. While the owner plays in a Shoko player, each copy would then cause the next one 10 seconds later. So the owner's requests for that item wait until a minute after the write began, also one that was queued before it. They keep their place in the queue with a later due time and are not dropped, because a real stop in Plex can follow. A mapped user's request is not held, and neither is the owner's pause or stop after a copy to Shoko or after no copy. The times are in memory only, and one from before the clock was set back holds nothing back.
- Finding the pair. A rating key is read from Plex, and its first path gives the Shoko file. The latest listing of the libraries, kept from every full run that comes to the positions, dry runs included, says which items use the file. It counts only for the Plex URL, selected libraries and path map it was made with. The libraries are listed again when there is no such listing, when the file is not in it, or when the item is gone, has other paths or has another rating key. That happens at most once an hour, not counting runs; until then nothing is copied for the item. A file that several items use is left alone without listing again. So is a film of an unconfirmed library, which the listing holds too, and an item outside the selected libraries when the request names its rating key. For a save in Shoko the plugin doesn't know the item: the file of an item outside the selected libraries is not in the listing, so they are listed again.
- Rules. The owner's request then goes through the same decision, checks and storing as in a run, with a budget of one write, or none when `MaxWrites` is 0. It cannot know what a run would mark or write for the item. A stop in Plex within about a second of a copy from Shoko can be overwritten: when Plex has not saved the stop yet, both sides still look unchanged right before the write.
- Changed settings. A request by rating key is dropped when the Plex URL is another one than when the webhook was accepted, because another server uses the same keys for other items. Nothing is written when, since the request was started, the setting was turned off, `MaxWrites` was lowered to 0, the Plex URL, token, selected libraries or path map changed, the film's library is no longer confirmed, or the mapped user's pair is gone.

Mapped users (`PairedPositions`). Their position comes with the webhook and goes to their Shoko user only; Plex is never written and nothing is stored in the ledger. The W table does not apply: an earlier position is written too. Nothing is written when `MaxWrites` is 0, the pair can't be used (`UserMappingCheck`), the position counts as none, the account's history has a play of the item or can't be read, the position is at or past the played threshold (90% when it can't be read), or Shoko has the file as watched, with a duration of its own or with the same position. Nor when Shoko's data was saved less than 2 minutes before the webhook arrived, or later; a position without a time counts as saved then. The plugin's own last save does not count, so a pause and the stop after it are both copied. Shoko is read once, right before the save, and the settings and the stop signal are checked again after that. A save that threw counts when Shoko has the position all the same. `PairedCopies` keeps the last 10 applied and failed copies in memory for the Status page, with the Plex URL and the account id but not the name.

## 6. Plex link

`PlexLinkService` owns the link state: at most one pending PIN, held in memory on the server. `PlexOAuthClient` talks to plex.tv with `Accept: application/json`, `X-Plex-Product: Shoko Plex Reconciler` and the client identifier.

JSON routes under `/pxar/auth/plex`. All need the `PxarAdmin` policy of section 8 (a Shoko admin, or the session cookie), carry `Cache-Control: no-store`, and refuse cross-site requests with 403 `cross_origin`, the GETs included.

The same-origin check (`SameOrigin`). A request is cross-site when `Sec-Fetch-Site` is `cross-site`, or when `Origin` or `Referer` is present and is not an http(s) URL on the request's own host and port. When the request itself arrived over HTTPS, an `Origin` or `Referer` with the scheme `http` is refused too. A request with none of those headers passes, so scripts keep working. Three limits follow from that:

- For a request that arrived over plain HTTP it compares host and port, not the scheme. That includes a request behind a proxy that terminates TLS, where the scheme cannot be compared.
- Browsers send `Sec-Fetch-Site` only over HTTPS or to localhost. On a plain-HTTP install a cross-site request that carries neither `Origin` nor `Referer` (an image tag under a no-referrer policy) passes the check. That can only be a GET, which is why no GET route changes state: completing a link is a POST.
- It fails closed behind a reverse proxy that rewrites `Host`: the browser's `Origin` then names a host the request no longer has, and every form post is refused. The proxy has to pass `Host` through.

- `POST /pxar/auth/plex/start`: generates and saves a client identifier if there is none, calls `POST https://plex.tv/api/v2/pins?strong=true`, makes the result the pending PIN (replacing any earlier one) and returns `{ pinId, code, authUrl }`. `authUrl` is `https://app.plex.tv/auth#?clientID=<id>&code=<code>&context[device][product]=Shoko Plex Reconciler`, URL-encoded.
- `POST /pxar/auth/plex/poll?pinId=<id>`: completes only the PIN this server started. A missing or non-positive `pinId` is 400 `pin_id_required`. A PIN that is not the pending one is 409 `unknown_pin`, and plex.tv is not asked about it. For the pending PIN it calls `GET https://plex.tv/api/v2/pins/{id}`; with a token in the answer it stores `PlexToken`, clears the pending PIN and returns `{ linked: true }`, otherwise `{ linked: false }`. Asking again for the PIN just linked returns `{ linked: true }` without another call. A pending PIN that ran out of time, here or on plex.tv (404), is 410 with `{ linked: false, expired: true, code: "pin_expired", error }`, and stays so until a new PIN is started. The PIN is polled with the client identifier it was started with, even if the stored one has changed since. When the token cannot be saved the answer is 500 `settings_not_saved`, the failure is logged by its type alone, and the PIN stays pending.
- `GET /pxar/auth/plex/poll?pinId=<id>`: reports the same states with the same status codes from what the server already knows (`PlexLinkService.Peek`). It does not call plex.tv and stores nothing, so a PIN that was approved on plex.tv reads `{ linked: false }` until the POST completes it.
- `GET /pxar/auth/plex/resources`: 409 `not_linked` without a token. Otherwise calls `GET https://plex.tv/api/v2/resources?includeHttps=1&includeRelay=1` and returns `{ servers: [{ name, connections: [{ name, uri, local }] }] }`. Only resources that provide `server` and have `owned: true` are listed: the account token is sent to the chosen server, and a server shared by someone else must not receive it.
- `POST /pxar/auth/plex/unlink`: clears `PlexToken`, `PlexUrl` and the pending PIN, returns `{ linked: false, signedOut }`. `signedOut` is true when the removed token was signed out at plex.tv, and false when plex.tv could not be asked or refused, or when no token was stored. `PlexSections` and `UserMappings` are kept. When the settings cannot be saved the answer is 500 `settings_not_saved` and nothing has changed, the pending PIN included. The removed token is also signed out at plex.tv (`DELETE https://plex.tv/api/v2/users/signout`, token in a header), after the settings are saved. Any 2xx answer counts as signed out, and so does a 401. That call is best effort: a failure is logged by its type alone and never fails the unlink. The sign-out has not been verified against a real account. Only an unlink signs a token out: a token a new link replaces, or one whose PIN was superseded, is dropped without a plex.tv call. See `specs/audit-g-review-fixes.md` for the call, why, and how far it could be verified. The saved server address belongs to the linked account: completing a link while a different token is still stored clears `PlexUrl` as well, and a first link keeps an address typed in the settings.

A pending PIN stops being pending 30 minutes after it was started (`PlexLinkService.PinLifetime`), or at the expiry plex.tv gave for it when that is earlier (its relative `expiresIn` when present, its absolute `expiresAt` only when not); a poll for it then answers 410 `pin_expired`. Either way the link has to be started again. Starting a PIN replaces the pending one, which then is an unknown PIN. A plex.tv failure is 502 `plex_unavailable`.

The admin pages (section 8) use the same service through their own routes. Their check form carries the id of the PIN the page was rendered for in a hidden field, `pin`, and the handler completes that PIN only while it is the pending one. Without the id, a page left open in one tab would complete a PIN started later in another tab or by another admin. The PIN's code is never rendered and never read from a request, and the id is read from the form body only, not from the query string.

## 7. Webhook, trigger, run API and health

Every JSON error response is `{ error, code }`. `error` is text for people; `code` is stable.

### Token check (`TokenGuard`)

The webhook token is accepted as `?token=` or as the `X-Pxar-Token` header. A repeated value in either place is refused, and when both are sent both must match. The comparison is constant-time. A configured token that is empty or only whitespace never matches, and the Status page shows the webhook as disabled.

### `POST /pxar/webhook/plex`

Anonymous route for Plex webhooks (a Plex Pass feature).

- Without a matching token: 401 `unauthorized`. With an empty or whitespace-only `WebhookToken` that is every request, so an empty token disables the webhook.
- The body must be `multipart/form-data` with a `payload` field holding JSON. 400 for a body that is not multipart (`multipart_required`), a malformed form (`malformed_form`), no payload (`payload_missing`), a payload that is not JSON, not an object or holds text that is not valid Unicode where the plugin reads it (`payload_invalid`), or an event the plugin uses (`media.scrobble`, and with `SyncResumePositions` on `media.pause` and `media.stop`) without a `Metadata` object (`metadata_missing`) or without a `Metadata.ratingKey` that is a plain decimal id (`rating_key_missing`). A body over 2 MiB or a payload over 262144 characters: 413 `body_too_large`.
- Ignored events answer 202 `{ queued: false, ignored: true, reason }` and queue nothing. `reason` is the first of these that applies:
  - `not_a_scrobble`: any other event, and also `media.pause` and `media.stop` with `SyncResumePositions` off.
  - `not_configured`: `PlexSections` is empty (the worker would skip that run as not configured, so "queued" would be untrue). For a pause or stop also when the Plex URL or token is missing.
  - `other_library`: the section is missing, not a plain id, or not in `PlexSections`.
  - `no_position`: a pause or stop of a mapped user whose `Metadata.viewOffset` is missing, not a plain number or above 2147483647 ms.
- A scrobble in scope queues an apply run for that one rating key, source `plex_webhook`: 202 `{ queued, coalesced }`.
- A pause or stop in scope queues a position request (section 5.7): 202 `{ queued: true }`. When `Account.id` is the account of a pair, it is for that user, with the payload's `viewOffset`. Any other id, or none, makes it the owner's, whose position is read from Plex later.
- When a scrobble's `Account.id` is the account of a pair, the re-check is for that account (section 5.6). Any other id, a missing one, one that is not a plain number or an `Account` that cannot be read is handled as the owner's and is never an error.
- Run queue or position queue full: 429 `queue_full` with `Retry-After: 60`.

### `POST /pxar/trigger`

Anonymous route that does its own authentication, for Tautulli and scripts.

- A matching token, or else Shoko's own authentication with the Admin policy (a Shoko admin API key). No authenticated caller: 401 `unauthorized`. An authenticated caller who is not an admin: 403 `forbidden`.
- In the admin branch only, the request must also pass the same-origin check of section 6, or it is 403 `cross_origin`: Shoko's credential may be one a browser sends by itself, and a cross-site form post would otherwise queue an apply run. A request without `Origin`, `Referer` and `Sec-Fetch-Site` passes. The token branch is not checked, because Plex and Tautulli send no `Origin` and the secret is the authorisation.
- When the plugin settings cannot be loaded, this route and `/pxar/webhook/plex` answer 503 `settings_unavailable`, with nothing about the failure in the body.
- `apply` query parameter: `true` (default) or `false` for a dry run. Anything else, or a repeated value: 400 `invalid_apply`.
- Rating keys: `rating_key` in the query (repeatable) and, in an optional JSON object body, `rating_key` and `rating_keys` (an array). A key is a plain decimal id of at most 20 digits, sent as a string or a number. A missing, null or empty key adds nothing (Tautulli sends an empty `rating_key` for events without an item). With no keys the request is a full run. Repeats are dropped and the first-seen order is kept.
- `account_id` (optional), in the query or in the JSON body as a string or a number: the Plex account whose play is announced, meant for Tautulli's `{user_id}`. When it is the account of a pair, the request was authorised by the token and Plex has no play of the item by that account yet, the re-check is for that account (section 5.6). A request with an admin API key and a dry run start no re-check. Any other id changes nothing, a missing, null or blank value names nobody, and a request without rating keys ignores the account. A value that is not a plain decimal id, or two different ones: 400 `invalid_account_id`.
- 400 for a body that is not valid JSON or holds text that is not valid Unicode where the plugin reads it (`invalid_json`) or not an object (`invalid_body`), a body that cannot be read (`unreadable_body`), an invalid key or a `rating_keys` that is not an array (`invalid_rating_key`), or more than 200 different keys (`too_many_rating_keys`). Reading stops at the first key over the limit, so the keys after it are not validated. 413 `body_too_large` for a body over 1 MiB.
- 202 with `{ queued, coalesced, scope, apply, ratingKeys }`, where `scope` is `full` or `scoped`. The source is `trigger_token` or `trigger_api_key`.
- Queue full: 429 `queue_full` with `Retry-After: 60`.

### Run API

The `PxarAdmin` policy of section 8 (a Shoko admin, or the session cookie), `Cache-Control: no-store`, camelCase JSON.

- `GET /pxar/api/runs`: `{ runs: [...] }`, newest first. Each run has `runId`, `mode`, `full`, `snapshot`, `source` (one of the sources of section 5.6, or null when the run's meta file has none), `rules`, `fileId`, `rows` and `counts` (rows per status).
- `GET /pxar/api/runs/{runId}`: `{ run, rows }`. Each row has the report columns as camelCase fields (`ratingKey`, `fileId`, ...) with the formula guard removed. An unknown or malformed id: 404 `run_not_found`.

### `GET /pxar/healthz`

Anonymous. Returns `{ status, loop, snapshot, lastRun, failedRuns, unhealthy }`. `loop` is `ok` or `stale`. `lastRun` is `{ id, finished }` for the last attempt (`id` is null when it produced no result), or null before the first one. `unhealthy` is null or the reason.

- 200 while the loop is alive, fewer than 3 runs in a row have failed and the start-up wait has not failed; otherwise 503.
- The loop is alive while it is running and either an active run is younger than 360 minutes or, when idle, its heartbeat is no older than twice the poll interval plus 5 minutes. The poll interval is the one the loop runs with (`WorkerStatus.EffectivePollMinutes`, 0 before the loop starts), not the setting, and the route does not read the settings.
- `status` is the worker's last status, or `starting` before the first run. It is `waiting` while a run waits for Shoko to start or retries after Shoko's database was not ready; that is not a failure, so `failedRuns` is unchanged and waiting alone never makes healthz unhealthy (an earlier streak of 3 failed runs still does). After Shoko reports a failed start-up, `unhealthy` is "Shoko failed to start; the plugin does not run" and healthz answers 503. `snapshot` is the snapshot state of the last run that produced a result.

## 8. Admin UI (`/pxar`)

Server-rendered HTML pages for Shoko admins, shown inside Shoko's Web UI as the plugin page and usable directly. See `specs/audit-b2-admin-ui.md`. How the plugin fits Shoko's Web UI (scheduled actions for Apply and Preview, a hidden rules configuration for the settings the settings form cannot draw, one sidebar page per admin page) is in `specs/native-shoko-integration.md`.

- Every route needs the `PxarAdmin` policy: Shoko's Admin policy (an admin API key) or the `pxar_session` cookie. Shoko has no cookie sessions and shows the plugin page as a plain iframe, which carries no API key, so the plugin page is `/pxar/session`. That anonymous page runs one script (`/pxar/session.js`, under `script-src 'self'`) that reads the signed-in user's API key from the web UI's `sessionStorage` (`state`, `apiSession.apikey`) or `localStorage` (`apiSession`, `apikey`) and sends it in an `apikey` header to `POST /pxar/session`. For an admin that answers 204 and sets `pxar_session`: random, `HttpOnly`, `SameSite=Strict`, `Path=/pxar`, `Secure` when the request is HTTPS or its `Origin` is an `https` URL (the case behind a proxy that terminates TLS), kept in memory for at most 12 hours and dropped after 60 minutes unused. At most 64 sessions are kept; past that the oldest goes first. A non-admin gets 403, no key 401, and a cross-site request 403. The script then goes to the page named by `?to=` (`/pxar` without one). `GET /pxar/session` with a live session cookie answers 303 to that page without running the script. The three `/pxar/session` routes carry a policy of their own, `default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'`, and the other headers of the admin pages. `/pxar/trigger` and `/pxar/webhook/plex` do not take the cookie. See `specs/embedded-admin-session.md`.
- The pages follow Shoko's web UI: its "Shoko Gray" dark theme colors, no top bar of their own (Shoko's sidebar is the navigation), summary tiles and cards, and the Web Interface Guidelines. See `specs/admin-ui-theme.md`.
- The admin pages use no JavaScript, with one exception: the answer that shows a new webhook token (see Status below). Every response carries `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'self'`, and that one answer adds `script-src` with the SHA-256 hash of its copy script. The script that is hashed and the script that is served are the same LF-only text. `form-action` and `base-uri` are listed because `default-src` does not cover them; `frame-ancestors 'self'` lets Shoko's Web UI embed the pages.
- Responses also carry `X-Content-Type-Options: nosniff`, `Cache-Control: no-store` and `Referrer-Policy: same-origin`. The referrer policy keeps page addresses out of requests to other sites. It is not `no-referrer`: with that policy a browser sends `Origin: null` on the page's own form posts, and the same-origin check would refuse them.
- A GET only reads. Every state change is a form POST, and a POST must pass the same-origin check of section 6 or it is refused with a 403 page.
- Expired sessions. The page routes also name the plugin's own authentication scheme, `PxarPage` (`PxarPageRefusal`). It authenticates by forwarding to Shoko's default scheme and decides nothing about who gets in: it only words a refusal the `PxarAdmin` policy has already made. For a caller that asks for `text/html`, a refused GET answers 303 to `/pxar/session?to=<target>`, with the target taken from the allow-list `/pxar/session` already uses (the Status page when the path has none), and a refused POST answers 401 with a page saying the session has expired and nothing was saved, with a link to sign in again. The same-origin check comes first, so a cross-site POST gets the 403 page. Any other caller, and every JSON route, keeps Shoko's bare 401 or 403.
- Every dynamic value is HTML-encoded where it is written. Plex titles, paths, server names and error texts are untrusted. Notices after a redirect are fixed sentences chosen by known query values; no text from the query string is shown.

Routes:

| Route | What it does |
| --- | --- |
| `GET /pxar` | The Status page. |
| `GET /pxar/run/apply` | The apply confirmation page. |
| `GET /pxar/webhook-token` | The confirmation page for a new webhook token: says the current token stops working at once. Changes nothing. |
| `POST /pxar/webhook-token` | Generates 16 random bytes from a cryptographic generator as 32 lowercase hex characters (the same function as the setting's default, `PlexReconcilerConfig.NewWebhookToken`) and saves it as `WebhookToken` through the plugin settings. The next request uses it; no restart. Answers 200 with the Status page showing the new token once, in the panel and in the examples. It is not a redirect, so the token is in no address, and `no-store` applies. If the Status page cannot be drawn after the save, the answer is a page with the token alone. 400 with Shoko's message when it refuses the value, 500 "The webhook token could not be saved. See the Shoko log for details." for any other failure; the log line does not contain the token, and the old token stays. |
| `POST /pxar/rules` | Saves the path map and the re-watch rule from the Rules panel. 303 to `/pxar?saved=rules` on success. 400 re-renders the Status page with the form as sent and the reason when the input is invalid (an unknown re-watch rule, or two rows with both prefixes and the same Plex prefix) or Shoko refuses the rules; that page does not reload while a run is active. When the stored settings cannot be read, the answer is the Rules panel alone with the reason, since the Status page cannot be drawn. 500 when the save fails for any other reason, with "The rules could not be saved. See the Shoko log for details." |
| `GET /pxar/users` | The Users page, also a sidebar entry. Without a stored token it answers 200 with a page that says to link Plex on the Status page first; with a token but no server address, that no server is chosen yet. Neither page has a form, and Plex is not asked. |
| `POST /pxar/users` | Without a stored token and server address it redirects to the Status page. Otherwise saves the pairs, then redirects to `/pxar?saved=users`. 400 with the reason when the form is refused (see the Users page below) or Shoko refuses the rules, 502 when Plex fails, 500 for any other failure. Nothing is saved in any of these cases. |
| `POST /pxar/run` | With `apply=true` or `apply=false` in the query: queues a full run with source `web_ui` and redirects to the Status page with a notice (queued, already waiting, or queue full). Any other `apply`: 400. |
| `GET /pxar/runs` | The stored runs. |
| `GET /pxar/runs/{runId}` | One run's rows, with filters for rule, status and reason and a text search. |
| `GET /pxar/runs/{runId}/csv` | The filtered rows as a CSV download. |
| `GET /pxar/reported` | The Reported page. |
| `GET /pxar/ledger` | The ledger rows, newest first, in pages of 100 by default and at most 500 (`page` and `pageSize` in the query). 503 with an explanation when the ledger can't be opened. |
| `POST /pxar/link/start` | Starts a sign-in request (a PIN) and redirects to the pending page. |
| `GET /pxar/link/pending` | The pending page. With nothing pending it redirects to the server picker when a token is stored, and otherwise says the request expired. |
| `POST /pxar/link/check` | Completes the PIN named in the form's hidden `pin` field (section 6). |
| `GET /pxar/link/servers` | The server picker. Without a stored token it redirects to the Status page. |
| `POST /pxar/link/server` | Saves the address in the form field `uri` after the checks of the server picker below, then redirects to the library picker. |
| `GET /pxar/link/sections` | The library picker. Without a stored token and server address it redirects to the Status page. |
| `POST /pxar/link/sections` | Saves the ticked libraries (form field `section`), which also confirms them (section 4), and redirects to the Status page. The form field `server` must equal the current `PlexUrl`; otherwise the answer is 400 and nothing is saved. |
| `GET /pxar/link/unlink` | The unlink confirmation page. With no token stored it redirects to the Status page. |
| `POST /pxar/link/unlink` | Removes the stored token and server address, signs the token out at plex.tv (section 6), and redirects to the Status page with a notice that says how the sign-out went. |

There is no `GET /pxar/link/check`: checking a link stores a token, so it is a POST only.

Pages:

- Status. Four summary tiles (Plex, AniDB MyList, last run, next automatic run). A Plex section: whether a token is stored, the server, the libraries, the path map size, the Shoko user, "Synced users" (the owner plus every stored pair, those left out included) and, when there are any, the library notes (below) and the paired users the last run left out with the reason, with the links to change them ("Pair users" opens the Users page). A Webhook token panel: whether a token is set (with none: "Webhook disabled. `/pxar/trigger` accepts only a Shoko admin API key."), a "Generate new token" link to the confirmation page, and the settings to paste into Tautulli (URL `<address>/pxar/trigger`, POST, header `{"X-Pxar-Token": "<token>"}`, data `{"rating_key": "{rating_key}", "account_id": "{user_id}"}`, also when there are no pairs) and Plex (`<address>/pxar/webhook/plex?token=<token>`), with `<address>` the scheme and host of the request and `YOUR_WEBHOOK_TOKEN` where the token goes, plus a note that Tautulli's Test Notifications sends the dialog's own header and data fields and that a test with empty data queues a full apply run. That answer has a "Copy" button for the new token: a fixed inline script, allowed only in that answer by `script-src` with its SHA-256 hash, that uses the clipboard API on HTTPS or localhost and selects the text and copies it otherwise. The button is `hidden` until the script runs, and the token selects as a whole on one click. Every other `/pxar` page runs no script. The stored token is never shown again, and the token appears only in the answer that generates it: in no log line, report, `/pxar/healthz` or run API body, or redirect. An "AniDB MyList" line that shows the snapshot state of the last run (`ok`, `stale`, `unavailable`, or not known yet when there is no last run to read it from), with what to do about a stale or unavailable one. A Rules panel: the re-watch rule and the path map rows (plus an empty row to add one), saved with "Save rules". A "Resume positions" panel: with the setting off, one line that says where to turn it on, and the ledger is not read; with it on, the number of open conflicts and the last 10 copies and conflicts of the configured Plex server and the owner's Shoko user (rating key, direction, both positions, time and result), or why the ledger can't be opened or that user can't be read. A copy shows the position that was copied and the one it replaced. When there are pairs, or copies for mapped users, a "Paired users" part follows with the last 10 of those copies since the start, newest first, for the configured Plex server (rating key, user, both positions, time and result). The user is named as on the Ledger page. It does not depend on the ledger, and it has a warning when there are pairs and no webhook token is set. A Runs section: what is running now and what started it, how many requests wait, whether the background loop runs, the poll interval in use (with a note when the setting was changed and Shoko has not been restarted), the next automatic run, and the last run with its result and counts. After a restart, when the worker has no last run in memory, the last run is read from the newest report. A notice appears above the tiles only when the stored run summaries of the last 7 days (`PxarViews.PlayTiming`, from `ReportReader.Runs()`, scoped runs included, so it survives a restart) hold at least one `deferred_not_played_yet` row from a `plex_webhook` or `trigger_token` run: "Webhooks named N items that Plex had no play for yet (M re-check runs wrote changes, K gave up). If these were watched episodes, the webhook reached the plugin before Plex recorded the play: in Tautulli, raise Watched Percent for TV Episodes to 90 or higher. A trigger that fires for an unwatched item, such as Playback Stop, is counted here too." M is the number of `recheck` runs that applied at least one write and K the number of `recheck_gave_up` rows. With no deferred row there is no notice.
- Library notes, in the row "Library notes from the last run". The library reasons of the newest report that read libraries, which is one whose snapshot was not unavailable and that no quick action started: `library_not_confirmed`, `library_unavailable`, `library_unsupported` and `library_without_match`, each once, with a "Choose libraries" link when the picker can be opened. `library_not_confirmed` is dropped as soon as every selected library is confirmed for the Plex address in the settings, without waiting for the next run. The note therefore appears only after a run of a version that syncs films.
- Problems. When the last attempt did not end well the page explains it in place: a rejected Plex token (with a link to unlink), a Plex server that did not answer or a Plex URL that redirects (each with a link to the server picker), another Plex error, a Plex address or token that changed while the run was reading (the message alone, in the Runs panel; the Plex tile stays normal), missing settings (each with the link to the step that sets it), an unavailable ledger, an unreadable ledger row, no selected library that could be read (with a link to the library picker), failed writes, or an unexpected error.
- Run controls. "Dry run (changes nothing)" is a button that queues a dry run directly. "Apply changes..." is a link to the confirmation page. That page says what apply does, the write cap, and how many writes the newest full dry run would make. When that dry run has a `library_not_confirmed` row and a selected library is still not confirmed, it adds that films of an unconfirmed movie library are counted there but not written until the libraries are saved. "Apply now" queues the run, and it is not offered while a setting is missing. While a run is active or waiting the controls are hidden and the page reloads every 10 seconds (a `<meta http-equiv="refresh">`, which no CSP directive governs), except when it answers a refused Rules save, which would lose the form, or shows a new webhook token, which would lose the token. The Rules panel says the page reloads during runs. While the worker loop is not running the page says so, shows the worker's last error, hides the controls and does not reload: nothing would drain the queue.
- Plex link. "Link with Plex" starts a PIN and shows the pending page: a link that opens the plex.tv approval page in a new tab, how many minutes are left, when the request was started, a "Check link status" button and "Start over". There is no automatic polling, because the pages run no script. A check that names a PIN other than the pending one, or none, answers 409 with "This sign-in request was replaced by a newer one. Use the newest tab or start again." while another PIN is pending; with none pending it redirects to the server picker when a token is stored and otherwise answers 410. An expired PIN answers 410 and offers to start again; a plex.tv failure answers 502 with a retry button; a PIN not approved yet redirects back to the pending page with a notice.
- Server picker. Lists the addresses plex.tv returns for the servers the account owns and marks the current one. An address is saved only if plex.tv lists it for the account and the server answers there with the stored token; otherwise the page says whether the address did not answer, redirects, or rejected the token, and saves nothing. The list marks a plain `http` address as "not encrypted"; one that is also not local has no "Use this address" button and is refused by `POST /pxar/link/server` with a 400, because the account token would cross the internet in clear text. It can still be typed in Shoko's settings.
- Library picker. Offers the `show` and `movie` libraries the server reports, with the saved ones ticked, and says how many other libraries it left out. A saved library of another type stays listed, marked "not supported", until it is unticked. When a movie library is listed, the page says that saving confirms the ticked movie libraries, that the next apply run writes their past plays, and to do a dry run first. The form carries the `PlexUrl` its list was asked from in the hidden field `server`. When that field is missing or is not exactly the current `PlexUrl`, saving is refused before Plex is asked ("This page was opened for another Plex server or an earlier version. Open the library list again."), because the ticked ids would be other libraries on another server. It is refused in the same way when `PlexUrl` changed while Plex was asked for the list the ids are checked against. Saving stores the ticked ids as `PlexSections` and `ConfirmedSections`, and the Plex address as `ConfirmedServer`. It refuses an empty selection ("Select at least one library."), an id that is not a whole number of at least 1, and a library the page does not offer.
- Users. One row per Plex account: the account with its id, a dropdown of Shoko users and the direction. The owner comes first and cannot be changed.
  - Accounts come from `GET /accounts`. An account that is not paired is listed only when its id is 2 or higher and it has a name and at least one play, which is asked with a request for one history row per account; a row that does not name the account does not count. Accounts without a name are not asked about, and the page says how many there are. A paired account is always listed, also when Plex no longer lists it.
  - Shoko's AniDB user and the owner's Shoko user are not offered, and the page says why.
  - A pair whose Shoko user is gone, or is now one of those two, is marked "left out" with the reason, and its user stays in the dropdown as "(not available)". Saving checks every pair, so nothing on the page can be saved until that pair is changed or set to "not synced".
  - A save is refused when any pair the form showed is stored differently by then, because the page is out of date. An account whose choice in the form is already what is stored does not count, so sending the same form twice works. The form carries the shown values in hidden fields, and the comparison, the checks and the save are one step. A save is also refused when a Shoko user is chosen twice, and when a Shoko user is chosen for an account that is neither paired nor listed by Plex.
  - A stored pair that the form does not name is kept. Pairs keep their order, new ones go last, and each pair takes the name Plex gives the account at that moment, if it gives one.
  - When Plex or Shoko's users cannot be read, the page says so and shows the saved pairs without a form. When Plex fails during a save, nothing is saved and the failure page also links back to the Users page.
- Unlink. `GET /pxar/link/unlink` asks for confirmation; the POST removes the stored token and server address and forgets a pending PIN. The library choices and the user pairs are kept, also when another server, which may use different account ids, is chosen afterwards. The token is then signed out at plex.tv, and the Status page says which happened: it was signed out, it could not be and the "Shoko Plex Reconciler" device should be removed by hand in the Plex account, or no token was stored. The confirmation page says the token is signed out at plex.tv and that a token typed in by hand is signed out as well. With pairs stored, the notice after the libraries are saved later asks to check the pairs if another server was chosen.
- Failed saves. A settings save that fails on a link page or the Users page (completing a link, the server, the libraries, the pairs, the unlink) answers with the plugin's own page: 400 with Shoko's message when Shoko refused the values, otherwise 500 pointing at the Shoko log. The log names the failure by its type alone.
- Runs. Each stored run with its mode, what started it, snapshot state and counts; one run's rows with labels beside the wire values and a legend for the rules, results and reasons that occur. A "User" column names the mapped user as the report does, or "owner", and the text search finds the owner's rows by that word.
- Reported. The reported R3, R4 and R5 rows of the latest full run whose snapshot was not unavailable, counted per rule and reason, highest count first except that `film_not_in_shoko` is always last, with "Not in Shoko. Expected for films that aren't anime." next to the reason, with the change against the previous such run of the same mode (dry run against dry run, apply against apply; a dry run and an apply run a minute apart list the same items, so comparing across modes would show no change). Reasons that dropped to zero stay listed. The counts are totals over all users, and a "Users" column says whose rows they are.
- Ledger. The writes, with a "User" column: "owner", or the name the row's account is paired under now, by the same rule as in reports, or its id when it is no longer paired.

## 9. Delivery history

The plugin was built in five phases. Their specifications are in `specs/`.

1. Scaffold and domain port: the project layout from `ShokoAnime/Plugin-Template`, and `Models`, `MyListIndex`, `PathMatcher`, `ReconcilePlanner`, `LedgerStore` and `ReportWriter` ported from PXAR with their tests (`specs/phase-1-domain-port.md`).
2. Shoko adapters and worker: `ShokoSnapshotReader`, `ShokoWatchWriter`, `PlexClient`, `ReconcileRunner`, `ReconcileWorker` and the plugin entry point (`specs/phase-2-adapters-worker.md`).
3. Plex link and HTTP triggers: `PlexOAuthClient` and the `/pxar/auth/plex`, `/pxar/webhook/plex`, `/pxar/trigger` and `/pxar/healthz` routes.
4. Settings and admin UI: the settings attributes and the `/pxar` pages.
5. Packaging: the .NET CI job and the release workflow. A live smoke test in a Shoko 6 instance was planned for this phase; the repository holds no record of one.

Later changes:

- `specs/shoko6-releaseinfo-audit.md`: reading the AniDB file id from Shoko 6 release info, and locations without a path.
- `specs/audit-a1-core.md` to `specs/audit-f-review-fixes.md`: fixes from a code audit across the planner, runner, Plex clients, storage, JSON API, worker and admin UI, and (`specs/audit-c-ci-guardrails.md`) the CI gates, the guardrail script and the release workflow.
- `0.1.0-rc.2`, without a specification: `PathMapEntry` got a `[Key]`, and the SQLite provider became a compile-only reference.
- `specs/embedded-admin-session.md` (`0.1.0-rc.3`): the `/pxar/session` sign-in and the `pxar_session` cookie, so the admin pages work inside Shoko's Web UI.
- `specs/admin-ui-theme.md` and `specs/native-shoko-integration.md` (`0.1.0-rc.4`): the pages in the look of Shoko's Web UI, Apply and Preview as scheduled actions, `ReconcileRules`, and one sidebar page per admin page.
- `specs/plugin-card-branding.md` (`0.1.0-rc.4`): the description and images in Shoko's plugin list.
- `specs/pxar-ledger-import.md` (`0.1.0-rc.5`): importing the PXAR container's ledger at start.
- `specs/rule-r3-rename.md` (`0.1.0-rc.6`): rule `R2b` renamed to `R3`; older ledgers and reports still read.
- `specs/startup-wait-and-webhook-token.md` (`0.1.0-rc.6`): the worker waits for Shoko to start and retries a run that finds the database not ready; the Webhook token panel and `POST /pxar/webhook-token`.
- `specs/audit-g-review-fixes.md` (`0.1.0-rc.6`): fixes from a whole-plugin review.
  - Runs: R1 marks stay on the server the run read from (`plex_server_changed`); a scheduled action fails when its run did not end `ok`; the queue is emptied and closed in one step after a failed start-up; an undefined re-watch rule is refused; a failed video listing ends the run as `snapshot_unavailable`; Shoko's dates are read by kind.
  - Plex and web: the saved server address is cleared with the account; plain `http` addresses are marked and remote ones refused; both HTTP clients cap their responses; the Plex URL, token and client identifier are checked before a request; the PIN deadline prefers `expiresIn`; the same-origin check compares the scheme over HTTPS; the session cookie is `Secure` behind a TLS proxy; settings failures on the webhook, trigger and link routes are answered, not thrown.
  - Storage and planner: report pruning works a run at a time; a video with several locations is planned once; two ledger indexes were added; paths are compared in Unicode form C.
  - Second round: an unlink signs the token out at plex.tv (not verified against a real account); an expired session gets the sign-in page or a 401 page; `TriggerQueue` and `PxarLedgerImporter` were split out and `PlexClient` got a single send method.
- `specs/rc7-recheck-lossy-mylist-quick-actions.md` (`0.1.0-rc.7`): a multi-episode file the cached MyList only partly holds is reported (`snapshot_incomplete_multi_episode`) instead of written, and runs record how many MyList rows and lists they read; a webhook run that finds an item Plex has not recorded as played re-checks it after 90 s, 2 min and 5 min (source `recheck`), with a Status page notice; "Sync with Plex" quick actions on a series, an episode and a file (source `quick_action`, scope `Eids`).
- `specs/multi-user-mapping.md` (`0.1.0-rc.8`): other Plex accounts paired with their own Shoko users, synced from Plex to Shoko only; the Users page, the `user` report column, two ledger columns, and `account_id` on the trigger. The checks on a live server listed in that spec are still open.
- `0.1.0-rc.8`, without a specification:
  - Fixes in the Plex owner's sync: several re-watches of one episode are saved oldest first; a run stops when the Plex address or token changes while it reads; text in a paged Plex list that can't be read is a Plex error, not a crash.
  - The assembly version carries the release candidate number (`0.1.0-rc.8` is `0.1.0.8`). Shoko and `shoko-build` read only that version. Before, every candidate was `0.1.0` on the Dev channel, so Shoko offered no update and kept the old files when a newer candidate was installed over an older one from the repository. Shoko 6.0.0 compares without the channel and ranks the old `0.1.0` above `0.1.0.8`; 6.0.1 does not. The README says what to do there.
- `specs/movie-libraries.md` (`0.1.0-rc.9`): selected movie libraries are read and their films synced like episodes; a movie library ticked earlier is not written for until the library picker is saved; films Shoko does not know are reported as `film_not_in_shoko`, and library rows say what was left out or held back. The checks on a live server listed in that spec are still open.
- `0.1.0-rc.9`, without a specification: a later re-watch waits until the earlier one of the same person and episode is written, also when a run covers only the later one (section 5.4).
- `specs/resume-position.md` (`0.1.0-rc.10`): resume positions of the Plex owner between Plex and Shoko, in full runs and soon after a save in Shoko or a pause or stop in Plex, and those of mapped users from Plex to Shoko. Checks 4 to 6 on a live server listed in that spec are still open.
- `specs/shoko-watch-trigger.md` (`0.1.0-rc.11`): "Run when Shoko marks a file watched" now waits until Shoko's MyList shows the watch, reacts only to a new watch of the AniDB user, and ignores the position saves of a watch it has seen.
- `specs/users-sidebar-and-snapshot-setting.md` (`0.1.0-rc.11`): Users as a fifth sidebar entry, what the Users page says before Plex is set up, and the removal of `SnapshotMaxAgeHours`.
