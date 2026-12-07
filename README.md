# Software Factory Template

Reusable repository template for running an automated AI Agent Software Factory across GitHub Actions, Paperclip, and T3 Code.

## Architecture Overview

This template pairs a deterministic GitHub Actions pipeline with an always-on Tailscale control plane (`agent-factory` LXC 128 on `eos` running Paperclip and T3 Code):

1. **Idea to Specification (`agent:spec` label):** When a maintainer applies `agent:spec` to an issue, Claude Code drafts a structured specification under `specs/issue-<N>.md` along with acceptance tests in `tests/` and opens a pull request for human sign-off.
2. **Specification to Implementation (`agent:build` label):** Once the specification is approved, applying `agent:build` dispatches Claude Code to implement the feature until the full verification gate (`pnpm run check`) passes.
3. **Automated Bug Reproduction and Fix (`agent:fix` label):** Applying `agent:fix` to a bug issue requires the agent to write a failing regression test first before implementing the fix.
4. **Cross-Model Adversarial Review (`factory-adversarial-review.yml`):** Non-draft pull requests receive an independent review from a second model family (Gemini CLI in GitHub Actions when `GEMINI_API_KEY` is configured, or Antigravity `agy` on `agent-factory`).
5. **Anti-Cheating Guardrails (`scripts/factory-guardrails.mjs`):** Blocks pull requests that reduce net test count (without `human:allow-test-removal`), introduce `.skip` / `.only` / `@ts-ignore` / `oxlint-disable` / `@SuppressWarnings`, or modify protected workflow and guardrail files from an automated branch.
6. **Self-Healing Dependency Maintenance (`renovate.json` + `factory-renovate-healer.yml`):** Renovate pins exact versions with a 3-day `minimumReleaseAge` and auto-merges minor/patch updates when CI passes. If a dependency upgrade fails CI, `factory-renovate-healer.yml` wakes Claude Code (capped at 2 attempts before applying `needs-human`) to adapt call sites without downgrading packages or deleting tests.

## Quick Setup for New Repositories

1. **Create a repository from this template:**

   ``` bash
   gh repo create lusky3/<new-repo> --template lusky3/software-factory-template --private --clone
   cd <new-repo>
   bash scripts/bootstrap-repo-labels.sh
   ```

2. **Configure subscription-backed Claude Code authentication (`$0` extra API cost):**
   Run `claude setup-token` locally using your Claude Code Team subscription and save the resulting OAuth token as a repository or account Actions secret named `CLAUDE_CODE_OAUTH_TOKEN`.

3. **Optional - Configure `GEMINI_API_KEY` for GitHub-hosted adversarial review:**
   Add `GEMINI_API_KEY` to Repository Settings -> Secrets and variables -> Actions if you want `factory-adversarial-review.yml` to run on GitHub-hosted runners. Otherwise, the workflow logs a clean step summary note and you can run adversarial reviews through Antigravity (`agy`) on `agent-factory`.

4. **Connect to the `agent-factory` Control Plane (`eos` LXC 128 over Tailscale):**

   - **Paperclip (`http://100.114.52.112:3100`):** Feature Wall, backlog, issue monitors, budget caps, and scheduled routines.
   - **T3 Code (`http://100.114.52.112:3773`):** Multi-repo worktree threads, mobile/desktop/web pairing, and durable Effect v4 workflows (`idea-to-pr` and `bug-to-pr`) driving Claude Code (`claude`) and Antigravity (`agy`).

## Shoko Plugin (`Shoko.Plugin.PlexReconciler`)

The .NET 10 Shoko Server plugin port of PXAR lives in `source/` (see `SPEC.md` and `specs/`). Build and test it with:

``` bash
dotnet build -c Release Shoko.Plugin.PlexReconciler.slnx
dotnet test --solution Shoko.Plugin.PlexReconciler.slnx
```

## Local Verification Commands

``` bash
pnpm install
pnpm run check
```

`pnpm run check` executes:

- `pnpm run lint` (`oxlint`)
- `pnpm run typecheck` (`tsc --noEmit`)
- `pnpm run test` (`vitest run --coverage`)
- `pnpm run guardrails` (`node scripts/factory-guardrails.mjs`)

## Credits and Open-Source Dependencies

- [Claude Code Action](https://github.com/anthropics/claude-code-action) (MIT)
- [Run Gemini CLI Action](https://github.com/google-github-actions/run-gemini-cli) (Apache-2.0)
- [Paperclip](https://github.com/paperclipai/paperclip) (MIT)
- [T3 Code](https://github.com/pingdotgg/t3code) (MIT)
- [Vitest](https://github.com/vitest-dev/vitest) (MIT)
- [Oxlint](https://github.com/oxc-project/oxc) (MIT)
- [TypeScript](https://github.com/microsoft/TypeScript) (Apache-2.0)
