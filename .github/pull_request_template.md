## Summary

- Describe the changes and link the originating issue or spec.

## Verification

- [ ] `dotnet build Shoko.Plugin.PlexReconciler.slnx -c Release -warnaserror` passes
- [ ] `dotnet test --solution Shoko.Plugin.PlexReconciler.slnx -c Release --no-build` passes
- [ ] `pnpm run check` passes (`oxlint`, `tsc --noEmit`, `vitest run --coverage`, guardrails against `origin/main`)

## Disclosure

AI assistance: [which tool, for what]. I ran the commands ticked above and read the diff.
