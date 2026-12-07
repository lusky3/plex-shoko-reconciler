# Agent workflows in this repository

This repository was created from the `lusky3/software-factory-template` template. Besides the plugin it carries a set of GitHub workflows that let a maintainer hand an issue to a coding agent, plus checks that stop an agent from getting CI green by weakening tests. This page says what each piece does. The rules agents must follow are in `AGENTS.md`.

The agent workflows were written for the template's TypeScript layout: their prompts tell the agent to work in `src/` and `tests/` and to pass `pnpm run check`. The plugin itself lives in `source/` and is built and tested by the separate .NET job in `ci.yml`.

## Issue labels

`scripts/bootstrap-repo-labels.sh` creates the labels (it needs the `gh` CLI):

| Label | Effect |
| --- | --- |
| `agent:spec` | Starts the specification step for an issue. |
| `agent:build` | Starts the implementation step. |
| `agent:fix` | Starts the bug fix step. |
| `needs-human` | Set by the dependency fixer when it gives up. The fixer skips a PR that has it. |
| `human:allow-test-removal` | Lets a PR reduce the number of tests without failing the guardrails. |

## Workflows

### `factory-dispatch.yml`

Runs when one of the three `agent:` labels is added to an issue or pull request. It first checks that the person who added the label has write, maintain or admin permission on the repository, and fails otherwise. Then it runs Claude Code (through `anthropics/claude-code-action`) with one of three prompts:

- `agent:spec`: write a specification at `specs/issue-<number>.md` and acceptance tests, and open a pull request for a person to review.
- `agent:build`: find the approved specification, write failing tests first, then implement until `pnpm run check` passes.
- `agent:fix`: write a failing regression test that reproduces the bug, make the smallest fix, and open a pull request that links the issue.

### `factory-adversarial-review.yml`

Runs on pull requests from this repository (not forks) when they are opened, updated or marked ready for review. Drafts are skipped. If the `GEMINI_API_KEY` secret is set, it runs the Gemini CLI with a prompt asking for a review of the diff against `AGENTS.md` and the specs: missing or weakened tests, security problems and rule violations, each classed as CRITICAL, HIGH or ADVISORY. The step is allowed to fail without failing the workflow, so the review is advice for the human reviewer and not a gate.

If the secret is not set, the workflow writes a note to the run summary saying the review was skipped, and does nothing else.

### `factory-renovate-healer.yml`

Runs when the CI workflow finishes with a failure on a branch whose name starts with `renovate/` or `dependabot/`. It finds the open pull request for that branch and counts its own earlier attempts from marker comments on the PR:

- After two attempts, or if the PR already has `needs-human`, it stops. On reaching the limit it adds the `needs-human` label and a comment.
- Otherwise it comments that an attempt is starting, checks out the branch and runs Claude Code with a prompt to reproduce the failure, update the call sites for the new dependency version, and push the fix. The prompt forbids downgrading the dependency, deleting or skipping tests, adding suppressions, and editing the workflows or the guardrail script.

### `ci.yml`

Two jobs:

- Verify: `pnpm install --frozen-lockfile`, then lint (`oxlint`), typecheck (`tsc --noEmit`), tests with coverage (`vitest`), and on pull requests the guardrail script. When the base branch has a copy of the script, that copy is the one that runs, so a pull request can't loosen the check it is judged by.
- .NET: checks that the `id` in `manifest.json` matches `Plugin.PluginId`, then builds the solution in Release with warnings as errors and runs the tests.

### `release.yml`

Builds and packages the plugin for a tag with `dotnet shoko-build`, after checking that the manifest id matches the plugin id and that the tag matches the project's `<Version>`. On a published GitHub release it uploads the zip files to the release and commits the updated `manifest.json` to the `metadata` branch. Run by hand, it only builds and uploads a workflow artifact.

## Guardrails (`scripts/factory-guardrails.mjs`)

The script reads the diff between the base branch (`BASE_REF`) and the pull request and fails when:

- more test cases were removed than added, unless the PR has the `human:allow-test-removal` label;
- an added line contains `.skip(`, `.only(`, `@ts-ignore`, `oxlint-disable`, `eslint-disable` or `@SuppressWarnings`;
- a branch treated as an agent's (name starting with `claude/`, `renovate/` or `dependabot/`) changes anything under `.github/workflows/`, the guardrail script itself, or `renovate.json`.

Without `BASE_REF` the script skips and passes, which is what happens when you run `pnpm run check` locally without setting it. Use `BASE_REF=origin/main pnpm run check` to check a branch.

The script only understands JavaScript and TypeScript tests: it counts `it(` and `test(` calls in files under `tests/` or named `*.test.ts` or `*.spec.ts`, and it doesn't scan `.cs` files for suppressions. For the C# code the same rules apply by convention (`AGENTS.md`), and the build runs with warnings as errors.

## Dependency updates (`renovate.json`)

Renovate pins exact versions and GitHub Action digests, and waits 3 days after a release before proposing it. Minor, patch, pin and digest updates merge on their own once CI passes. Major updates wait for a review. When one of these branches fails CI, `factory-renovate-healer.yml` (above) gets up to two tries at fixing it.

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
