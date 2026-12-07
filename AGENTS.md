# Repository Agent Instructions

This repository operates as an AI Agent Software Factory. Every agent working in this repository (Claude Code, Antigravity `agy`, Gemini CLI, or custom automation) must follow these rules without exception.

## 1. Spec-First Test-Driven Development (TDD)

- **Spec before code:** Feature requests and ideas must have a specification under `specs/` defining scope, constraints, and testable acceptance criteria before implementation begins.
- **Tests before implementation:** Always write failing acceptance or regression tests in `tests/` first, then implement the minimal production code in `src/` required to make them pass.
- **Bug fixes:** Reproduce every bug with a failing regression test before changing production code.

## 2. Anti-Cheating Guardrails (`scripts/factory-guardrails.mjs`)

Agents instructed to make CI pass must never take shortcuts that degrade test or type safety. Specifically:

- Never delete existing tests or reduce net test count unless a human maintainer has applied the `human:allow-test-removal` label.
- Never add `.skip(`, `.only(`, `@ts-ignore`, `oxlint-disable`, `eslint-disable`, or `@SuppressWarnings` markup.
- Never downgrade a dependency version to silence a breaking upgrade; update call sites to match the new API contract.
- Never modify `.github/workflows/`, `scripts/factory-guardrails.mjs`, or `renovate.json` from an automated agent branch.

## 3. Code Quality and Tooling Standards

- **Runtime:** Node.js 24 LTS (`>=24.0.0`) and `pnpm@10.33.0`.
- **Exact dependency versions:** All entries in `package.json` must use exact pinned versions (no `^` or `~` ranges). `.npmrc` enforces `save-exact=true`, and `pnpm-workspace.yaml` enforces a 3-day `minimumReleaseAge` (`4320` minutes).
- **Linter:** Use `oxlint` (`pnpm run lint`), never ESLint.
- **Verification gate:** Run `pnpm run check` (which executes `oxlint`, `tsc --noEmit`, `vitest run --coverage`, and `node scripts/factory-guardrails.mjs`) and confirm every check passes before committing or opening a pull request.

## 4. Git, Commit, and Pull Request Conventions

- **Never push directly to `main`:** Always work on a dedicated branch and open a pull request.
- **No AI attribution trailers:** Never add `Co-Authored-By`, `Claude-Session`, or `Generated with ...` footers to commit messages or pull request descriptions.
- **LLM usage disclosure:** Include a brief, plain-English disclosure in the pull request body noting that AI assistance was used during development and verified against the test suite.
- **Prose formatting:** Avoid AI writing tropes and never use em-dashes in documentation, comments, commit messages, or pull request descriptions.
