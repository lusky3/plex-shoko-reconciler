# Implementation Plan: `Shoko.Plugin.PlexReconciler` (PXAR as an Official Shoko 6 Plugin)

## 1. Goal & Scope

Convert **PXAR (`plex-anidb-reconciler`)** from a standalone Python 3.14 Docker container into an official **Shoko Server 6 (`.NET 10`) plugin** built on `ShokoAnime/Plugin-Template` and `Shoko.Abstractions`.

The plugin must preserve **all** of PXAR's reconciliation semantics and safety guarantees while making the Shoko/AniDB side native in-process, adding **Plex OAuth PIN linking**, exposing **settings in Shoko's Settings UI**, embedding **PXAR's read-only Web UI** inside Shoko's Web UI (`PluginPage`), and maintaining full compatibility with both **Plex (Plex Pass webhooks)** and **Tautulli** (`/trigger`).

### Non-Goals

- Shoko 5.x compatibility (`Shoko.Abstractions` v6 / `.NET 10` targets Shoko 6+).
- Coupling to `Shoko.Server` internals or `Shoko.Plugin.LegacyPlex` (the plugin uses `Shoko.Abstractions` only and implements its own Plex OAuth PIN flow).
- Marking anything unwatched in Plex or AniDB, or overwriting an existing AniDB/Shoko watched timestamp.

---

## 2. Repository & Project Layout

Initialize from `ShokoAnime/Plugin-Template`:

``` text
Shoko.Plugin.PlexReconciler/
├── .config/dotnet-tools.json
├── .github/workflows/release.yml       # Plugin-Template release workflow -> metadata branch
├── global.json
├── manifest.json                       # Matching GUID with Plugin.ID
├── Shoko.Plugin.PlexReconciler.slnx
└── source/
    ├── Shoko.Plugin.PlexReconciler/
    │   ├── Shoko.Plugin.PlexReconciler.csproj   # net10.0, Shoko.Abstractions, Shoko.BuildTools.Targets, Microsoft.Data.Sqlite
    │   ├── Plugin.cs                            # IPlugin<PlexReconcilerConfig>, IPluginServiceRegistration, IPluginApplicationRegistration
    │   ├── Config/
    │   │   └── PlexReconcilerConfig.cs          # IPluginConfiguration, IVisibleConfiguration
    │   ├── Domain/
    │   │   ├── Models.cs                        # MyListSnapshotEntry, ShokoVideoEntry, PlexItem, Action, Outcome, RunMeta, etc.
    │   │   ├── PathMatcher.cs                   # PATH_MAP prefix-boundary matching + dirname/filename fallback
    │   │   └── ReconcilePlanner.cs              # Pure decision engine (R1, R2, R2b, R4, WatchState)
    │   ├── Plex/
    │   │   ├── PlexClient.cs                    # Plex HTTP API (/library/sections, /all, /history/all, /:/scrobble)
    │   │   └── PlexOAuthClient.cs               # plex.tv/api/v2/pins & plex.tv/api/v2/resources
    │   ├── Shoko/
    │   │   ├── ShokoSnapshotReader.cs           # IVideoService + IMylistService adapter
    │   │   └── ShokoWatchWriter.cs              # IUserDataService read/write adapter
    │   ├── Storage/
    │   │   ├── LedgerStore.cs                   # SQLite ledger (pending R1 rows, before/after audit JSON)
    │   │   └── ReportWriter.cs                  # Atomic .json + .csv + .html reports + pruning
    │   ├── Runtime/
    │   │   ├── ReconcileRunner.cs               # Plan / Apply orchestration, MaxWrites, pre-write re-checks
    │   │   └── ReconcileWorker.cs               # BackgroundService (PeriodicTimer + Channel<TriggerRequest> + VideoUserDataSaved)
    │   └── Web/
    │       ├── PxarEndpoints.cs                 # Minimal API / controller routes under /pxar/*
    │       └── PxarHtmlRenderer.cs              # Server-rendered HTML pages (Status, Runs, Reported, Ledger)
    └── Shoko.Plugin.PlexReconciler.Tests/
        ├── Shoko.Plugin.PlexReconciler.Tests.csproj   # xUnit, Moq
        ├── PathMatcherTests.cs
        ├── ReconcilePlannerTests.cs
        ├── LedgerStoreTests.cs
        ├── ReportWriterTests.cs
        ├── PlexClientTests.cs
        ├── PlexOAuthClientTests.cs
        ├── ReconcileRunnerTests.cs
        ├── ScenarioTests.cs
        └── WebEndpointsTests.cs
```

