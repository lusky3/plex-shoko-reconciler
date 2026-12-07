# Shoko 6 ReleaseInfo API Audit and Adapter Hardening (LUS-21)

## Background

In Shoko Server 6, file recognition moved from the legacy `AniDB_File` model (`includeDataFrom=AniDB` / `raw["AniDB"]["ID"]` in REST v3) to the generic release-provider system (`StoredReleaseInfo` / `IReleaseInfo`, returned on REST v3 only when `include=ReleaseInfo` is passed).

`Shoko.Plugin.PlexReconciler` runs in-process against `Shoko.Abstractions` (`IVideoService`, `IMylistService`, `IUserDataService`) rather than calling the REST v3 API, and already reads `IVideo.ReleaseInfo`. However, auditing our adapters directly against `ShokoAnime/ShokoServer` (`AnidbReleaseProvider`, `StoredReleaseInfo`, `MylistService`, `VideoLocal`, `VideoLocal_Place`, and `UserDataService`) identified concrete contract gaps in `ShokoSnapshotReader` and its test coverage:

1. **Authoritative AniDB file ID location (`ReleaseURI` vs `ID`):**
   - `AnidbReleaseProvider` sets `ProviderName = "AniDB"`, `ID = "anidb://<ED2K>+<FileSize>"`, and `ReleaseURI = "https://anidb.net/file/<FileID>"`.
   - `ShokoAdapterTests` previously mocked `IReleaseInfo.ID = "123"` with `ReleaseURI = null`, leaving the real Shoko 6 shape untested.
   - `ShokoSnapshotReader.AniDbFileId` previously split `ReleaseURI` blindly on `/`, `?`, and `=`, which could misparse non-file AniDB URLs (such as `https://anidb.net/anime/12345`) as a file ID and failed on valid file URLs containing a query string or fragment.
2. **Compound and third-party release providers:**
   - Shoko Server supports `+`-delimited compound `ProviderName` values (`StoredReleaseInfo.HasProviderName`) and treats any release whose `ReleaseURI` names an AniDB file (`https://anidb.net/file/<FileID>`) as having an AniDB file entry (`MylistService.cs`).
   - `ShokoSnapshotReader.AniDbFileId` previously rejected any `ProviderName` not strictly equal to `"AniDB"`.
3. **Pathless `IVideoFile` locations:**
   - `VideoLocal_Place` explicitly throws `NullReferenceException` from `IVideoFile.Path` when a location's managed folder was deleted while its database record remained (documented on `IVideoFile.Path`).
   - `ShokoSnapshotReader.ToEntry` previously called `file.Path` directly without guarding against `NullReferenceException`, allowing one orphaned location to abort an entire reconciliation run.
4. **Empty release group strings:**
   - `AnidbReleaseProvider` populates empty `Name`/`ShortName` strings when group metadata is missing. `ShokoSnapshotReader.ToEntry` previously emitted `""` instead of `null`.

## Scope

- `source/Shoko.Plugin.PlexReconciler/Shoko/ShokoSnapshotReader.cs`
- `source/Shoko.Plugin.PlexReconciler.Tests/ShokoAdapterTests.cs`

No changes are required to `ShokoWatchWriter`, `Plugin`, `IMylistService` usage, or `ReconcilePlanner`:

- `IUserDataService.SaveVideoUserData` and `VideoUserDataSaved` match Shoko Server 6's `UserDataService`.
- `IMylistService.GetEntriesAsync(MylistFetchMode.Auto, ct)` and `MylistEntry` match Shoko Server 6's `MylistService`.
- `IVideo.CrossReferences`, `IVideo.IsManuallyLinked`, and `IVideo.ImportedAt` match `VideoLocal` and `CrossRef_File_Episode`.

## Behavior and Constraints

1. `ShokoSnapshotReader.AniDbFileId(IReleaseInfo? release)`:
   - Returns `null` when `release` is `null`.
   - Checks `release.ReleaseURI` first using strict absolute URI parsing:
     - Accepts `http` or `https` on host `anidb.net` or `www.anidb.net`.
     - Accepts `/file/<positive-int>` (ignoring trailing slash, query string, and fragment).
     - Accepts legacy `/perl-bin/animedb.pl` with query parameters `show=file` and `fid=<positive-int>`.
     - Extracts `<positive-int>` regardless of `ProviderName` (matching Shoko's `MylistService`), including `"AniDB"`, compound names such as `"Backup+AniDB"`, and third-party providers supplying an AniDB file URI.
     - Rejects non-file AniDB URLs (such as `/anime/<id>`, `/episode/<id>`) and non-AniDB hosts.
   - When `release.ReleaseURI` is null or whitespace, falls back to parsing a positive integer from `release.ID` only if `ProviderName` contains the `"AniDB"` token (exact match or `+`-delimited token, case-insensitive).
   - Never parses `release.ID` when `release.ReleaseURI` is populated with a non-AniDB-file URI or when `ProviderName` does not include `"AniDB"`.
2. `ShokoSnapshotReader.ToEntry(IVideo video)`:
   - Safely skips `IVideoFile` entries whose `Path` property throws `NullReferenceException` or returns null/empty, while retaining valid paths on the same video without calling `IsAvailable` (avoiding per-file filesystem I/O).
   - Normalizes whitespace-only `ReleaseGroup` names to `null` and trims non-empty names (`ShortName` preferred over `Name`).

## Acceptance Criteria

1. Unit tests in `ShokoAdapterTests` cover:
   - Real Shoko 6 `AnidbReleaseProvider` shape (`ProviderName = "AniDB"`, `ID = "anidb://<ed2k>+<size>"`, `ReleaseURI = "https://anidb.net/file/<fid>"`).
   - Variants of AniDB file URIs: trailing slash, `http`, `www.anidb.net`, query/fragment suffix, and legacy `animedb.pl?show=file&fid=<fid>`.
   - Compound `ProviderName` values (e.g., `"Backup+AniDB"`, `"AniDB+Override"`) and third-party providers carrying an AniDB file `ReleaseURI`.
   - Rejection of non-file AniDB URIs (`/anime/123`, `/episode/456`), non-AniDB hosts (`https://themoviedb.org/file/123`), non-positive IDs (`0`, `-1`), and non-AniDB providers with numeric `ID`s.
   - Legacy fallback when `ReleaseURI` is null/empty and `ProviderName` has `"AniDB"` with numeric `ID`.
   - Pathless `IVideoFile` whose `Path` throws `NullReferenceException` is skipped without aborting `ToEntry`.
   - Blank/whitespace `IReleaseGroup` fields normalize to `null`.
2. `dotnet build -c Release Shoko.Plugin.PlexReconciler.slnx` succeeds with zero warnings and errors.
3. `dotnet test --solution Shoko.Plugin.PlexReconciler.slnx` passes all tests.
4. `pnpm run check` (including `node scripts/factory-guardrails.mjs`) passes.
