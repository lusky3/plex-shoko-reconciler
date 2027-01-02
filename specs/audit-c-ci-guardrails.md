# Audit batch C: CI, guardrails and supply chain

## Scope

Fixes for the code-audit findings C-1 to C-18. They cover `scripts/factory-guardrails.mjs` and its tests, the five workflows under `.github/workflows/`, `renovate.json`, `package.json` scripts and metadata, `global.json`, a new `mise.toml`, `AGENTS.md` and the pull request template.

Every change makes a gate stricter or more correct. None loosens one.

Out of scope: anything under `source/`, `README.md`, `SPEC.md`, `pnpm-lock.yaml`, dependency changes, NuGet lock files, and GitHub repository settings (listed for the maintainer in the pull request instead).

## Constraints

- Workflows cannot be run from a branch. They are validated with `actionlint` (which runs `shellcheck` on the scripts) and by reading them. Inputs of pinned actions were read from each action's `action.yml` at the pinned commit.
- Every action stays pinned by full commit SHA. No action is added that is not already pinned in this repository.
- The guardrail is a line-based check of `git diff`. It reads no syntax tree.

## Known limits

- The guardrail cannot tell that a test body was gutted to a trivial assertion, or that a test was commented out inside a block comment that starts on an earlier line. It counts test declarations and matches forbidden markers on added lines; it does not judge what a test asserts.
- Dependency downgrades are detected for `package.json` and for `PackageReference` / `PackageVersion` elements that carry the name and `Version` on one line. A `<Version>` child element on its own line is not compared.
- On `pull_request` events GitHub runs the workflow file from the pull request. A pull request that edits `ci.yml` can remove the guardrail job. The script reports such edits from agent-authored pull requests, but only branch protection (required checks, code owners, rulesets) can stop them.
- Commit author and committer fields are set by whoever pushes. Agent detection from commit identity catches an agent that commits as itself, not one that forges a human identity.

## Acceptance criteria

### Guardrail script

**C-1 C# coverage**

- A diff that removes more `[Fact]` / `[Theory]` attributes than it adds in `.cs` files under a `*.Tests/` directory fails with "Net test count decreased". Attributes with arguments count the same as bare ones. C# and TypeScript tests share one net count.
- Adding any of these to a `.cs` file fails: `Skip =` on a `[Fact(...)]` or `[Theory(...)]`, `#pragma warning disable`, `SuppressMessage`, `[Ignore]`. In test projects, `Skip = ...` on its own line, `Explicit = true` and `Assert.Skip(...)` also fail.
- Adding `NoWarn` or `WarningsNotAsErrors` to a `.csproj`, `.props` or `.targets` file fails. Adding a `TreatWarningsAsErrors` line that is not exactly `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` fails. Removing that line from a file that still exists, without adding it back, fails.

**C-2 parser bypasses**

- An added source line that reads `++ b/README.md` does not change the file the following lines are attributed to.
- `git diff` is called with `--no-renames`, so moving a test file out of the test tree counts its tests as removed, and renaming a protected file reports the old path. It is also called with `--text`, so a `.gitattributes` entry cannot hide a file's content as binary.
- Adding any of these to a JavaScript or TypeScript file fails: `.skip(`, `.only(`, `.skipIf(`, `.runIf(`, `.todo(`, `.fails(` anywhere on the line (including `it.concurrent.skip(` and `ctx.skip()`), the bracket form `it["skip"](`, `xit(`, `xtest(`, `xdescribe(`.
- Adding any of these fails: `@ts-ignore`, `@ts-expect-error`, `@ts-nocheck` in any comment form, and `oxlint-disable` / `eslint-disable` in any form including trailing `-line` and `-next-line`.
- `it.each(`, `test.each(`, `it.concurrent(`, `test.concurrent(` and `describe.each(` count as tests when added or removed.
- `tests/factory-guardrails.test.ts` and the script itself are scanned and counted like any other file. A test proves both files pass their own rules.

**C-3 protected config and dependency rules**

- With an agent actor, a change to any of these fails: `.github/workflows/*`, `scripts/factory-guardrails.mjs`, `renovate.json`, `vitest.config.ts`, `tsconfig.json`, `.oxlintrc.json`, `pnpm-workspace.yaml`, `.npmrc`, `global.json`, `.config/dotnet-tools.json`, any `Directory.Build.props`, `AGENTS.md`, `mise.toml`, and the `scripts` object of a `package.json`. Mode-only changes and empty-file adds or deletes are included.
- For every actor, a `package.json` dependency whose new version is not an exact version fails (exact-pin rule).
- For every actor, a dependency whose version goes down fails, in `package.json` and in `PackageReference` / `PackageVersion` lines. Versions compare numerically by segment: `1.10.0` is newer than `1.9.0`, and `2.0.0-rc.1` is older than `2.0.0`.