---

## 3. Plugin Entrypoint & Shoko DI / Lifecycle

### `Plugin.cs`

Implements:

- `IPlugin<PlexReconcilerConfig>`
- `IPluginServiceRegistration`
- `IPluginApplicationRegistration`

Key requirements from `Shoko.Abstractions`:

- `Plugin` must have a **public parameterless constructor** (Shoko instantiates it twice during discovery/load).
- `ID` (`Guid`) must match `manifest.json`.
- `Name`: `"Plex AniDB Reconciler"`.
- `EmbeddedIconResourceName` / `EmbeddedThumbnailResourceName`: optional embedded SVG/PNG resources.
- `IPluginServiceRegistration.RegisterServices(IServiceCollection services, IApplicationPaths paths)`:
  - Register `PluginPaths<Plugin>` (or use `applicationPaths` + `IPluginManager` to resolve `<Data>/plugins/<PluginId>/`).
  - Register `HttpClient`s via `IHttpClientFactory` (`PlexClient`, `PlexOAuthClient`) with separate timeouts:
    - Planning reads: `60s`
    - Write path (`/:/scrobble`): `25s`
  - Register singletons: `LedgerStore`, `ReportWriter`, `ShokoSnapshotReader`, `ShokoWatchWriter`, `ReconcileRunner`, `ReconcileWorker` (and `IHostedService` forwarding to `ReconcileWorker`).
- `Setup(IServiceProvider sp)`:
  - Subscribe to `IUserDataService.VideoUserDataSaved` if `EnableR1EventTrigger` is enabled, queuing a `TriggerRequest` into `ReconcileWorker` when a video is marked watched in Shoko.
- `IPluginApplicationRegistration.RegisterServices(IApplicationBuilder app, IApplicationPaths paths)`:
  - Map `/pxar/*` endpoints (see Section 6).
- `GetPages()`:
  - Return a single `PluginPage`:

    ``` csharp
    new PluginPage
    {
        Name = "Plex Reconciler",
        Url = "/pxar",
        CanEmbed = true,
        Visibility = PluginPageVisibility.Admin,
    }
    ```

---

## 4. Configuration (`PlexReconcilerConfig`)

Implements `IPluginConfiguration, IVisibleConfiguration` so Shoko renders it natively in the Settings UI.

