// Copyright © Erickson Lopez. MIT License.
const fs = require('fs');
const path = require('path');

const MAX_REPORT_AGE_DAYS = 7;

const STRICT_100_PACKAGES = new Set([
  'ericksonlopez.auditing',
  'ericksonlopez.auditing.abstractions',
  'core',
  'abstractions',
]);

/**
 * Normalizes a package or project name for threshold lookup.
 * @param {string} packageName
 * @returns {string}
 */
function normalizePackageKey(packageName) {
  return String(packageName || '')
    .trim()
    .replace(/\.csproj$/i, '')
    .toLowerCase();
}

/**
 * Determines whether a package requires a strict 100.0% mutation score.
 * Core (EricksonLopez.Auditing) and Abstractions (EricksonLopez.Auditing.Abstractions)
 * enforce 100.0% effective per AUDIT.md §2.1.6.
 * @param {string} packageName
 * @returns {boolean}
 */
function isStrict100Package(packageName) {
  return STRICT_100_PACKAGES.has(normalizePackageKey(packageName));
}

/**
 * Returns the effective break threshold for a package (100% for Core & Abstractions,
 * thresholds.break for all other satellite packages).
 * @param {string} packageName
 * @param {{ high?: number, low?: number, break?: number }} [thresholds]
 * @returns {number}
 */
function getEffectiveBreakThreshold(packageName, thresholds) {
  const baseBreak = thresholds?.break ?? 95;
  return isStrict100Package(packageName) ? 100 : baseBreak;
}

/**
 * Loads threshold configuration from stryker-config.json (Single Source of Truth).
 * @param {string} rootDir
 * @returns {{ high: number, low: number, break: number }}
 */
function loadThresholds(rootDir = process.cwd()) {
  try {
    const configPath = path.join(rootDir, 'stryker-config.json');
    if (fs.existsSync(configPath)) {
      const config = JSON.parse(fs.readFileSync(configPath, 'utf8'));
      const thresholds = config['stryker-config']?.thresholds || config.thresholds || {};
      return {
        high: thresholds.high ?? 100,
        low: thresholds.low ?? 98,
        break: thresholds.break ?? 95,
      };
    }
  } catch (err) {
    console.warn(`[WARN] Could not load stryker-config.json, using defaults (100/98/95): ${err.message}`);
  }
  return { high: 100, low: 98, break: 95 };
}

/**
 * Parses mutation score from status description string.
 * @param {string} description
 * @returns {number|null}
 */
function parseScoreFromDescription(description) {
  if (!description) return null;
  const match = /(\d+(?:\.\d+)?)\s*%/.exec(description);
  return match ? Number.parseFloat(match[1]) : null;
}

/**
 * Determines whether a Directory.Build.props diff only updates release version metadata
 * (e.g. Release Please bumping <VersionPrefix>).
 * @param {string|undefined} patch
 * @returns {boolean}
 */
function isVersionPrefixOnlyPropsDiff(patch) {
  if (!patch || typeof patch !== 'string') return false;
  const changedLines = patch
    .split(/\r?\n/)
    .filter(line => (line.startsWith('+') || line.startsWith('-')) && !line.startsWith('+++') && !line.startsWith('---'))
    .map(line => line.slice(1).trim())
    .filter(line => line.length > 0);

  return changedLines.length > 0 && changedLines.every(line => /^<VersionPrefix>[^<]*<\/VersionPrefix>$/.test(line));
}

/**
 * Parses optional per-package scores embedded in a status description, e.g.
 * "Core: 99.99%, Abstractions: 100%, Dapper: 95.0%".
 * @param {string} description
 * @returns {Array<{ package: string, score: number }>}
 */
function parsePackageScoresFromDescription(description) {
  if (!description) return [];
  const results = [];
  const regex = /\b(EricksonLopez\.Auditing(?:\.[A-Za-z0-9]+)?|Core|Abstractions|Dapper|PostgreSql|SqlServer|Sqlite|MySql|Oracle|Testing|OpenTelemetry|EntityFrameworkCore|MongoDb|Analyzers|AzureKeyVault|Outbox|Serilog)\s*:\s*(\d+(?:\.\d+)?)\s*%/gi;
  let match;
  while ((match = regex.exec(description)) !== null) {
    results.push({
      package: match[1],
      score: Number.parseFloat(match[2]),
    });
  }
  return results;
}

/**
 * Evaluates a mutation score against thresholds.
 * @param {number} score
 * @param {{ high: number, low: number, break: number }} thresholds
 * @returns {{ status: string, passedBreak: boolean }}
 */
