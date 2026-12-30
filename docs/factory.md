# Agent workflows in this repository

This repository was created from the `lusky3/software-factory-template` template. Besides the plugin it carries a set of GitHub workflows that let a maintainer hand an issue to a coding agent, plus checks that stop an agent from getting CI green by weakening tests. This page says what each piece does. The rules agents must follow are in `AGENTS.md`.

The plugin lives in `source/` and is built and tested with .NET. The Node side (`scripts/`, `tests/`, `src/`) exists only for CI: it holds the guardrail script and its tests. The agent workflows set up both toolchains, and their prompts point agents at the plugin and its xUnit project.

## Issue labels

`scripts/bootstrap-repo-labels.sh` creates the labels (it needs the `gh` CLI):

| Label | Effect |
| --- | --- |
| `agent:spec` | Starts the specification step for an issue. |
| `agent:build` | Starts the implementation step. |
| `agent:fix` | Starts the bug fix step. |
| `needs-human` | Set by the dependency fixer when it gives up. The fixer skips a PR that has it. |
| `needs-human-review` | Set by the dependency fixer before an agent writes to a PR. It marks code a person must read before merge. |
| `human:allow-test-removal` | Lets a PR reduce the number of tests without failing the guardrails. CI honours it only when a person with write access applied it. |

## Workflows

### `factory-dispatch.yml`

Runs when one of the three `agent:` labels is added to an issue or pull request. A labelled pull request from a fork is skipped. Before any agent starts it does two checks:

- The person who added the label must have write, maintain or admin permission on the repository.
- The title and body must be the same as when the label was added, and nobody outside the repository's collaborators may have commented since. If either fails, the job stops. The agent is given the text as it was at label time, not whatever the issue says later.

Then it runs Claude Code (through `anthropics/claude-code-action`) with one of three prompts:

- `agent:spec`: write a specification at `specs/issue-<number>.md` and acceptance tests in the xUnit project, and open a pull request for a person to review.
- `agent:build`: find the approved specification, write failing tests first, then implement until the gate passes.
- `agent:fix`: write a failing regression test that reproduces the bug, make the smallest fix, and open a pull request that links the issue.

The gate the prompts name is the one in `AGENTS.md`: the .NET build with warnings as errors, the .NET tests, and `pnpm run check`.

### `factory-adversarial-review.yml`

Runs on pull requests from this repository (not forks) when they are opened, updated or marked ready for review. Drafts are skipped. If the `GEMINI_API_KEY` secret is set, it works in two jobs:

- The review job has read-only access. It checks out the base branch, not the pull request, saves the pull request's diff to a file, and runs the Gemini CLI with a prompt asking for a review of that diff against `AGENTS.md` and the specs: missing or weakened tests, security problems and rule violations, each classed as CRITICAL, HIGH or ADVISORY.
- The comment job posts the result on the pull request, or a notice that the review failed. It is the only part with permission to write to the pull request, and it runs no model.

The review is advice for the human reviewer and not a gate: a failed or critical review does not fail the workflow.

If the secret is not set, the workflow writes a note to the run summary saying the review was skipped, and does nothing else.

### `factory-renovate-healer.yml`

Runs when the CI workflow fails for a pull request whose branch name starts with `renovate/` or `dependabot/`. It finds the open pull request and skips the run if the commit that failed is no longer the branch tip, so a failure that was already fixed doesn't use up an attempt. It counts its own earlier attempts from marker comments on the PR:

- After two attempts, or if the PR already has `needs-human`, it stops. On reaching the limit it adds the `needs-human` label and a comment.
- Otherwise it adds `needs-human-review`, turns off auto-merge on the PR, and comments that an attempt is starting. It then checks out the commit that failed and runs Claude Code with a prompt to reproduce the failure, update the call sites for the new dependency version, and push the fix. The prompt forbids downgrading the dependency, deleting or skipping tests, adding suppressions, and editing any path `AGENTS.md` lists as protected.
- When the agent has finished, it checks that auto-merge is still off, in case something turned it back on.

### `ci.yml`

Four jobs:

- Guardrails (pull requests only): runs the guardrail script against the pull request's diff. It sets up Node, installs no dependencies and runs no code from the pull request. The script it runs is the base branch's copy, so a pull request can't loosen the check it is judged by. If the base branch has no copy, it falls back to the pull request's own and says so in a warning. This job also decides whether the `human:allow-test-removal` label counts (see the label table) and whether the pull request is treated as written by an agent.
- Verify: `pnpm install --frozen-lockfile`, then lint (`oxlint`), typecheck (`tsc --noEmit`) and tests with coverage (`vitest`). The coverage thresholds in `vitest.config.ts` are 90 percent for lines, functions and statements and 85 percent for branches.
- .NET: checks that the `id` in `manifest.json` matches `Plugin.PluginId`, then builds the solution in Release with warnings as errors and runs the tests.
- CI result: fails unless the other jobs passed. This is the one to require in branch protection.

### `release.yml`