| Property               | Type                               | Default                   | Purpose                                                                                                     |
| ---------------------- | ---------------------------------- | ------------------------- | ----------------------------------------------------------------------------------------------------------- |
| `PlexUrl`              | `string`                           | `""`                      | Base URL of Plex Media Server (e.g. `http://plex:32400`). Set via OAuth discovery or manually.              |
| `PlexToken`            | `string`                           | `""`                      | Plex X-Plex-Token (secret/masked in UI, never logged). Set via OAuth PIN flow or manually.                  |
| `PlexClientIdentifier` | `string`                           | auto-generated GUID       | Persistent `X-Plex-Client-Identifier` for `plex.tv` OAuth & Plex API headers.                               |
| `PlexSections`         | `List<int>`                        | `[]`                      | Plex library section IDs containing anime (must be `>= 1`).                                                 |
| `PathMap`              | `List<PathMapEntry>`               | `[]`                      | Ordered `(PlexPrefix, ShokoPrefix)` pairs; longest prefix on path-component boundary wins.                  |
| `R2bPolicy`            | `R2bPolicy` (`Record` \| `Ignore`) | `Record`                  | Whether re-watching a newer release records its own AniDB watch date (`Record`) or only reports (`Ignore`). |
| `SnapshotMaxAgeHours`  | `int`                              | `26`                      | Max age of Shoko's `IMylistService` cache (`LastFetchedAt`) before `R2`/`R2b` gate as `stale_snapshot`.     |
| `MaxWrites`            | `int`                              | `500`                     | Maximum write actions (`R1` + `R2` + `R2b`) executed per `apply` run.                                       |
| `PollMinutes`          | `int`                              | `15`                      | Background full-run interval (`0` disables periodic polling if webhook-only).                               |
| `EnableR1EventTrigger` | `bool`                             | `true`                    | Queue a run when `IUserDataService.VideoUserDataSaved` fires in Shoko.                                      |
| `WebhookToken`         | `string`                           | auto-generated random hex | Optional shared query secret (`?token=...`) for unauthenticated Plex Pass webhooks and Tautulli triggers.   |
| `ShokoUserId`          | `int?`                             | `null`                    | Shoko user ID whose `UserData` is read/written (defaults to primary/first admin user if null).              |

---

## 5. Core Reconciliation Engine & Native Shoko Integration

### 5.1 Native Shoko Reads (`ShokoSnapshotReader`)

Replaces `shoko.py`, `shoko_index.json`, and `mylist.py` (`mylist.json.br`):

- **Files (`IVideoService`):**
  - Enumerate all Shoko videos (`IVideo`) and their files (`IVideoFile`).
  - Extract:
    - `VideoId` (Shoko internal file/video ID)
    - `AniDBFileId` (`fid`, from `StoredReleaseInfo` / AniDB release URI; `null` if unrecognised)
    - `EpisodeIds` (`eids`, AniDB episode IDs linked in Shoko)
    - `ManualLink` (`bool`, true if manually linked / non-ED2K-matched)
    - `AbsolutePaths` (`IReadOnlyList<string>`)
    - `CreatedAt` (`DateTimeOffset?`, Shoko import timestamp)
    - `AnimeId` (`aid`) & `ReleaseGroup` (report-only)
- **MyList (`IMylistService`):**
  - Call `await mylistService.GetEntriesAsync(MylistFetchMode.Auto, ct)` to get `IReadOnlyList<MylistEntry>`.
  - Build `MyListIndex`:
    - `AllFids`: all `FileID != 0`
    - `WatchedFids`: `FileID != 0` where `entry.IsViewed || entry.ViewedAt is not null`
    - `WatchedEids`: `EpisodeID != 0` where `entry.IsViewed || entry.ViewedAt is not null`
    - `ViewsByEid`: `Dictionary<int, List<DateTimeOffset>>` for entries with `ViewedAt != null`
    - `FidToEids`: `Dictionary<int, HashSet<int>>`
    - `FileStates`: `Dictionary<int, MyListFileState>` (`State.ToString()`, max `ViewedAt`, `AnimeID`)
  - **Freshness:** Compare `now - mylistCache.LastFetchedAt` (or expose freshness via `IMylistService` / `MylistCache.LastFetchedAt`) against `SnapshotMaxAgeHours`. If never fetched or older than `SnapshotMaxAgeHours`, `snapshotFresh = false` (`stale_snapshot` gates `R2`/`R2b`).

### 5.2 Path Matching (`PathMatcher`)

Exact port of PXAR's `paths.py`:

1. Normalize path separators / trailing slashes; match longest `PlexPrefix` on a **path-component boundary** (`path == prefix` or `path.StartsWith(prefix + "/")`).
2. Exact lookup against Shoko `AbsolutePaths` → `Match(file, matchedShokoPath)`.
3. Fallback lookup by `(parentDirName, fileName)` (case-insensitive) → `Match(file, matchedShokoPath: null)` → planner emits `R4 fallback_match` (never writes).
4. Multiple distinct `VideoId`s matching the same path → `Ambiguous` → planner emits `R4 ambiguous_path` (never writes).
5. No match → `null` → planner emits `R4 no_shoko_match`.

