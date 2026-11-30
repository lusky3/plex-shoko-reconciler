import { execFileSync } from "node:child_process";
import { pathToFileURL } from "node:url";

const PROTECTED_PATH_PREFIXES = [
  ".github/workflows/",
  "scripts/factory-guardrails.mjs",
  "renovate.json"
];

const FORBIDDEN_SNIPPETS = [
  { pattern: /^\+\s*(?:it|test|describe)\.(?:skip|only)\s*\(/, label: "Skipped or focused test (.skip / .only)" },
  { pattern: /^\+\s*\/\/\s*@ts-ignore\b/, label: "@ts-ignore suppression" },
  { pattern: /^\+\s*(?:\/\/|\/\*)\s*oxlint-disable\b/, label: "oxlint-disable suppression" },
  { pattern: /^\+\s*(?:\/\/|\/\*)\s*eslint-disable\b/, label: "eslint-disable suppression" },
  { pattern: /^\+\s*(?:\/\/|\/\*|\*)?\s*@SuppressWarnings\b/, label: "@SuppressWarnings annotation" }
];

const CODE_FILE_REGEX = /\.(?:[cm]?[jt]sx?|php|kt|java|py|rs|go)$/;
const SELF_EXCLUDED_FILES = new Set([
  "scripts/factory-guardrails.mjs",
  "tests/factory-guardrails.test.ts"
]);

const TEST_CASE_REGEX = /^\+\s*(?:it|test)\s*\(/;
const REMOVED_TEST_CASE_REGEX = /^-\s*(?:it|test)\s*\(/;

function isProtectedPath(filePath) {
  return Boolean(
    filePath &&
    PROTECTED_PATH_PREFIXES.some((prefix) => filePath === prefix || filePath.startsWith(prefix))
  );
}

export function analyzeDiffForViolations(diffText, options = {}) {
  const allowTestRemoval = Boolean(options.allowTestRemoval);
  const actorIsAgent = Boolean(options.actorIsAgent);

  const violations = [];
  const reportedProtectedPaths = new Set();
  let addedTests = 0;
  let removedTests = 0;
  let currentFile = "";

  const recordFile = (filePath) => {
    if (!filePath || filePath === "/dev/null") {
      return;
    }
    currentFile = filePath;
    if (actorIsAgent && isProtectedPath(filePath) && !reportedProtectedPaths.has(filePath)) {
      reportedProtectedPaths.add(filePath);
      violations.push(`Agent branch modified protected path: ${filePath}`);
    }
  };

  const lines = String(diffText || "").split(/\r?\n/);

  for (const line of lines) {
    if (line.startsWith("diff --git ")) {
      currentFile = "";
      continue;
    }

    if (line.startsWith("--- a/")) {
      recordFile(line.slice(6).trim());
      continue;
    }

    if (line.startsWith("+++ b/")) {
      recordFile(line.slice(6).trim());
      continue;
    }

    if (line.startsWith("+++") || line.startsWith("---")) {
      continue;
    }

    const isTestOrSpecFile =
      currentFile.startsWith("tests/") ||
      currentFile.endsWith(".test.ts") ||
      currentFile.endsWith(".spec.ts");

    if (isTestOrSpecFile) {
      if (TEST_CASE_REGEX.test(line)) {
        addedTests += 1;
      } else if (REMOVED_TEST_CASE_REGEX.test(line)) {
        removedTests += 1;
      }
    }

    if (
      line.startsWith("+") &&
      CODE_FILE_REGEX.test(currentFile) &&
      !SELF_EXCLUDED_FILES.has(currentFile)
    ) {
      for (const rule of FORBIDDEN_SNIPPETS) {
        if (rule.pattern.test(line)) {
          violations.push(`${rule.label} added in ${currentFile}: ${line.slice(1).trim()}`);
        }
      }
    }
  }

  if (!allowTestRemoval && removedTests > addedTests) {
    violations.push(
      `Net test count decreased (removed ${removedTests}, added ${addedTests}). Apply human:allow-test-removal label if intentional.`
    );
  }

  return {
    ok: violations.length === 0,
    skipped: false,
    addedTests,
    removedTests,
    violations
  };
}

// nosemgrep: javascript.lang.security.detect-child-process.detect-child-process
const defaultDiffRunner = (ref) => execFileSync("git", ["diff", "--unified=0", `${ref}...HEAD`], { encoding: "utf8" });

export function runCli(env = process.env, diffRunner = defaultDiffRunner) {
  const baseRef = env.BASE_REF || "";
  if (!baseRef) {
    return { ok: true, skipped: true, addedTests: 0, removedTests: 0, violations: [] };
  }

  const diffText = diffRunner(baseRef);

  return analyzeDiffForViolations(diffText, {
    allowTestRemoval: env.ALLOW_TEST_REMOVAL === "true",
    actorIsAgent: env.ACTOR_IS_AGENT === "true"
  });
}

export function formatCliReport(result) {
  if (!result.ok) {
    return {
      exitCode: 1,
      message: ["Factory Guardrails failed:", ...result.violations.map((v) => ` - ${v}`)].join("\n")
    };
  }
  if (result.skipped) {
    return {
      exitCode: 0,
      message: "Factory Guardrails skipped (set BASE_REF=origin/main to evaluate branch diff)."
    };
  }
  return { exitCode: 0, message: "Factory Guardrails passed." };
}

/* v8 ignore start */
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const report = formatCliReport(runCli(process.env));
  if (report.exitCode !== 0) {
    console.error(report.message);
    process.exit(report.exitCode);
  }
  console.log(report.message);
}
/* v8 ignore stop */
