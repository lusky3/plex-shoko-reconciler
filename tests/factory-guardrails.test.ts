import { describe, expect, it } from "vitest";
import { analyzeDiffForViolations, formatCliReport, runCli } from "../scripts/factory-guardrails.mjs";
import { validateTaskSpec } from "../src/index.js";

describe("validateTaskSpec", () => {
  it("accepts a well-formed specification with acceptance criteria", () => {
    const res = validateTaskSpec({
      id: "ISS-1",
      title: "Add healthcheck endpoint",
      acceptanceCriteria: ["GET /health returns 200 JSON"]
    });
    expect(res.valid).toBe(true);
    expect(res.errors).toEqual([]);
  });

  it("rejects empty ID, short title, or missing acceptance criteria", () => {
    const res = validateTaskSpec({
      id: "   ",
      title: "ab",
      acceptanceCriteria: []
    });
    expect(res.valid).toBe(false);
    expect(res.errors).toHaveLength(3);
  });

  it("rejects blank strings inside acceptanceCriteria", () => {
    const res = validateTaskSpec({
      id: "ISS-2",
      title: "Valid title",
      acceptanceCriteria: ["First criterion", "   "]
    });
    expect(res.valid).toBe(false);
    expect(res.errors).toContain("Acceptance criteria cannot contain empty strings.");
  });
});

describe("analyzeDiffForViolations", () => {
  it("passes a clean diff that adds tests and implementation", () => {
    const diff = [
      "diff --git a/tests/app.test.ts b/tests/app.test.ts",
      "--- a/tests/app.test.ts",
      "+++ b/tests/app.test.ts",
      "+  it('handles edge case', () => {",
      "+    expect(true).toBe(true);",
      "+  });"
    ].join("\n");

    const res = analyzeDiffForViolations(diff);
    expect(res.ok).toBe(true);
    expect(res.addedTests).toBe(1);
    expect(res.removedTests).toBe(0);
    expect(res.violations).toEqual([]);
    expect(formatCliReport(res)).toEqual({ exitCode: 0, message: "Factory Guardrails passed." });
  });

  it("fails when net test count decreases, including when an entire test file is deleted", () => {
    const diff = [
      "diff --git a/tests/deleted.test.ts b/tests/deleted.test.ts",
      "--- a/tests/deleted.test.ts",
      "+++ /dev/null",
      "-  it('existing test', () => {});",
      "-  test('second test', () => {});",
      "diff --git a/tests/app.test.ts b/tests/app.test.ts",
      "--- a/tests/app.test.ts",
      "+++ b/tests/app.test.ts",
      "+  it('replacement test', () => {});"
    ].join("\n");

    const res = analyzeDiffForViolations(diff, { allowTestRemoval: false });
    expect(res.ok).toBe(false);
    expect(res.removedTests).toBe(2);
    expect(res.addedTests).toBe(1);
    expect(res.violations[0]).toContain("Net test count decreased");
  });

  it("allows test removal when allowTestRemoval is explicitly set", () => {
    const diff = [
      "--- a/tests/app.test.ts",
      "+++ b/tests/app.test.ts",
      "-  it('obsolete test', () => {});"
    ].join("\n");

    const res = analyzeDiffForViolations(diff, { allowTestRemoval: true });
    expect(res.ok).toBe(true);
  });

  it("ignores forbidden token mentions inside markdown, yaml, and guardrail self-test files", () => {
    const diff = [
      "--- a/AGENTS.md",
      "+++ b/AGENTS.md",
      "+  // @ts-ignore in docs should not trigger",
      "--- a/tests/factory-guardrails.test.ts",
      "+++ b/tests/factory-guardrails.test.ts",
      "+  it('test case', () => {});",
      "+  // @ts-ignore inside self-test fixture"
    ].join("\n");

    const res = analyzeDiffForViolations(diff);
    expect(res.ok).toBe(true);
    expect(res.violations).toEqual([]);
  });

  it("blocks skipped tests, focused tests, and linter/type suppressions", () => {
    const diff = [
      "--- a/src/service.ts",
      "+++ b/src/service.ts",
      "+  // @ts-ignore",
      "+  // oxlint-disable no-empty",
      "+  // eslint-disable-next-line",
      "+  // @SuppressWarnings('all')",
      "--- a/tests/service.test.ts",
      "+++ b/tests/service.test.ts",
      "+  it.skip('broken test', () => {});",
      "+  describe.only('focused suite', () => {});"
    ].join("\n");

    const res = analyzeDiffForViolations(diff);
    expect(res.ok).toBe(false);
    expect(res.violations).toHaveLength(6);
  });

  it("blocks agent branches from modifying or deleting protected workflow or guardrail files", () => {
    const diff = [
      "diff --git a/.github/workflows/ci.yml b/.github/workflows/ci.yml",
      "--- a/.github/workflows/ci.yml",
      "+++ b/.github/workflows/ci.yml",
      "+  run: echo bypassed",
      "diff --git a/renovate.json b/renovate.json",
      "--- a/renovate.json",
      "+++ /dev/null",
      "-  {}",
      "diff --git a/scripts/factory-guardrails.mjs b/scripts/factory-guardrails.mjs",
      "--- a/scripts/factory-guardrails.mjs",
      "+++ b/scripts/factory-guardrails.mjs",
      "+  // modified"
    ].join("\n");

    const res = analyzeDiffForViolations(diff, { actorIsAgent: true });
    expect(res.ok).toBe(false);
    expect(res.violations).toHaveLength(3);
  });

  it("skips git diff execution in runCli when BASE_REF is not set and reports skipped message", () => {
    const res = runCli({});
    expect(res.ok).toBe(true);
    expect(res.skipped).toBe(true);
    expect(formatCliReport(res)).toEqual({
      exitCode: 0,
      message: "Factory Guardrails skipped (set BASE_REF=origin/main to evaluate branch diff)."
    });
  });

  it("executes diffRunner in runCli when BASE_REF is provided and formats failure report", () => {
    const res = runCli(
      { BASE_REF: "origin/main", ALLOW_TEST_REMOVAL: "false", ACTOR_IS_AGENT: "true" },
      () => "--- a/renovate.json\n+++ b/renovate.json\n+{}"
    );
    expect(res.ok).toBe(false);
    const report = formatCliReport(res);
    expect(report.exitCode).toBe(1);
    expect(report.message).toContain("Factory Guardrails failed:");
    expect(report.message).toContain("Agent branch modified protected path: renovate.json");

    const liveGitRes = runCli({ BASE_REF: "HEAD" });
    expect(liveGitRes.ok).toBe(true);
  });
});