### 5.3 Decision Engine (`ReconcilePlanner`)

Pure, side-effect-free port of PXAR's `rules.py`:

- **Pre-checks per Plex item:**
  - Any path unmatched → `R4 no_shoko_match`
  - Any path ambiguous → `R4 ambiguous_path`
  - Any fallback match → `R4 fallback_match`
  - Missing `fid` → `R4 unrecognised`
  - `ManualLink == true` → `R4 manual_link`
  - No `eids` → `R4 no_episodes`
  - `eid_mismatch` (AniDB `MyListIndex.EidsForFid(fid)` non-empty and `!= Shoko eids`) → `R4 eid_mismatch` (blocks all writes including R1 for that item).
- **R1 (AniDB → Plex):**
  - Unwatched Plex item (`viewCount == 0` and no history):
    - All `eids` in `WatchState.WatchedEids` → `MARK_PLEX_PLAYED` (`R1`, `anidb_episode_watched`).
    - Some `eids` watched → `R4 partial_episode`.
- **R2 / R2b (Plex → Shoko):**
  - Watched Plex item with multiple distinct Shoko files → `R4 multi_version`.
  - File `fid` already watched in `WatchState` → no action.
  - File `fid` not in `MyListIndex` → `R4 not_in_snapshot`.
  - **R2** (none of `eids` watched in `WatchState`):
    - Use `min(plays)` from Plex history; if no history:
      - If `ratingKey` is in `ledger.R1MarkedKeys()` → `R4 plex_marked_by_reconciler`.
      - Else use `item.LastViewedAt`; require `CreatedAt != null` (`R4 unknown_file_age`) and `when >= CreatedAt` (`R4 predates_file`).
    - Require `snapshotFresh` (`R4 stale_snapshot`).
    - Emit `SET_FILE_WATCHED` (`R2`, `new_watch`).
  - **R2b** (all `eids` watched in `WatchState`):
    - Require `CreatedAt != null` (`R2b unknown_file_age`).
    - Require `R2bPolicy == Record` (`R2b ignore_policy`).
    - **Undated watch guard:** `WatchState.MaxWatch(eids)` returns `null` if **any** watched episode in `eids` lacks a `ViewedAt` timestamp in `MyListIndex` (blocks mixed dated/undated R2b writes).
    - Filter `plays` to `t > cutoff && t > CreatedAt`; if empty → `R2b no_playback`.
    - Require `snapshotFresh` (`R2b stale_snapshot`).
    - If >1 planned R2 prerequisites → `R2b multiple_prerequisites`.
    - Emit `SET_FILE_WATCHED` (`R2b`, `rewatch_new_release`, `depends_on_file_id`).
- **Two-pass planning:** Pass 1 collects R2s into `WatchState` so Pass 2 sees them as prerequisites for R2b; shared files across multiple Plex items merge to the earliest `when` and carry `sourceRatingKeys`.

### 5.4 Write Execution & Safety (`ReconcileRunner` + `ShokoWatchWriter`)

- **R1 execution (Plex scrobble):**
  1. Insert `pending` row in `LedgerStore` *before* calling `PlexClient.MarkPlayed(ratingKey)`.
  2. Call Plex `/:/scrobble?identifier=com.plexapp.plugins.library&key={ratingKey}`.
  3. Update ledger row to `applied` or `failed` (failed/pending R1 rows remain in `R1MarkedKeys()` forever so `LastViewedAt` can never leak back to AniDB).
