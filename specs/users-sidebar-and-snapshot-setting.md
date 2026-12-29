# Users in the sidebar, and one setting less

Status: planned in LUS-164. Target: the release candidate after `0.1.0-rc.10`. The version number is not changed here.

## Intent

1. The Users page (`/pxar/users`) can only be reached from the Status page. It gets an entry of its own in Shoko's sidebar.
2. `SnapshotMaxAgeHours` ("Snapshot max age (hours)") has no effect, because Shoko does not say when it fetched the
   MyList. The setting and the code that only serves it are removed.

## Users in the sidebar

- `Plugin.GetPages()` returns a fifth page, "Users", at `/pxar/session?to=users`, after Ledger. It has `CanEmbed = true`
  and `Visibility = PluginPageVisibility.Admin` like the others.
- `users` is in the allow-list of `PxarSessionEndpoints`. After sign-in, `to=users` leads to `/pxar/users`. A `GET` of
  `/pxar/users` without a session leads to `/pxar/session?to=users`, so an expired session returns there. The key is
  still only compared with the list, never copied into an address.
- People can open the page at any time, so `GET /pxar/users` no longer redirects when Plex is not set up. It answers
  200 with a page that names the next step, with a link back to the Status page and no form:
  - no Plex token: "Plex is not linked yet. Link with Plex on the Status page, then come back here to pair users."
  - a token but no server address: "No Plex server is chosen yet. Choose one on the Status page, then come back here to
    pair users."
  Plex and Shoko are not asked in either case. `POST /pxar/users` still redirects to the Status page, because it is only
  sent by a form that the page showed.

## Removing `SnapshotMaxAgeHours`

- The property, its `[Display]` and `[Range]`, and its check in `PlexReconcilerConfig.Validate` are removed, with
  `SnapshotFreshness` (`IsFresh`, `FutureSkew`) and `ShokoSnapshotReader.MaxAge`. The reader no longer takes
  `IReconcileSettings`.
- Behaviour does not change: a non-empty MyList is fresh (`FetchedAt` is now) and an empty one is stale (`FetchedAt` is
  null). A stale snapshot still blocks the owner's R2 and R3 with `stale_snapshot`.
- A stored configuration that has the key still loads. In the source of Shoko (`ShokoServer`, `ConfigurationService`,
  `ShokoJsonSerializers`, `ShokoJsonSchemaGenerator`) a configuration document is read with
  `MissingMemberHandling.Ignore` (and System.Text.Json ignores unknown members by default), and the generator leaves
  configuration objects open: only action payloads are closed with `AllowAdditionalProperties = false`. The key is
  therefore ignored on load and left out the next time Shoko saves the file.
- Going back to `0.1.0-rc.10` works for the same reason in the other direction: the file has no key, the property has
  no `[Required]`, so the old build uses its default of 26, which it never used anyway.
- The setting is removed, not hidden, because nothing breaks.

## Acceptance criteria

- `GetPages()` lists Status, Runs, Reported, Ledger and Users, with unique names and addresses.
- `/pxar/session?to=users` leads to `/pxar/users` for a signed-in admin; an unsigned `GET /pxar/users` leads to
  `/pxar/session?to=users`.
- `GET /pxar/users` without a token, and with a token but no server, answers 200 with the sentences above and no form.
- A non-empty MyList is fresh whatever is stored; an empty one is stale.
- A JSON document with `SnapshotMaxAgeHours` (any integer) loads with System.Text.Json and with Newtonsoft's
  `MissingMemberHandling.Ignore`, and passes `PlexReconcilerConfig.Validate`. The type has no such property and its
  serialized form has no such key.

## Tests that changed

No test was deleted. `NonEmptyMyListIsFreshWhateverTheMaxAge` became `NonEmptyMyListIsFresh`, the theory on
`SnapshotFreshness` became `TheSavedConfigurationNoLongerHasTheRemovedKey`, and the lower-bound theory became
`AStoredConfigurationThatStillHasTheRemovedKeyLoads`. The count of facts and theories is unchanged.