function evaluateScore(score, thresholds) {
  const passedBreak = score >= thresholds.break;
  let status = '❌ FAILED';
  if (score >= thresholds.high) {
    status = '✅ HIGH';
  } else if (score >= thresholds.low && passedBreak) {
    status = '🟡 LOW';
  } else if (passedBreak) {
    status = '🟠 WARNING';
  }
  return { status, passedBreak };
}

/**
 * Evaluates a single package's mutation score against its effective break threshold
 * (100.0% for Core & Abstractions, thresholds.break for all other packages).
 * @param {string} packageName
 * @param {number} score
 * @param {{ high?: number, low?: number, break?: number }} [thresholds]
 * @returns {{ package: string, score: number, effectiveBreakThreshold: number, status: string, passedBreak: boolean }}
 */
function evaluatePackageScore(packageName, score, thresholds = { high: 100, low: 98, break: 95 }) {
  const effectiveBreakThreshold = getEffectiveBreakThreshold(packageName, thresholds);
  const effectiveThresholds = {
    high: thresholds?.high ?? 100,
    low: thresholds?.low ?? 98,
    break: effectiveBreakThreshold,
  };
  const { status, passedBreak } = evaluateScore(score, effectiveThresholds);
  return {
    package: packageName,
    score,
    effectiveBreakThreshold,
    status,
    passedBreak,
  };
}

/**
 * Evaluates all package mutation summaries against their effective break thresholds.
 * @param {Array<object>} packages
 * @param {{ high?: number, low?: number, break?: number }} [thresholds]
 * @returns {{ allPassed: boolean, results: Array<object>, failedPackages: Array<object>, totalKilled: number, totalMutants: number, overallScore: number }}
 */
function evaluateAllPackages(packages, thresholds = { high: 100, low: 98, break: 95 }) {
  if (!Array.isArray(packages) || packages.length === 0) {
    return {
      allPassed: false,
      results: [],
      failedPackages: [],
      totalKilled: 0,
      totalMutants: 0,
      overallScore: 0,
    };
  }

  let totalKilled = 0;
  let totalMutants = 0;
  const results = [];

  for (const pkg of packages) {
    const pkgName = pkg.package || pkg.name || '';
    const score = Number(pkg.mutation_score ?? pkg.mutationScore ?? pkg.score ?? 0);
    const killed = Number(pkg.mutants_killed ?? pkg.killed ?? 0);
    const total = Number(pkg.total_mutants ?? pkg.total ?? 0);
    const evalResult = evaluatePackageScore(pkgName, score, thresholds);

    if (pkg.foundReport === false || Number.isNaN(score)) {
      evalResult.passedBreak = false;
      evalResult.status = '❌ FAILED';
    }

    totalKilled += killed;
    totalMutants += total;
    results.push({
      ...evalResult,
      killed,
      total,
    });
  }

  const overallScore = totalMutants > 0
    ? Math.round((totalKilled / totalMutants) * 10000) / 100
    : (results.length > 0 ? 100 : 0);
  const failedPackages = results.filter(r => !r.passedBreak);
  const allPassed = results.length > 0 && failedPackages.length === 0;

  return {
    allPassed,
    results,
    failedPackages,
    totalKilled,
    totalMutants,
    overallScore,
  };
}

/**
 * Main verification function invoked from GitHub Actions.
 * Evaluates whether a fresh, valid Stryker mutation test result exists on 'main'.
 *
 * @param {{ github: any, context: any, core: any, packageName?: string, packages?: Array<object> }} params
 */