- **R2 / R2b execution (Shoko native write):**
  1. Re-fetch `IVideo` from `IVideoService` and verify `fid`, `eids`, `!ManualLink`, and `matchedShokoPath` still match; otherwise fail with `shoko_changed`.
  2. Read `IUserDataService.GetVideoUserData(video, user)`: if `LastPlayedAt != null` or `PlaybackCount > 0`, skip with `shoko_already_watched` (never overwrite).
  3. Call `IUserDataService.SaveVideoUserData(...)` with `LastPlayedAt = when.UtcDateTime` (truncated to whole seconds).
  4. Record `applied` or `failed` in `LedgerStore` with `before` (`anidb_state`, `anidb_viewdate`, `plex_view_count`, `shoko_last_watched_at`, `shoko_watched_count`) and `after`.

---

## 6. Plex OAuth PIN Flow

Implemented in `PlexOAuthClient` and exposed to the admin UI:

- **`POST /pxar/auth/plex/start`:**
  - Generates `PlexClientIdentifier` if empty and persists it.
  - Calls `POST https://plex.tv/api/v2/pins?strong=true` with headers:
    - `Accept: application/json`
    - `X-Plex-Product: Shoko Plex Reconciler`
    - `X-Plex-Client-Identifier: <id>`
  - Returns `{ pinId, code, authUrl }` where `authUrl` is `https://app.plex.tv/auth#?clientID=<id>&code=<code>&context%5Bdevice%5D%5Bproduct%5D=Shoko%20Plex%20Reconciler`.
- **`GET /pxar/auth/plex/poll?pinId=<id>`:**
  - Calls `GET https://plex.tv/api/v2/pins/{pinId}` with `X-Plex-Client-Identifier`.
  - When `authToken` is non-empty, saves `PlexToken` into `PlexReconcilerConfig` and returns `{ linked: true }`.
- **`GET /pxar/auth/plex/resources`:**
  - Calls `GET https://plex.tv/api/v2/resources?includeHttps=1&includeRelay=1` with `X-Plex-Token`.
  - Filters `provides.Contains("server")` and returns server connections (`name`, `uri`, `local`) so the admin can pick `PlexUrl` and test `/library/sections` to select `PlexSections`.
- **`POST /pxar/auth/plex/unlink`:**
  - Clears `PlexToken` from `PlexReconcilerConfig`.

---

## 7. Webhooks & Triggers (Plex Pass + Tautulli)

Mounted via `IPluginApplicationRegistration`:

1. **`POST /pxar/webhook/plex` (Plex Pass Webhook):**
   - Validates optional `?token=<WebhookToken>` if configured (constant-time compare).
   - Parses `multipart/form-data` field `payload` (JSON).
   - Checks `event == "media.scrobble"`. (Other events like `media.play`, `media.pause`, `media.rate` return `202 Accepted` / ignored.)
   - Extracts `Metadata.ratingKey` and `Metadata.librarySectionID`.
   - If `PlexSections` is non-empty and `librarySectionID` is not in `PlexSections`, ignores and returns `202`.
   - Enqueues scoped `TriggerRequest(RatingKeys: [ratingKey], Apply: true, Source: "plex_webhook")` onto `ReconcileWorker` and returns `202 Accepted`.
2. **`POST /pxar/trigger` (Tautulli Compatibility):**
   - Preserves PXAR's existing Tautulli contract:
     - Accepts `?rating_key=...` (repeatable query parameter) and/or JSON body `{"rating_key": ...}` / `{"rating_keys": [...]}`.
     - Empty `rating_key` triggers a full run; otherwise scoped to those `rating_key`s.
   - Auth: accepts Shoko's standard `apikey` header/query **or** `?token=<WebhookToken>`.
   - Returns `202 Accepted` with `{ queued: true, scope }`.
3. **`GET /pxar/healthz`:**
   - Returns `200 OK` (or `503 Service Unavailable`) with JSON `{ status, loop, snapshot, lastRun, failedRuns, unhealthy }`, matching PXAR's existing health semantics.

---

## 8. Embedded Web UI (`/pxar/*`)

