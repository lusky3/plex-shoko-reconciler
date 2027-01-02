import { execFileSync } from "node:child_process";
import { pathToFileURL } from "node:url";

// A line-based check of `git diff`. It counts test declarations and matches
// forbidden markers on added lines. It cannot tell that a test body was gutted
// to a trivial assertion; review has to catch that.

const DEFAULT_BASE_REF = "origin/main";

const PROTECTED_PATH_PREFIXES = [".github/workflows/"];
const PROTECTED_PATHS = new Set([
  "scripts/factory-guardrails.mjs",
  "renovate.json",
  "vitest.config.ts",
  "tsconfig.json",
  ".oxlintrc.json",
  "pnpm-workspace.yaml",
  ".npmrc",
  "global.json",
  ".config/dotnet-tools.json",
  "AGENTS.md",
  "mise.toml"
]);
// Matched on the lower-cased file name in any folder. MSBuild and NuGet pick these
// up by name wherever they sit, and each can switch off a warning or add a package
// source without touching a project file.
const PROTECTED_BASENAMES = new Set([
  "directory.build.props",
  "directory.build.targets",
  "directory.packages.props",
  ".editorconfig",
  ".globalconfig",
  "nuget.config"
]);

// Files Dependabot updates by itself. A version-only change to one of them is
// allowed when Dependabot is the only author; see linesAreDependabotExempt.
const DEPENDABOT_VERSION_FILES = new Set(["global.json", ".config/dotnet-tools.json", "mise.toml"]);

const JS_FILE = /\.[cm]?[jt]sx?$/;
const CS_FILE = /\.cs$/;
const MSBUILD_FILE = /\.(?:(?:cs|fs|vb)proj|props|targets)$/;
const ANY_CODE_FILE = /\.(?:[cm]?[jt]sx?|cs|php|kt|java|py|rs|go)$/;

const JS_TEST_FILE = /^tests\/|\.(?:test|spec)\.[cm]?[jt]sx?$/;
const CS_TEST_FILE = /(?:^|\/)(?:[^/]*\.)?Tests?\/.+\.cs$/;

const DISABLING_MODIFIERS = "(?:skip|only|skipIf|runIf|todo|fails)";