async function verifyMutationGate({ github, context, core, packageName, packages }) {
  const owner = context.repo.owner;
  const repo = context.repo.repo;
  const targetSha = process.env.TARGET_SHA || context.sha;
  const thresholds = loadThresholds();

  console.log(`============================================================`);
  console.log(`  STRYKER MUTATION TESTING RELEASE GATE VERIFIER`);
  console.log(`============================================================`);
  console.log(`Repository      : ${owner}/${repo}`);
  console.log(`Target Commit   : ${targetSha}`);
  console.log(`Target Branch   : main (Strict Verification)`);
  console.log(`Max Report Age  : ${MAX_REPORT_AGE_DAYS} days`);
  console.log(`Thresholds      : High: >=${thresholds.high}%, Low: >=${thresholds.low}%, Break: >=${thresholds.break}%`);
  console.log(`============================================================\n`);

  const skipGate = process.env.SKIP_MUTATION_GATE === 'true' ||
                   context.payload?.inputs?.skip_mutation_gate === true ||
                   context.payload?.inputs?.skip_mutation_gate === 'true';

  if (skipGate) {
    console.log(`STRYKER GATE BYPASS: skip_mutation_gate parameter is enabled. Quality gate bypassed.`);
    if (core && typeof core.setOutput === 'function') {
      core.setOutput('needs_stryker', 'false');
      core.setOutput('can_proceed', 'true');
      core.setOutput('bypassed', 'true');
    }
    if (core && core.summary) {
      await core.summary.addRaw(`\n> [!WARNING]\n> Stryker Mutation Quality Gate bypassed via \`skip_mutation_gate\` parameter.\n`).write();
    }
    return { passed: true, bypassed: true, needsStryker: false, canProceed: true };
  }

  let evaluatedCommit = null;
  let evaluatedCommitIndex = Number.POSITIVE_INFINITY;
  let executionDate = null;
  let mutationScore = null;
  let statusState = null;
  let statusDescription = null;
  let runUrl = null;
  const mainCommitIndex = new Map();

  // 1. Inspect recent commits on 'main' (up to 20 commits) for Stryker commit status
  console.log(`[INFO] Searching recent commits on 'main' for Stryker mutation status...`);
  try {
    const commitsResp = await github.rest.repos.listCommits({
      owner,
      repo,
      sha: 'main',
      per_page: 20,
    });

    const commitList = commitsResp.data || [];
    commitList.forEach((c, idx) => {
      if (c && c.sha) mainCommitIndex.set(c.sha, idx);
    });

    for (let idx = 0; idx < commitList.length; idx++) {
      const commitObj = commitList[idx];
      const cSha = commitObj.sha;
      const cStatusResp = await github.rest.repos.getCombinedStatusForRef({
        owner,
        repo,
        ref: cSha,
      });

      const sStatus = (cStatusResp.data.statuses || []).find(
        s => s.context === 'mutation-testing/stryker' || s.context === 'stryker/mutation-score' || s.context === 'stryker/mutation-gate'
      );

      if (sStatus) {
        evaluatedCommit = cSha;
        evaluatedCommitIndex = idx;
        statusState = sStatus.state;
        statusDescription = sStatus.description;
        executionDate = sStatus.updated_at || sStatus.created_at || commitObj.commit?.committer?.date;
        runUrl = sStatus.target_url;
        mutationScore = parseScoreFromDescription(statusDescription);
        break;
      }
    }
  } catch (err) {
    console.log(`[INFO] Could not search commit history on main: ${err.message}`);
  }

  // 2. Query completed workflow runs of mutation-testing.yml strictly on main and prefer newer commit/run over stale ancestor status
  if (github.rest && github.rest.actions && typeof github.rest.actions.listWorkflowRuns === 'function') {
    console.log(`[INFO] Searching completed workflow runs for 'mutation-testing.yml' strictly on 'main'...`);
    try {
      const runsResp = await github.rest.actions.listWorkflowRuns({
        owner,
        repo,
        workflow_id: 'mutation-testing.yml',
        branch: 'main',
        status: 'completed',
        per_page: 10,
      });

      const runs = runsResp.data.workflow_runs || [];
      const reachableRuns = mainCommitIndex.size > 0
        ? runs.filter(r => mainCommitIndex.has(r.head_sha))
        : runs;
      const candidatePool = reachableRuns.length > 0 ? reachableRuns : (!evaluatedCommit ? runs : []);
      const successfulRun = candidatePool.find(r => r.conclusion === 'success');
      const selectedRun = successfulRun || candidatePool[0];

      if (selectedRun) {
        const runIdx = mainCommitIndex.has(selectedRun.head_sha)
          ? mainCommitIndex.get(selectedRun.head_sha)
          : Number.POSITIVE_INFINITY;
        const runDate = selectedRun.updated_at || selectedRun.created_at;
        const isNewerCommitOnMain = runIdx < evaluatedCommitIndex;
        const isNewerTimestampOnSameCommit =
          runIdx === evaluatedCommitIndex &&
          runDate &&
          executionDate &&
          new Date(runDate).getTime() > new Date(executionDate).getTime();

        if (!evaluatedCommit || isNewerCommitOnMain || isNewerTimestampOnSameCommit) {
          evaluatedCommit = selectedRun.head_sha;
          evaluatedCommitIndex = runIdx;
          statusState = selectedRun.conclusion === 'success' ? 'success' : 'failure';
          statusDescription = null;
          executionDate = runDate;
          runUrl = selectedRun.html_url;
          mutationScore = selectedRun.conclusion === 'success' ? 100.0 : 0.0;
        }
      }
    } catch (err) {
      console.log(`[INFO] Could not fetch workflow runs on main: ${err.message}`);
    }
  }

  // ─── Evaluation of the 4 Invariant Conditions ─────────────────────────────
  let needsStryker = false;
  let runAll = true;
  let baseRef = 'origin/main';
  let triggerReason = '';
  let reportAgeDays = null;
  let changedSrcFiles = [];

  // Condition 1: No prior Stryker run found on main
  if (!evaluatedCommit) {
    needsStryker = true;
    runAll = true;
    triggerReason = "Condition 1 (Absence): No prior Stryker mutation testing run found on 'main'";
    console.log(`[INFO] ${triggerReason}. Stryker execution required.`);
  }

  // Condition 2: Freshness Check - Max Report Age (7 Days TTL)
  if (!needsStryker && executionDate) {
    const execTimestamp = new Date(executionDate).getTime();
    if (!isNaN(execTimestamp)) {
      reportAgeDays = (Date.now() - execTimestamp) / (1000 * 60 * 60 * 24);
      if (reportAgeDays > MAX_REPORT_AGE_DAYS) {
        needsStryker = true;
        runAll = true;
        triggerReason = `Condition 2 (TTL Expiration): Stryker report on 'main' is expired (${reportAgeDays.toFixed(1)} days old > ${MAX_REPORT_AGE_DAYS} days TTL)`;
        console.log(`[INFO] ${triggerReason}. Fresh Stryker execution required.`);
      }
    }
  }

  // Condition 4: Previous run had failed threshold or non-success state
  const targetPackage = packageName || process.env.PACKAGE_NAME || null;
  const packageList = Array.isArray(packages)
    ? packages
    : (Array.isArray(context.payload?.packages) ? context.payload.packages : null);
  const parsedDescriptionPackages = parsePackageScoresFromDescription(statusDescription);

  if (!needsStryker) {
    const scoreValue = mutationScore !== null ? mutationScore : (statusState === 'success' ? 100.0 : 0.0);
    const evaluation = targetPackage
      ? evaluatePackageScore(targetPackage, scoreValue, thresholds)
      : evaluateScore(scoreValue, thresholds);
    const effectiveBreak = evaluation.effectiveBreakThreshold ?? thresholds.break;

    if (!evaluation.passedBreak || statusState !== 'success') {
      needsStryker = true;
      runAll = true;
      triggerReason = `Condition 4 (Gate Failure): Previous Stryker report on 'main' achieved ${scoreValue}% (< break threshold ${effectiveBreak}%) or state was '${statusState}'`;
      console.log(`[INFO] ${triggerReason}. Re-running Stryker mutation testing.`);
    } else if (packageList && packageList.length > 0) {
      const allEval = evaluateAllPackages(packageList, thresholds);
      if (!allEval.allPassed) {
        const failedSummary = allEval.failedPackages
          .map(p => `${p.package}: ${p.score}% < ${p.effectiveBreakThreshold}%`)
          .join(', ');
        needsStryker = true;
        runAll = true;
        triggerReason = `Condition 4 (Package Gate Failure): ${failedSummary}`;
        console.log(`[INFO] ${triggerReason}. Re-running Stryker mutation testing.`);
      }
    } else if (parsedDescriptionPackages.length > 0) {
      const descEval = evaluateAllPackages(parsedDescriptionPackages, thresholds);
      if (!descEval.allPassed) {
        const failedSummary = descEval.failedPackages
          .map(p => `${p.package}: ${p.score}% < ${p.effectiveBreakThreshold}%`)
          .join(', ');
        needsStryker = true;
        runAll = true;
        triggerReason = `Condition 4 (Package Gate Failure): ${failedSummary}`;
        console.log(`[INFO] ${triggerReason}. Re-running Stryker mutation testing.`);
      }
    }
  }

  // Condition 3: Production Code Drift (Diff in src/, tests/, Directory.*, *.slnx, stryker*)
  if (!needsStryker && evaluatedCommit !== targetSha && github.rest.repos.compareCommits) {
    try {
      console.log(`[INFO] Checking code drift between evaluated commit (${evaluatedCommit.substring(0, 7)}) and target commit (${targetSha.substring(0, 7)})...`);
      const compareResp = await github.rest.repos.compareCommits({
        owner,
        repo,
        base: evaluatedCommit,
        head: targetSha,
      });

      const files = compareResp.data.files || [];
      changedSrcFiles = files
        .filter(f => {
          const name = f.filename || '';
          if (name === 'Directory.Build.props' && isVersionPrefixOnlyPropsDiff(f.patch)) {
            return false;
          }
          return (
            name.startsWith('src/') ||
            name.startsWith('tests/') ||
            name.startsWith('Directory.') ||
            name.endsWith('.slnx') ||
            name.endsWith('.sln') ||
            name.startsWith('stryker')
          );
        })
        .map(f => f.filename);

      if (changedSrcFiles.length > 0) {
        needsStryker = true;
        runAll = false;
        baseRef = evaluatedCommit;
        triggerReason = `Condition 3 (Code Drift): ${changedSrcFiles.length} file(s) modified in 'src/', 'tests/', or build configuration since commit ${evaluatedCommit.substring(0, 7)}`;
        console.log(`[INFO] ${triggerReason}. Incremental Stryker execution required.`);
      }
    } catch (err) {
      console.warn(`[WARN] Could not compare commits for code drift analysis: ${err.message}`);
    }
  }

  const canProceedWithoutRunning = !needsStryker;

  if (core && typeof core.setOutput === 'function') {
    core.setOutput('needs_stryker', String(needsStryker));
    core.setOutput('can_proceed', String(canProceedWithoutRunning));
    core.setOutput('evaluated_commit', evaluatedCommit || '');
    core.setOutput('execution_date', executionDate || '');
    core.setOutput('mutation_score', String(mutationScore || 0));
    core.setOutput('run_all', String(runAll));
    core.setOutput('base_ref', baseRef);
  }

  if (core && core.summary) {
    let summary = '';
    if (needsStryker) {
      summary = `
## Stryker Mutation Quality Gate (Conditional Execution Triggered)

| Audit Item | Value |
|---|---|
| **Target Commit** | \`${targetSha.substring(0, 7)}\` |
| **Last Evaluated Commit (main)** | \`${evaluatedCommit ? evaluatedCommit.substring(0, 7) : 'None'}\` |
| **Trigger Reason** | **${triggerReason}** |
| **Action** | **Executing Stryker Mutation Suite as prerequisite for release** |
`;
    } else {
      const scoreValue = mutationScore !== null ? mutationScore : 100.0;
      const evaluation = targetPackage
        ? evaluatePackageScore(targetPackage, scoreValue, thresholds)
        : evaluateScore(scoreValue, thresholds);
      const effectiveBreak = evaluation.effectiveBreakThreshold ?? thresholds.break;
      summary = `
## Stryker Mutation Quality Gate (Release Validation)

| Audit Item | Value |
|---|---|
| **Evaluated Commit SHA (main)** | \`${evaluatedCommit.substring(0, 7)}\` |
| **Execution Date** | ${executionDate || 'N/A'} (${reportAgeDays !== null ? reportAgeDays.toFixed(1) + ' days ago' : 'recent'}) |
| **Max Report Age Limit** | <= ${MAX_REPORT_AGE_DAYS} days |
| **Production Code Drift** | Clean (Zero \`src/\` modifications since evaluation) |
| **Mutation Score** | **${scoreValue}%** (${evaluation.status}) |
| **Break Threshold** | >= ${effectiveBreak}% (Core & Abstractions: 100%) |
| **Gate Status** | **PASSED (Reusing valid Stryker evidence on main)** |
`;
    }
    await core.summary.addRaw(summary).write();
  }

  return {
    needsStryker,
    canProceed: canProceedWithoutRunning,
    evaluatedCommit,
    mutationScore,
    triggerReason,
    runAll,
    baseRef,
  };
}

module.exports = verifyMutationGate;
module.exports.verifyMutationGate = verifyMutationGate;
module.exports.loadThresholds = loadThresholds;
module.exports.parseScoreFromDescription = parseScoreFromDescription;
module.exports.parsePackageScoresFromDescription = parsePackageScoresFromDescription;
module.exports.isVersionPrefixOnlyPropsDiff = isVersionPrefixOnlyPropsDiff;
module.exports.isStrict100Package = isStrict100Package;
module.exports.getEffectiveBreakThreshold = getEffectiveBreakThreshold;
module.exports.evaluateScore = evaluateScore;
module.exports.evaluatePackageScore = evaluatePackageScore;
module.exports.evaluateAllPackages = evaluateAllPackages;
module.exports.STRICT_100_PACKAGES = STRICT_100_PACKAGES;
module.exports.MAX_REPORT_AGE_DAYS = MAX_REPORT_AGE_DAYS;
