# Plugin card branding

## Problem

Settings > Plugin Management > Installed shows the Plex AniDB Reconciler card with an empty image box and no description, while bundled plugins show both.

Shoko reads a plugin's description, icon and thumbnail from assembly metadata stamped at build time by `Shoko.BuildTools.Targets` (`PackageOverview`, `PackageIcon`, `PackageThumbnail`; `ShokoServer@v6.0.0:Shoko.Server/Plugin/PluginManager.Loading.cs`). The build tools read `manifest.json` only from the project directory or its parent. Ours is at the repository root, two levels above the project, so the build falls back to reading identity from source, and `Plugin` declares no description and no images.

## Scope

- Set `PluginOverview`, `PluginIcon` and `PluginThumbnail` in the plugin project, as `Shoko.Plugin.OfflineImporter` does.
- Add `design/branding/icon.svg` (512 x 512) and `design/branding/thumbnail.svg` (960 x 540) in the style of the bundled plugin cards: dark `#16191f` background, a line icon, a two-tone wordmark.
- The overview stays the same text as `manifest.json`'s `overview`.

Out of scope: moving `manifest.json` (the release workflow and `ManifestTests` read it at the root).

## Acceptance criteria

- The built assembly carries `PackageOverview` equal to `manifest.json`'s `overview`.
- It carries `PackageIcon` and `PackageThumbnail` naming embedded resources that exist and are SVG documents.
- On a real Shoko 6 server the Installed card shows the thumbnail and the description.
