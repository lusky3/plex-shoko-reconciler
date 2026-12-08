# Manifest images

## Problem

Shoko's plugin list for installed plugins reads the icon and thumbnail embedded in the DLL (`specs/plugin-card-branding.md`). A package repository's list, including the updates list, reads them from the manifest instead: `thumbnail_url` for the wide image and `icon_url` for the square one (`image_url` is a deprecated fallback for the thumbnail). Our `manifest.json` sets neither, so the plugin shows with no image there.

`shoko-build` only maintains `releases`, `tags` and `is_meta` in a manifest. It never writes image URLs, so they have to be in the manifest by hand.

## Change

`manifest.json` gains:

- `thumbnail_url`: `https://raw.githubusercontent.com/lusky3/plex-shoko-reconciler/main/design/branding/thumbnail.svg`
- `icon_url`: `https://raw.githubusercontent.com/lusky3/plex-shoko-reconciler/main/design/branding/icon.svg`

They point at the same files the build embeds, on `main`, so the two never drift. GitHub serves them as `image/svg+xml`.

The published manifest on the `metadata` branch is read and extended by the release workflow, which only seeds it from `manifest.json` when the branch doesn't exist yet. It needs the same two fields added once; later releases keep them.

## Acceptance criteria

1. `manifest.json` has `thumbnail_url` and `icon_url` with exactly the URLs above.
2. Each URL names a file under `design/branding/` that exists in the repository and is the file the project embeds (`PluginThumbnail` and `PluginIcon` in the csproj).