// Patterns are tested against the added line without its leading "+". Most are
// unanchored: JavaScript and C# both accept line terminators git does not split
// on, so a marker can sit in the middle of what git shows as one line.
const FORBIDDEN_SNIPPETS = [
  {
    files: JS_FILE,
    pattern: new RegExp(`\\.\\s*${DISABLING_MODIFIERS}\\s*[(\`]|\\[\\s*["'\`]${DISABLING_MODIFIERS}["'\`]\\s*\\]`),
    label: "Skipped, focused, todo or inverted test"
  },
  {
    files: JS_FILE,
    pattern: /(?:^|[^\w$.])x(?:it|test|describe)\s*[(`]/,
    label: "Skipped test (x-prefixed alias)"
  },
  { files: JS_FILE, pattern: /@ts-(?:ignore|expect-error|nocheck)\b/, label: "TypeScript check suppression" },
  { files: ANY_CODE_FILE, pattern: /\b(?:oxlint|eslint)-disable\b/, label: "Linter suppression comment" },
  { files: ANY_CODE_FILE, pattern: /@Suppress(?:Warnings)\b/, label: "Warning suppression annotation" },
  {
    files: CS_FILE,
    pattern: /\[[^\]]*\b(?:Fact|Theory)(?:Attribute)?\s*\([^)]*\bSkip\w*\s*=(?!=)/,
    label: "Skipped xUnit test"
  },
  {
    files: CS_TEST_FILE,
    pattern: /\bSkip(?:When|Unless|Type|Exceptions)?\s*=(?!=)|\bExplicit\s*=\s*true\b|\bAssert\s*\.\s*Skip(?:When|Unless)?\s*\(/,
    label: "Skipped xUnit test"
  },
  { files: CS_FILE, pattern: /#\s*pragma\s+warning\s+disable\b/, label: "Compiler warning suppression pragma" },
  { files: CS_FILE, pattern: /#\s*nullable\s+disable\b/, label: "Nullable context disabled" },
  { files: CS_FILE, pattern: /\b(?:Unconditional)?SuppressMessage(?:Attribute)?\b/, label: "Analyzer suppression attribute" },
  { files: CS_FILE, pattern: /\[\s*(?:\w+\.)*Ignore(?:Attribute)?\s*[\](,]/, label: "Ignored test attribute" },
  { files: MSBUILD_FILE, pattern: /\bNoWarn\b/i, label: "NoWarn in an MSBuild file" },
  { files: MSBUILD_FILE, pattern: /\bWarningsNotAsErrors\b/i, label: "WarningsNotAsErrors in an MSBuild file" },
  {
    files: MSBUILD_FILE,
    pattern: /<\s*Nullable\b[^>]*>(?!\s*enable\s*<)[^<]*</i,
    label: "Nullable checking weakened in an MSBuild file"
  },
  {
    files: MSBUILD_FILE,
    pattern: /<\s*(?:RunAnalyzers(?:DuringBuild)?|EnableNETAnalyzers)\b[^>]*>\s*false\b/i,
    label: "Analyzers turned off in an MSBuild file"
  },
  { files: MSBUILD_FILE, pattern: /<\s*WarningLevel\b/i, label: "WarningLevel in an MSBuild file" }
];

const JS_TEST_DECLARATION =
  /^\s*(?:(?:it|test)(?:\.(?:concurrent|sequential|each|for))*|describe(?:\.(?:concurrent|sequential|shuffle))*\.(?:each|for))\s*[(`]/;
const CS_TEST_DECLARATION = /^\s*\[(?:[^\]]*,)?\s*(?:Xunit\.)?(?:Fact|Theory)(?:Attribute)?\s*[\](,]/;

const TREAT_WARNINGS_ANY = /<\s*\w*TreatWarningsAsErrors\b/i;
const TREAT_WARNINGS_TRUE = /<TreatWarningsAsErrors>\s*true\s*<\/TreatWarningsAsErrors>/;

const PACKAGE_ELEMENT = /<\s*(?:PackageReference|PackageVersion|GlobalPackageReference)\b/i;
const PACKAGE_NAME_ATTRIBUTE = /\b(?:Include|Update)\s*=\s*"([^"]+)"/i;
const PACKAGE_VERSION_ATTRIBUTE = /\bVersion\s*=\s*"([^"]+)"/i;
// A floating version ("6.*") or a range ("[6.0,)") resolves to whatever is newest
// at restore time. "$(Property)" is left alone: it names a version set elsewhere.
const UNPINNED_NUGET_VERSION = /\*|^\s*[[(]/;

const DEPENDENCY_SECTIONS = ["dependencies", "devDependencies", "optionalDependencies", "peerDependencies"];
const EXACT_VERSION = /^v?\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$/;
const NPM_ALIAS_PREFIX = /^npm:(?:@[^/]+\/)?[^@]+@/;

const USES_LINE = /^(\s*(?:-\s+)?uses:\s*)(["']?)([^\s@"'#]+)@([^\s"'#]+)\2\s*(?:#.*)?$/;
const FULL_COMMIT_SHA = /^[0-9a-f]{40}$/;
const VERSION_TOKEN = /\d+(?:\.\d+)*(?:-[0-9A-Za-z.]+)?/g;

const AGENT_IDENTITY = /\[bot\]|@anthropic\.com\b|\bbot@renovateapp\.com\b|^github-actions\b|^claude(?:\s+code)?$/i;
// Dependabot commits are authored by dependabot[bot]. GitHub signs them on its
// behalf, so the committer is usually "GitHub <noreply@github.com>".
const DEPENDABOT_IDENTITY = /^dependabot\[bot\]$|^\d+\+dependabot\[bot\]@users\.noreply\.github\.com$/i;
const GITHUB_COMMITTER = { name: /^GitHub$/, email: /^noreply@github\.com$/ };
const DEPENDABOT_LOGIN = "dependabot[bot]";

const FIELD_SEPARATOR = "\u001f";
const TRAILER_SEPARATOR = "\u001e";
const LOG_FORMAT = "--format=%an%x1f%ae%x1f%cn%x1f%ce%x1f%(trailers:key=Co-authored-by,valueonly=true,unfold=true,separator=%x1e)";

const SIMPLE_ESCAPES = { n: "\n", t: "\t", r: "\r", a: "\u0007", b: "\b", f: "\f", v: "\v" };

function isProtectedPath(filePath) {
  return (
    PROTECTED_PATHS.has(filePath) ||
    PROTECTED_BASENAMES.has(filePath.slice(filePath.lastIndexOf("/") + 1).toLowerCase()) ||
    PROTECTED_PATH_PREFIXES.some((prefix) => filePath.startsWith(prefix))
  );
}

// Git wraps a path in double quotes and C-escapes it when it holds quotes,
// control characters or (by default) non-ASCII bytes.
function unquoteGitPath(raw) {
  const text = raw.trim();
  if (!/^".*"$/.test(text)) {
    return text;
  }
  const chars = Array.from(text.slice(1, -1));
  const bytes = [];
  for (let i = 0; i < chars.length; i += 1) {
    if (chars[i] !== "\\") {
      bytes.push(...Buffer.from(chars[i], "utf8"));
      continue;
    }
    const octal = chars.slice(i + 1, i + 4).join("");
    if (/^[0-7]{3}$/.test(octal)) {
      bytes.push(Number.parseInt(octal, 8));
      i += 3;
    } else {
      i += 1;
      bytes.push(...Buffer.from(SIMPLE_ESCAPES[chars[i]] ?? chars[i] ?? "", "utf8"));
    }
  }
  return Buffer.from(bytes).toString("utf8");
}

// With --no-renames both sides of "diff --git a/P b/P" name the same path, so the
// line can be split without guessing where a path that contains spaces ends.
function pathFromDiffGitLine(line) {
  const rest = line.slice("diff --git ".length);
  const quoted = /^"((?:[^"\\]|\\.)*)" "(?:[^"\\]|\\.)*"$/.exec(rest);
  if (quoted) {
    return unquoteGitPath(`"${quoted[1]}"`).slice(2);
  }
  const length = (rest.length - 5) / 2;
  const candidate = rest.slice(2, 2 + length);
  return rest === `a/${candidate} b/${candidate}` ? candidate : "";
}

function pathFromFileLine(line) {
  const path = unquoteGitPath(line.slice(4));
  return path === "/dev/null" ? "" : path.slice(2);
}

function parseVersion(text) {
  const match = /^v?(\d+(?:\.\d+)*)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/.exec(String(text).trim());
  if (!match) {
    return null;
  }
  return {
    numbers: match[1].split(".").map(Number),
    prerelease: match[2] ? match[2].split(".") : []
  };
}

function comparePrerelease(left, right) {
  if (left.length === 0 || right.length === 0) {
    return right.length - left.length;
  }
  for (let i = 0; i < Math.max(left.length, right.length); i += 1) {
    if (left[i] === undefined || right[i] === undefined) {
      return left[i] === undefined ? -1 : 1;
    }
    const leftNumeric = /^\d+$/.test(left[i]);
    const rightNumeric = /^\d+$/.test(right[i]);
    if (leftNumeric && rightNumeric) {
      if (Number(left[i]) !== Number(right[i])) {
        return Number(left[i]) - Number(right[i]);
      }
    } else if (leftNumeric !== rightNumeric) {
      return leftNumeric ? -1 : 1;
    } else if (left[i] !== right[i]) {
      return left[i] < right[i] ? -1 : 1;
    }
  }
  return 0;
}

/**
 * Compares two versions numerically, segment by segment. A pre-release ranks
 * below the release it leads to.
 * @param {string} left
 * @param {string} right
 * @returns {number | null} negative, zero or positive; null when either side is not a plain version.
 */
export function compareVersions(left, right) {
  const a = parseVersion(left);
  const b = parseVersion(right);
  if (!a || !b) {
    return null;
  }
  for (let i = 0; i < Math.max(a.numbers.length, b.numbers.length); i += 1) {
    const difference = (a.numbers[i] ?? 0) - (b.numbers[i] ?? 0);
    if (difference !== 0) {
      return difference;
    }
  }
  return comparePrerelease(a.prerelease, b.prerelease);
}

const isDowngrade = (from, to) => (compareVersions(to, from) ?? 0) < 0;

function parseJsonObject(text) {
  if (text === null) {
    return {};
  }
  try {
    const value = JSON.parse(text);
    return value && typeof value === "object" && !Array.isArray(value) ? value : null;
  } catch {
    return null;
  }
}

const comparableSpec = (spec) => spec.replace(NPM_ALIAS_PREFIX, "").replace(/^[\^~<>=\s]+/, "");
const sortedEntries = (value) => JSON.stringify(Object.entries(value ?? {}).toSorted(([a], [b]) => (a < b ? -1 : 1)));

function analyzePackageJson(filePath, versions, actorIsAgent, violations) {
  const before = parseJsonObject(versions.before) ?? {};
  const after = parseJsonObject(versions.after);
  if (!after) {
    violations.push(`${filePath} is not a JSON object; dependency rules cannot be checked`);
    return;
  }

  const previousSpec = (name) => {
    for (const section of DEPENDENCY_SECTIONS) {
      const spec = before[section]?.[name];
      if (typeof spec === "string") {
        return spec;
      }
    }
    return undefined;
  };

  for (const section of DEPENDENCY_SECTIONS) {
    for (const [name, spec] of Object.entries(after[section] ?? {})) {
      const previous = previousSpec(name);
      if (spec === previous) {
        continue;
      }
      if (typeof spec !== "string" || !EXACT_VERSION.test(spec.replace(NPM_ALIAS_PREFIX, ""))) {
        violations.push(`Dependency ${name} in ${filePath} is not pinned to an exact version: ${spec}`);
      } else if (previous !== undefined && isDowngrade(comparableSpec(previous), comparableSpec(spec))) {
        violations.push(`Dependency ${name} in ${filePath} downgraded from ${previous} to ${spec}`);
      }
    }
  }

  if (actorIsAgent && sortedEntries(before.scripts) !== sortedEntries(after.scripts)) {
    violations.push(`Agent branch modified protected path: ${filePath} (scripts)`);
  }
}

function packageFromLine(text) {
  if (!PACKAGE_ELEMENT.test(text)) {
    return null;
  }
  const name = PACKAGE_NAME_ATTRIBUTE.exec(text);
  const version = PACKAGE_VERSION_ATTRIBUTE.exec(text);
  return name && version ? { name: name[1], version: version[1] } : null;
}

// Dependabot's own pull requests change protected files in two narrow ways: they
// swap the pinned ref of a `uses:` line, and they bump a version in a tool file.
// Anything else in a protected file stays a violation.
function linesAreDependabotExempt(filePath, removed, added) {
  if (removed.length === 0 || removed.length !== added.length) {
    return false;
  }
  if (filePath.startsWith(".github/workflows/")) {
    return removed.every((line, index) => {
      const from = USES_LINE.exec(line);
      const to = USES_LINE.exec(added[index]);
      return Boolean(from && to && from[1] === to[1] && from[3] === to[3] && FULL_COMMIT_SHA.test(to[4]));
    });
  }
  if (DEPENDABOT_VERSION_FILES.has(filePath)) {
    return removed.every(
      (line, index) =>
        line !== added[index] && line.replace(VERSION_TOKEN, "<v>") === added[index].replace(VERSION_TOKEN, "<v>")
    );
  }
  return false;
}

/**
 * @typedef {object} GuardrailOptions
 * @property {boolean} [allowTestRemoval] a maintainer approved a lower test count
 * @property {boolean} [actorIsAgent] apply the protected-path rule
 * @property {(path: string) => { before: string | null, after: string | null }} [readFileVersions]
 *   reads a file at the merge base and at HEAD; package.json rules need it and are not evaluated without it
 * @property {(path: string) => boolean} [isDependabotOnly] true when Dependabot opened the pull request and is the only author of changes to the path
 */

/**
 * @param {string | undefined} diffText output of `git diff --unified=0 --no-renames --text`
 * @param {GuardrailOptions} [options]
 */
export function analyzeDiffForViolations(diffText, options = {}) {
  const allowTestRemoval = Boolean(options.allowTestRemoval);
  const actorIsAgent = Boolean(options.actorIsAgent);

  const violations = [];
  const reportedProtectedPaths = new Set();
  let addedTests = 0;
  let removedTests = 0;
  let file = null;

  const reportProtected = (filePath) => {
    if (actorIsAgent && isProtectedPath(filePath) && !reportedProtectedPaths.has(filePath)) {
      reportedProtectedPaths.add(filePath);
      violations.push(`Agent branch modified protected path: ${filePath}`);
    }
  };

  const finishFile = () => {
    if (!file) {
      return;
    }
    const { path, removed, added } = file;
    for (const otherPath of file.otherPaths) {
      reportProtected(otherPath);
    }
    const exempt =
      isProtectedPath(path) &&
      linesAreDependabotExempt(path, removed, added) &&
      Boolean(options.isDependabotOnly?.(path));
    if (!exempt) {
      reportProtected(path);
    }

    if (MSBUILD_FILE.test(path)) {
      const removedTrue = removed.filter((text) => TREAT_WARNINGS_TRUE.test(text)).length;
      const addedTrue = added.filter((text) => TREAT_WARNINGS_TRUE.test(text)).length;
      if (!file.deleted && removedTrue > addedTrue) {
        violations.push(`TreatWarningsAsErrors removed from ${path}`);
      }
      const previousVersions = new Map();
      for (const text of removed) {
        const reference = packageFromLine(text);
        if (reference) {
          previousVersions.set(reference.name.toLowerCase(), reference.version);
        }
      }
      for (const text of added) {
        const reference = packageFromLine(text);
        const previous = reference && previousVersions.get(reference.name.toLowerCase());
        if (previous && isDowngrade(previous, reference.version)) {
          violations.push(`Dependency ${reference.name} in ${path} downgraded from ${previous} to ${reference.version}`);
        }
        if (reference && UNPINNED_NUGET_VERSION.test(reference.version)) {
          violations.push(`Dependency ${reference.name} in ${path} is not pinned to an exact version: ${reference.version}`);
        }
      }
    }

    if (/(?:^|\/)package\.json$/.test(path) && options.readFileVersions) {
      analyzePackageJson(path, options.readFileVersions(path), actorIsAgent, violations);
    }
    file = null;
  };

  const checkAddedLine = (text) => {
    const { path } = file;
    const labels = new Set();
    for (const rule of FORBIDDEN_SNIPPETS) {
      if (rule.files.test(path) && rule.pattern.test(text) && !labels.has(rule.label)) {
        labels.add(rule.label);
        violations.push(`${rule.label} added in ${path}: ${text.trim()}`);
      }
    }
    if (MSBUILD_FILE.test(path) && TREAT_WARNINGS_ANY.test(text) && !TREAT_WARNINGS_TRUE.test(text)) {
      violations.push(`TreatWarningsAsErrors weakened in ${path}: ${text.trim()}`);
    }
  };

  const isTestDeclaration = (text) =>
    (JS_TEST_FILE.test(file.path) && JS_TEST_DECLARATION.test(text)) ||
    (CS_TEST_FILE.test(file.path) && CS_TEST_DECLARATION.test(text));

  for (const line of String(diffText || "").split(/\r?\n/)) {
    // Content lines always start with "+", "-", " " or "\", so this prefix can
    // only be a real file header.
    if (line.startsWith("diff --git ")) {
      finishFile();
      file = { path: pathFromDiffGitLine(line), otherPaths: [], inHeader: true, deleted: false, removed: [], added: [] };
      continue;
    }
    if (!file) {
      continue;
    }

    if (file.inHeader) {
      if (line.startsWith("@@")) {
        file.inHeader = false;
        continue;
      }
      if (line.startsWith("--- ") || line.startsWith("+++ ")) {
        file.path ||= pathFromFileLine(line);
        continue;
      }
      if (line.startsWith("deleted file mode")) {
        file.deleted = true;
        continue;
      }
      const renamed = /^(?:rename|copy) (from|to) (.+)$/.exec(line);
      if (renamed) {
        const renamedPath = unquoteGitPath(renamed[2]);
        if (renamed[1] === "to") {
          file.path ||= renamedPath;
        } else {
          file.otherPaths.push(renamedPath);
        }
        continue;
      }
    }

    // Past the first hunk header a line that starts with "+++" or "---" is
    // content: an added line whose text begins with "++", or a removed "--".
    const text = line.slice(1);
    if (line.startsWith("+")) {
      file.added.push(text);
      if (isTestDeclaration(text)) {
        addedTests += 1;
      }
      checkAddedLine(text);
    } else if (line.startsWith("-")) {
      file.removed.push(text);
      if (isTestDeclaration(text)) {
        removedTests += 1;
      }
    }
  }
  finishFile();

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
    violations,
    agentReasons: /** @type {string[]} */ ([])
  };
}

function parseCommitLog(logText) {
  return String(logText || "")
    .split(/\r?\n/)
    .filter((line) => line.includes(FIELD_SEPARATOR))
    .map((line) => {
      const [authorName = "", authorEmail = "", committerName = "", committerEmail = "", trailers = ""] =
        line.split(FIELD_SEPARATOR);
      const coAuthors = trailers.split(TRAILER_SEPARATOR).map((value) => value.trim()).filter(Boolean);
      return { authorName, authorEmail, committerName, committerEmail, coAuthors };
    });
}

/**
 * Lists the bot identities that authored, committed or co-authored a commit.
 * @param {string} logText output of `git log` with LOG_FORMAT
 * @returns {string[]}
 */
export function findAgentIdentities(logText) {
  const found = new Set();
  for (const entry of parseCommitLog(logText)) {
    if (AGENT_IDENTITY.test(entry.authorName) || AGENT_IDENTITY.test(entry.authorEmail)) {
      found.add(entry.authorName);
    }
    if (AGENT_IDENTITY.test(entry.committerName) || AGENT_IDENTITY.test(entry.committerEmail)) {
      found.add(entry.committerName);
    }
    for (const coAuthor of entry.coAuthors) {
      if (AGENT_IDENTITY.test(coAuthor)) {
        found.add(coAuthor);
      }
    }
  }
  return [...found];
}

function isDependabotOnlyLog(logText) {
  const commits = parseCommitLog(logText);
  return (
    commits.length > 0 &&
    commits.every(
      (entry) =>
        (DEPENDABOT_IDENTITY.test(entry.authorName) || DEPENDABOT_IDENTITY.test(entry.authorEmail)) &&
        (DEPENDABOT_IDENTITY.test(entry.committerName) ||
          DEPENDABOT_IDENTITY.test(entry.committerEmail) ||
          (GITHUB_COMMITTER.name.test(entry.committerName) && GITHUB_COMMITTER.email.test(entry.committerEmail))) &&
        entry.coAuthors.length === 0
    )
  );
}

function failure(message) {
  return { ok: false, skipped: false, addedTests: 0, removedTests: 0, violations: [message], agentReasons: [] };
}

function tryGit(git, args) {
  try {
    return git(args);
  } catch {
    return null;
  }
}

// nosemgrep: javascript.lang.security.detect-child-process.detect-child-process
const defaultGit = (args) => execFileSync("git", args, { encoding: "utf8", maxBuffer: 512 * 1024 * 1024 });

/**
 * @param {Record<string, string | undefined>} [env]
 * @param {(args: string[]) => string} [git] runs git and returns stdout; throws on a non-zero exit
 */
export function runCli(env = process.env, git = defaultGit) {
  const baseRef = env.BASE_REF || DEFAULT_BASE_REF;

  if (tryGit(git, ["rev-parse", "--verify", "--quiet", `${baseRef}^{commit}`]) === null) {
    const slash = baseRef.indexOf("/");
    const fetchHint = slash > 0 ? `git fetch ${baseRef.slice(0, slash)} ${baseRef.slice(slash + 1)}` : "git fetch";
    return failure(
      `Base ref "${baseRef}" does not resolve to a commit. Fetch it first (${fetchHint}) or set BASE_REF to the branch this work started from.`
    );
  }

  const mergeBase = tryGit(git, ["merge-base", baseRef, "HEAD"])?.trim();
  if (!mergeBase) {
    return failure(
      `No common ancestor between "${baseRef}" and HEAD. Fetch the full history first (git fetch --unshallow).`
    );
  }

  const diffText = git([
    "diff",
    "--unified=0",
    "--no-renames",
    "--text",
    "--no-ext-diff",
    "--no-textconv",
    "--no-color",
    "--src-prefix=a/",
    "--dst-prefix=b/",
    mergeBase,
    "HEAD"
  ]);

  const agentReasons = [];
  if (env.ACTOR_IS_AGENT === "true") {
    agentReasons.push("ACTOR_IS_AGENT=true");
  }
  for (const identity of findAgentIdentities(git(["log", LOG_FORMAT, `${baseRef}..HEAD`]))) {
    agentReasons.push(`commit identity ${identity}`);
  }

  const result = analyzeDiffForViolations(diffText, {
    allowTestRemoval: env.ALLOW_TEST_REMOVAL === "true",
    actorIsAgent: agentReasons.length > 0,
    readFileVersions: (path) => ({
      before: tryGit(git, ["show", `${mergeBase}:${path}`]),
      after: tryGit(git, ["show", `HEAD:${path}`])
    }),
    isDependabotOnly: (path) =>
      env.PR_AUTHOR_LOGIN === DEPENDABOT_LOGIN &&
      isDependabotOnlyLog(git(["log", LOG_FORMAT, `${baseRef}..HEAD`, "--", path]))
  });
  result.agentReasons = agentReasons;
  return result;
}

export function formatCliReport(result) {
  if (!result.ok) {
    const lines = ["Factory Guardrails failed:", ...result.violations.map((v) => ` - ${v}`)];
    if (result.agentReasons.length > 0) {
      lines.push(`Treated as agent-authored because of: ${result.agentReasons.join(", ")}`);
    }
    return { exitCode: 1, message: lines.join("\n") };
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
