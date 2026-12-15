# Native Shoko integration

## Problem

On v0.1.0-rc.3 the plugin shows up in Shoko's web UI in three awkward ways.

- Its settings form cannot draw three of the settings. On the user's rc.3 server (2026-12-08) Shoko's settings page
  shows "Unsupported element type: list" for Plex libraries and Path map, and "Unsupported element type: enum" for
  the re-watch rule.
- Running a reconcile means opening the plugin page and using its buttons. Shoko has a native place for manual
  actions, Settings > Scheduled Actions, and the plugin does not use it.
- The plugin page draws its own top navigation inside Shoko's sidebar layout, so there are two menus, and Shoko's
  sidebar lists only one entry for the plugin.

## Verified facts

Checked against source on 2026-12-07, and against the user's rc.3 server on 2026-12-08.

1. ShokoServer v6.0.0 supports `[CustomAction]`, selects, read-only fields and redirects
   (`Shoko.Server/Services/Configuration/ConfigurationService.cs`, `Shoko.Abstractions/UI/README.md`).
2. Shoko-WebUI v2.6.1, the release for Server 6.0.x, renders none of them. Only booleans, numbers, strings,
   passwords and code blocks render. `select`, `enum`, `list` and `record` show "Unsupported element type", tabs show
   "Unsupported section type: tab", and there is no custom action code
   (`src/components/Dynamic/DynamicField.tsx#L100-L138`, `DynamicForm.tsx#L37-L44`).
3. On the rc.3 server the settings form shows "Unsupported element type: list" for Plex libraries and Path map and
   "Unsupported element type: enum" for the re-watch rule (user screenshot, 2026-12-08).
4. The Web UI's native action surface is Settings > Scheduled Actions: Run now, a confirmation prompt and a progress
   bar (`src/components/Settings/ScheduledActions/ScheduledActionItem.tsx`). The server endpoint is admin-only
   (`ScheduledActionController.cs`, `[Authorize("admin")]`).
5. Plugin page iframes use `src={page.Url}` verbatim with
   `sandbox="allow-scripts allow-forms allow-popups allow-same-origin"`
   (`src/pages/settings/plugin/PluginPageEmbed.tsx#L32-L37`), so a `?to=` query survives and the plex.tv link can
   open from the page.
6. Shoko's bundled LegacyPlex plugin also keeps its PIN login on its own routes
   (`Shoko.Plugin.LegacyPlex/Controllers/PlexWebhook.cs`, `/plex/loginurl`, `/plex/pin/authenticated`).

## Scope

Four changes, each behind its own failing tests. The JSON API (`/pxar/auth/plex/*`, `/pxar/api/*`,
`/pxar/webhook/plex`, `/pxar/trigger`, `/pxar/healthz`) does not change, the plugin id
`d043353b-3a04-449b-9dd8-71d7c039987b` does not change, and no stored setting may be lost on upgrade from rc.3.

**Task 1: Apply and Preview as Shoko scheduled actions.** Add `ApplyChangesAction` and `PreviewChangesAction`, both
`IScheduledAction`, so an admin can run a reconcile from Settings > Scheduled Actions. They are manual only (the
automatic schedule stays `PollMinutes`). Apply asks for confirmation, Preview does not. Both refuse to start until
Plex is linked and a library is chosen, and both wait on the runner gate when a poll or webhook run is in progress.
(Changed later: from `0.1.0-rc.7` the plugin also offers "Sync with Plex" as a quick action on a series, an episode and
a file, see `specs/rc7-recheck-lossy-mylist-quick-actions.md`. The scheduled actions are unchanged.)

**Task 2: Move the settings the Web UI cannot draw into a hidden configuration.** Add `ReconcileRules`, an
`IPluginConfiguration` that does not implement `IVisibleConfiguration`, so Shoko never lists it. It holds
`PlexSections`, `PathMap` and `R2bPolicy` with today's defaults and validation. On first creation it copies those
values from the visible rc.3 config file so nothing is lost. The visible configuration keeps only types Web UI 2.6.1
renders. `IReconcileSettings` gains `Rules` and `UpdateRules`.

**Task 3: Edit path map and re-watch rule on the Status page.** Add `POST /pxar/rules`, under the existing
same-origin check and `PxarAdmin` policy, so the settings the form cannot draw are edited on the plugin's own page.
Path map rows with both prefixes empty are dropped; one empty row is shown for adding.

