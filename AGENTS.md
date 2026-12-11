# Repository Agent Instructions

This repository operates as an AI Agent Software Factory. Every agent working in this repository (Claude Code, Antigravity `agy`, Gemini CLI, or custom automation) must follow these rules without exception.

## 1. Spec-First Test-Driven Development (TDD)

- **Spec before code:** Feature requests and ideas must have a specification under `specs/` defining scope, constraints, and testable acceptance criteria before implementation begins.
- **Tests before implementation:** Always write failing acceptance or regression tests first, then implement the minimal production code required to make them pass. The plugin lives in `source/Shoko.Plugin.PlexReconciler/` and its xUnit tests in `source/Shoko.Plugin.PlexReconciler.Tests/`. The Node harness (the guardrail script in `scripts/`, its vitest tests in `tests/`, and the small `src/` module) exists only for CI.
- **Bug fixes:** Reproduce every bug with a failing regression test before changing production code.

## 2. Anti-Cheating Guardrails (`scripts/factory-guardrails.mjs`)

Agents instructed to make CI pass must never take shortcuts that degrade test or type safety. Specifically:

- Never delete existing tests or reduce net test count unless a human maintainer has applied the `human:allow-test-removal` label. The count covers xUnit `[Fact]` and `[Theory]` attributes in `*.Tests/` projects and vitest `it(` / `test(` cases, including the `.each` and `.concurrent` forms. CI honours the label only when a person with write access applied it.
- In C#, never add `Skip =` to a `[Fact]` or `[Theory]`, `Explicit = true`, `Assert.Skip(`, `[Ignore]`, `#pragma warning disable`, `#nullable disable`, or `SuppressMessage`. In `.csproj`, `.props` and `.targets` files, never add `NoWarn`, `WarningsNotAsErrors` or `WarningLevel`, never set `Nullable` to anything but `enable`, never set `RunAnalyzers`, `RunAnalyzersDuringBuild` or `EnableNETAnalyzers` to `false`, and never remove `TreatWarningsAsErrors` or set it to anything but `true`.
- In TypeScript and JavaScript, never add `.skip(`, `.only(`, `.skipIf(`, `.runIf(`, `.todo(`, `.fails(`, `xit(`, `xtest(`, `xdescribe(`, `@ts-ignore`, `@ts-expect-error`, `@ts-nocheck`, `oxlint-disable`, or `eslint-disable` in any form.
- Never downgrade a dependency version to silence a breaking upgrade; update call sites to match the new API contract. The script compares versions in `package.json` and in `PackageReference` / `PackageVersion` elements. A NuGet version must be exact: a floating version such as `6.*` or a range such as `[6.0,)` is refused.
- Never modify these paths from an automated agent branch: `.github/workflows/`, `scripts/factory-guardrails.mjs`, `renovate.json`, the `scripts` section of `package.json`, `vitest.config.ts`, `tsconfig.json`, `.oxlintrc.json`, `pnpm-workspace.yaml`, `.npmrc`, `global.json`, `.config/dotnet-tools.json`, `AGENTS.md`, `mise.toml`, and, in any folder, `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `.editorconfig`, `.globalconfig` and `nuget.config`. A pull request counts as agent-authored when any of its commits has a bot author, committer or co-author, whatever its branch is called.
- Known limit: the script checks diff lines, so it cannot tell that a test body was gutted to a trivial assertion. Reviewers must read changed tests.

## 3. Code Quality and Tooling Standards

- **Runtime:** .NET SDK 10 (`global.json`), Node.js 24 LTS (`>=24.0.0`) and `pnpm@10.33.0`. `mise.toml` pins all three for local use.
- **Exact dependency versions:** All entries in `package.json` must use exact pinned versions (no `^` or `~` ranges). `.npmrc` enforces `save-exact=true`, and `pnpm-workspace.yaml` enforces a 3-day `minimumReleaseAge` (`4320` minutes).
- **NuGet lock files:** Each project has a `packages.lock.json`, and `nuget.config` allows nuget.org only. After adding, removing or updating a NuGet package, run `dotnet restore Shoko.Plugin.PlexReconciler.slnx` and commit the changed lock files. CI restores with `--locked-mode` and fails when they are out of date.
- **Linter:** Use `oxlint` (`pnpm run lint`), never ESLint.
- **Verification gate:** Three commands must pass before committing or opening a pull request. `pnpm run check:all` runs all of them; `pnpm run check:dotnet` runs the first two.
  1. `dotnet build Shoko.Plugin.PlexReconciler.slnx -c Release -warnaserror`
  2. `dotnet test --solution Shoko.Plugin.PlexReconciler.slnx -c Release --no-build`
  3. `pnpm run check` (which executes `oxlint`, `tsc --noEmit`, `vitest run --coverage`, and `node scripts/factory-guardrails.mjs`). The guardrail compares the branch with `origin/main` unless `BASE_REF` names another ref, and fails when that ref is missing.

## 4. Git, Commit, and Pull Request Conventions

- **Never push directly to `main`:** Always work on a dedicated branch and open a pull request.
- **No AI attribution trailers:** Never add `Co-Authored-By`, `Claude-Session`, or `Generated with ...` footers to commit messages or pull request descriptions.
- **LLM usage disclosure:** Fill in the disclosure line of the pull request template: which AI tool was used and for what, and confirm that you ran the gate commands and read the diff.
- **Prose formatting:** Avoid AI writing tropes and never use em-dashes in documentation, comments, commit messages, or pull request descriptions.