**C-4 local gate**

- With `BASE_REF` unset the script compares against `origin/main`.
- When the base ref does not resolve to a commit the script exits non-zero and the message says how to fetch it. There is no "skipped" result.

**C-5 package.json**

- `pnpm run check` stays the Node gate. `pnpm run check:dotnet` builds the solution with `-warnaserror` and runs the tests. `pnpm run check:all` runs both. The package name and description describe this repository. Dependencies are unchanged.

### Workflows

**C-6** The guardrail runs in its own `ci.yml` job that installs nothing and runs no script from the pull request. It runs the base branch's copy of the script. The fallback to the pull request's copy, used only when the base has none, is marked untrusted in a comment and in a log warning. A final job fails unless every other job succeeded.

**C-7** `ALLOW_TEST_REMOVAL` is true only when the label is on the pull request, the most recent matching `labeled` event was made by an account of type `User`, and that account has `admin`, `maintain` or `write` permission. Any API error leaves it false.

**C-8** The script treats the diff as agent-authored when any commit between the base and `HEAD` has a bot author, committer or co-author. The workflow also sets `ACTOR_IS_AGENT` for the `claude/`, `renovate/` and `dependabot/` branch prefixes and for pull requests opened by a bot account. When the pull request was opened by `dependabot[bot]` and every commit touching a file is Dependabot's (author `dependabot[bot]`, committer Dependabot or `GitHub <noreply@github.com>`, no co-author), two kinds of protected change pass: a workflow change that only swaps the pinned ref of `uses:` lines to a full commit SHA for the same action, and a version-only change to `global.json`, `.config/dotnet-tools.json` or `mise.toml`.

**C-9** `factory-dispatch.yml`: the job fails before the agent runs when the live title or body differs from the text in the label event, or when an account that is not an owner, member or collaborator has commented since the label. The agent receives the title and body from the label event as its request, with an instruction to ignore later edits and comments from non-collaborators. The spec path uses the issue or pull request number, whichever the event carries. Labelled pull requests from forks are skipped. .NET is installed, and the prompts name `source/Shoko.Plugin.PlexReconciler/`, its test project and the dotnet commands. The checkout sets `persist-credentials: false`, because the pinned action replaces the checkout credential with its own token. `id-token: write` stays, because the pinned `claude-code-action` exchanges an OIDC token for its GitHub App token when no `github_token` input is given; a comment says so.

**C-10** `factory-renovate-healer.yml`: runs only for failed CI runs whose event is `pull_request`, skips without using an attempt when `workflow_run.head_sha` is not the pull request head, checks out that SHA, and installs .NET. Before the agent runs it adds `needs-human-review` and disables auto-merge; after the agent it disables auto-merge again if something turned it back on.

**C-11** `renovate.json` does not automerge 0.x packages, `github-actions` updates, `Shoko.BuildTools.Targets` or `shoko.buildtools`. Other minor, patch, pin and digest updates still automerge.

**C-12** `factory-adversarial-review.yml`: the model runs in a job with read-only permissions against a checkout of the base ref, with the diff written to a file as data. A second job posts the result, or a notice that the review failed, as a pull request comment. `issues: write` is gone. The workflow says the check is advisory.

**C-13** `release.yml`: the tag must match `^v?[0-9]+\.[0-9]+\.[0-9]+` with an optional pre-release suffix, a suffixed tag must belong to a release marked as a pre-release, and the tagged commit must be an ancestor of `origin/main`. The solution is built with `-warnaserror` and tested before packaging. The channel is `Dev` for a pre-release and `Stable` otherwise (`shoko-build` 0.9.2 accepts `Stable`, `Dev`, `Debug`). SHA-256 sums go to the job summary, are checked in the publish job and are uploaded as a release asset. `gh release upload` uses `--clobber`. The concurrency group is per tag, a release waits for earlier release runs to finish, and the publish job fails instead of overwriting when the metadata branch moved after the build read it.

**C-14** Every job has `timeout-minutes`. `ci.yml`, `factory-dispatch.yml` and `factory-adversarial-review.yml` have concurrency groups. Every checkout that does not push sets `persist-credentials: false`. `actionlint` reports nothing.

### Toolchain and docs

**C-15** `global.json` has `"allowPrerelease": false`; the build and tests still pass.

**C-16** `mise.toml` pins `node = "24"`, `pnpm = "10.33.0"`, `dotnet = "10"` and nothing else.

**C-17** `AGENTS.md` names `source/Shoko.Plugin.PlexReconciler/` and `source/Shoko.Plugin.PlexReconciler.Tests/`, the three-part gate and the new scripts, the C# markers the script blocks, the full protected-path list, and the script's known limit.

**C-18** The pull request template has one checkbox per gate command and a fill-in disclosure line.