**Task 4: One sidebar entry per page, no inner chrome.** Register four plugin pages, `Status`, `Runs`, `Reported` and
`Ledger`, each embedded at `/pxar/session?to=<key>`. Shoko's sidebar then lists each page and the pages drop their own
top navigation. The `to` value is checked against a fixed list of keys and never used as a URL.

## Out of scope

- Native settings buttons, selects, and tabs. Revisit once a Shoko-WebUI release renders them.
- Removing any existing route. Every `/pxar` route stays.

## Acceptance criteria

Task 1

1. `ApplyChangesAction(ReconcileWorker worker, IReconcileSettings settings)` and `PreviewChangesAction` (same
   constructor) are public sealed classes implementing `IScheduledAction`.
2. `Category` is `ActionCategory.PluginInferred`; `DefaultTriggers` is empty, `MinimumInterval` is null and
   `ScheduleCountsManualRuns` is false.
3. `Validate` applies the worker's own check, `ReconcileWorker.MissingSettings(settings.Current, settings.Rules)`
   (Plex token, Plex URL and at least one library). When something is missing it returns
   `new ActionValidationResult("Link Plex and choose at least one library on the plugin's Status page first (missing:
   <names>).")`, where `<names>` lists the missing settings by the names the settings page uses. When the settings
   cannot be read it returns a result that starts with "The plugin settings could not be loaded" and names the
   exception type, never its message. Otherwise it returns null.
4. `Execute(progress, token)` calls `progress.Report(0)`, then
   `await worker.RunAndRecordAsync(apply, RunScope.Full, RunSources.ScheduledAction, token)`, then
   `progress.Report(100)`. `RunAndRecordAsync` is the same path the worker's queue uses: it marks the run active,
   calls `runner.RunAsync` and records the result, status and failure count in `WorkerStatus`, so the Status page,
   its auto-refresh and healthz see scheduled runs. A run that throws is recorded and the exception still reaches
   Shoko. An Unavailable snapshot is recorded as a failure and then fails the job.
   (Changed later: the job also fails when the run did not end with the worker status `ok`, and a cancelled job
   throws `OperationCanceledException` without reporting 100, see G-R2 and G-R3 in `specs/audit-g-review-fixes.md`.
   A job that finds Shoko still starting fails with a plain message, see `specs/startup-wait-and-webhook-token.md`.)
5. Tests: `ScheduledActions_ArePublicConcreteAndKeepTheirTypeNames`, `NoScheduledAction_HasAPublicSettableProperty`,
   `NoScheduledAction_IsAlsoAnExecutableAction`, `ScheduledActions_OnlyRunByHand`, `Apply_AsksFirst`,
   `Preview_DoesNotAsk`, `Validate_RefusesWhenNotLinked`, `Validate_RefusesWithNoLibrary`,
   `Validate_AllowsWhenConfigured`, `Validate_RefusesWithoutAPlexUrl`,
   `Validate_NamesTheProblemWhenTheSettingsCannotBeRead`, `Apply_RunsWithApplyTrueAndSourceScheduledAction`, `Preview_RunsWithApplyFalse`,
   `Execute_ReportsZeroThenHundred`, `Apply_WaitsForARunInProgress` (holds the runner gate with a blocked run in
   `RunnerHarness` and asserts Apply finishes only after it), `Execute_PassesTheTokenToTheRunner`,
   `Execute_RecordsTheRunInTheWorkerStatus`, `Execute_CountsAFailedScheduledRun`, `Execute_IsReportedAsActiveWhileItRuns`,
   `Execute_ARunThatThrowsIsCountedAndStillFailsTheJob`, `AQueuedRunSkippedDuringAScheduledRunKeepsItActive`.
6. A shutdown during Apply reaches `RunAsync` through the token, so remaining writes are skipped as
   `skipped/shutdown`. The source string is snake_case like the existing `RunSources` (`shoko_event`,
   `plex_webhook`).

Task 2

7. `public class ReconcileRules : IPluginConfiguration, IConfigurationWithNewFactory<ReconcileRules>` does not
   implement `IVisibleConfiguration`, and has `List<int> PlexSections`, `List<PathMapEntry> PathMap` and
   `R2bPolicy R2bPolicy` with the same defaults and validation as today.