Served via `IPluginApplicationRegistration` with Shoko `[Authorize(Policy = "Admin")]` (so only Shoko admins can access it; no `UI_TOKEN` or separate port needed). Response headers set `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'self'` so Shoko's Web UI can embed `/pxar` in an iframe (`CanEmbed = true`).

### Pages & Endpoints

- **`GET /pxar` (Status):**
  - Plex connection & OAuth status (Link with Plex button → opens `authUrl`, polls `pinId`, then offers Server + Section picker; plus Unlink).
  - Shoko MyList freshness (`LastFetchedAt`), worker loop state, next scheduled run, last run summary.
  - Manual action buttons: `POST /pxar/run?apply=false` (**Run Plan**) and `POST /pxar/run?apply=true` (**Run Apply**).
- **`GET /pxar/runs` & `GET /pxar/runs/{runId}` & `GET /pxar/runs/{runId}/csv`:**
  - Lists all runs from `reports/*.json` (mode `plan`/`apply`, scope, snapshot state, counts).
  - Per-run detail table with filters (`rule`, `status`, `reason`, search) and CSV download.
- **`GET /pxar/reported`:**
  - Latest full run's `R4` and `R2b` reported items grouped by `reason`, showing counts and delta vs. the previous full run (including reasons that dropped to `0`).
- **`GET /pxar/ledger`:**
  - Paginated view of `LedgerStore` rows with `rule`, `status`, `rating_key`, `file_id`, `fid`, `when`, and `before`/`after` JSON audit state.

---

## 9. Phased Delivery & Verification Plan

1. **Phase 1 — Project Scaffold & Pure Domain Port**
   - Create `Shoko.Plugin.PlexReconciler` from `Plugin-Template`.
   - Port `Models`, `PathMatcher`, `ReconcilePlanner`, `LedgerStore`, and `ReportWriter`.
   - **Verify:** Port all PXAR unit & scenario tests (`PathMatcherTests`, `ReconcilePlannerTests`, `LedgerStoreTests`, `ReportWriterTests`, `ScenarioTests`) to xUnit and achieve 100% pass.
2. **Phase 2 — Shoko Native Adapters & Worker**
   - Implement `ShokoSnapshotReader` (`IVideoService`, `IMylistService`), `ShokoWatchWriter` (`IUserDataService`), `PlexClient`, `ReconcileRunner`, and `ReconcileWorker`.
   - **Verify:** Unit test `ReconcileRunner` with mocked `IVideoService`, `IMylistService`, `IUserDataService`, and `HttpMessageHandler` (covering `shoko_changed`, `shoko_already_watched`, `pending` R1 rows, `MaxWrites`, graceful shutdown).
3. **Phase 3 — Plex OAuth PIN Flow & Webhook/Tautulli Endpoints**
   - Implement `PlexOAuthClient`, `/pxar/auth/plex/*`, `/pxar/webhook/plex`, `/pxar/trigger`, and `/pxar/healthz`.
   - **Verify:** Integration tests via `WebApplicationFactory` / `TestServer` covering Plex OAuth PIN polling, Plex Pass `multipart/form-data` `media.scrobble` parsing, Tautulli `/trigger` compatibility, and auth/token checks.
4. **Phase 4 — Integrated Settings & Embedded Web UI**
   - Implement `PlexReconcilerConfig` UI attributes and `PxarHtmlRenderer` for Status, Runs, Reported, and Ledger pages with `frame-ancestors 'self'`.
   - **Verify:** Endpoint tests verifying HTML escaping, CSV formula-guard stripping in UI, filter queries, and admin authorization.
5. **Phase 5 — Packaging & Live Smoke Test in Shoko 6**
   - `dotnet build -c Release`, install into a Shoko 6 test instance's `plugins/` directory.
   - Verify: plugin loads without errors, Settings UI renders `PlexReconcilerConfig`, `PluginPage` embeds cleanly in Shoko's Web UI, Plex OAuth PIN links and discovers servers/sections, `Plan` produces expected reports, and Plex Pass webhook + Tautulli `/trigger` both queue scoped `Apply` runs.