Builds and packages the plugin for a tag with `dotnet shoko-build`. Before building it checks that the tag is a version number (a suffixed tag must be a pre-release), that the tagged commit is on `main`, that the manifest id matches the plugin id, and that the tag matches the project's `<Version>`. Name a release candidate `-rc.N`: the project turns that number into the fourth part of the assembly version, which is how Shoko tells one candidate from the next. It builds with warnings as errors and runs the tests before packaging, and writes SHA-256 sums of the zip files.

On a published GitHub release, a second job checks the zip files against those sums, uploads them and `SHA256SUMS.txt` to the release, and commits the updated `manifest.json` to the `metadata` branch. A GitHub pre-release goes to the `Dev` channel and everything else to `Stable`. A release waits for earlier release runs to finish, and the second job fails instead of overwriting when the `metadata` branch moved after the build read it. Run by hand, the workflow only builds and uploads a workflow artifact.

## Guardrails (`scripts/factory-guardrails.mjs`)

The script reads the diff between the base branch and the pull request. `AGENTS.md` section 2 has the exact list of what it blocks; in short, it fails when:

- more test cases were removed than added, unless test removal was allowed by a maintainer's label. It counts xUnit `[Fact]` and `[Theory]` attributes in the test project and vitest `it(` and `test(` cases.
- an added line skips or focuses a test, or suppresses a warning or a lint rule. This covers C# (`Skip =`, `#pragma warning disable`, `SuppressMessage` and others), MSBuild files (`NoWarn`, `WarningLevel`, a `Nullable` other than `enable`, analyzers turned off, changes to `TreatWarningsAsErrors`) and TypeScript (`.skip(`, `.only(`, `@ts-ignore` and others).
- a dependency version goes down, a `package.json` version stops being an exact pin, or a NuGet version floats or is a range.
- a pull request written by an agent changes a protected path: the workflows, the guardrail script, `renovate.json`, and the gate configuration files listed in `AGENTS.md`. A pull request counts as written by an agent when any commit has a bot author, committer or co-author, or, in CI, when its branch name starts with `claude/`, `renovate/` or `dependabot/` or a bot account opened it. Dependabot's own action pin and tool version bumps are exempt: when `dependabot[bot]` opened the pull request and is the only author of every commit on that path (GitHub may be the committer; any co-author ends the exemption), the script lets through a `uses:` line that gets a new full commit SHA for the same action, and a version-number-only change to `global.json`, `.config/dotnet-tools.json` or `mise.toml`. Renovate gets no exemption.

Locally, `pnpm run check` runs lint, typecheck, the vitest tests and then the script against `origin/main`. `pnpm run check:dotnet` runs the .NET build and tests, and `pnpm run check:all` runs both. Set `BASE_REF` to compare with another ref. The script fails if the ref can't be found, so fetch it first.

One limit to know: the script checks diff lines, so it can't tell that a test body was gutted to a trivial assertion. A reviewer has to read changed tests.

## Dependency updates (`.github/dependabot.yml`)

Dependabot looks for new npm, NuGet and GitHub Actions versions every Monday and waits 3 days after a release before proposing it. Minor and patch updates of npm and NuGet packages come as one pull request per ecosystem, and major updates and GitHub Actions updates one by one. Nothing merges on its own.

It leaves these alone:

- `Shoko.Abstractions`, `Microsoft.EntityFrameworkCore.Sqlite` and `Microsoft.Data.Sqlite`, which must match what Shoko Server ships. Security updates for them are still proposed.
- Major versions of `@types/node` and of the `Microsoft.AspNetCore` and `Microsoft.Extensions` packages, which follow Node 24 and .NET 10.
- The .NET SDK in `global.json`. Update it by hand.

GitHub Actions and `shoko.buildtools` are covered. Their files are protected, so these pull requests pass the guardrail only through the Dependabot exemption described above. Dependabot finds `.config/dotnet-tools.json` by looking in each NuGet project directory and its parents.

When a Dependabot branch fails CI, `factory-renovate-healer.yml` (above) gets up to two tries at fixing it.

## Setup

- `CLAUDE_CODE_OAUTH_TOKEN` (Actions secret): needed by `factory-dispatch.yml` and `factory-renovate-healer.yml`. Create it with `claude setup-token`. It signs in with a Claude Code subscription in place of an API key.
- `GEMINI_API_KEY` (Actions secret): optional. Without it the review workflow skips itself.
- Run `bash scripts/bootstrap-repo-labels.sh` once to create the labels.

## Tools these workflows use

- [Claude Code Action](https://github.com/anthropics/claude-code-action) (MIT)
- [Run Gemini CLI Action](https://github.com/google-github-actions/run-gemini-cli) (Apache-2.0)
- [Vitest](https://github.com/vitest-dev/vitest) (MIT)
- [Oxlint](https://github.com/oxc-project/oxc) (MIT)
- [TypeScript](https://github.com/microsoft/TypeScript) (Apache-2.0)