8. `IReconcileSettings` gains `ReconcileRules Rules { get; }` and `void UpdateRules(Action<ReconcileRules> change)`.
9. Tests: `New_CopiesLegacyValuesFromTheVisibleConfig`, `New_UsesDefaultsWhenNoLegacyFile`,
   `New_UsesDefaultsWhenLegacyJsonIsUnreadable`, `RulesAreNotVisibleInShokosSettings`,
   `VisibleConfigHasOnlyTypesWebUi261Renders` (every public property is bool, a number, string, a nullable of those,
   or `DataType.Password`), `EveryListOfObjectsHasAKeyOnItsItemType` (moved, still passing),
   `Setup_LoadsRulesBeforeAnythingSavesTheVisibleConfig`.
10. Upgrading from rc.3 where the visible config is saved before the hidden one is first created still keeps the
    library ids, path map and re-watch rule.

Task 3

11. `POST /pxar/rules` sits under the existing same-origin check and `PxarAdmin` policy. Form fields are `r2b`
    (`Record` or `Ignore`) and `plex_prefix[i]` / `shoko_prefix[i]` rows, plus one empty row for adding.
12. Success answers 303 back to `/pxar`. An unknown enum value answers 400 with the form re-rendered. Two rows with
    both prefixes and the same Plex prefix (compared as the path matcher compares them) answer 400; rows with only
    one prefix are left out of that check, since a run ignores them. The re-rendered form has no meta refresh, even
    while a run is active, so a reload never clears it. When the stored settings cannot be read, a refused or failed
    save answers with the Rules panel alone (as posted, with the reason) instead of failing again on drawing the
    Status page. The Rules panel says the page reloads during runs.
13. Tests: `Rules_ShowsCurrentPathMapAndPolicy`, `Rules_SavesRowsAndPolicy`, `Rules_DropsRowsWithBothPrefixesEmpty`,
    `Rules_RejectsUnknownPolicy`, `Rules_RefusesCrossOriginPost`, `Rules_RequiresAdmin`,
    `Rules_KeepsSeveralRowsWithOnlyOnePrefix`, `Rules_RejectsTwoRowsForTheRootPlexPrefix`,
    `Rules_ShowsWhyShokoRefusedTheRules`, `Rules_AnswersAFailedSaveWhenTheSettingsCannotBeRead`,
    `Rules_AnswersARefusedFormWhenTheSettingsCannotBeRead`, `Rules_ARefusedFormDoesNotReloadWhileARunIsActive`,
    `Rules_PanelSaysThePageReloadsDuringRuns`.

Task 4

14. The plugin pages, in order, all with `CanEmbed = true` and `Visibility = Admin`: `Status` at
    `/pxar/session?to=status`, `Runs` at `?to=runs`, `Reported` at `?to=reported`, `Ledger` at `?to=ledger`.
15. With a valid cookie, `GET /pxar/session?to=<key>` answers 303 to `/pxar`, `/pxar/runs`, `/pxar/reported` or
    `/pxar/ledger`. A missing or unknown value goes to `/pxar`. The sign-in script carries `to` through to the same
    redirect.
16. `to` set to an absolute URL, `//host` or `../` lands on Status, never off-site.
17. Tests: `Pages_AreStatusRunsReportedLedger`, `Session_RedirectsToTheNamedPage` (theory over the four keys),
    `Session_IgnoresUnknownAndAbsoluteTo` (`https://evil.example`, `//evil.example`, `../x`, empty),
    `SessionScript_KeepsTo`, `Layout_HasNoTopNavigation`. Existing tests that assert the nav links are converted to
    assert the in-page links that remain (run detail, CSV).

General

18. No new NuGet packages; Shoko-shipped assemblies stay compile-only (`PluginPackagingTests` stays green). No test
    is deleted and the net test count does not drop.

## Manual checks

These need a real Shoko server and Web UI and are not automated: Scheduled Actions lists both actions with Apply
asking first and a progress bar while running; Run now before Plex is linked shows the validation reason and runs
nothing; the settings form shows no "Unsupported element type" for the plugin; the sidebar lists the four pages and
each opens its own page; the plex.tv link opens from the embedded page; an upgrade from rc.3 keeps library ids, path
map and re-watch rule.
