// Copyright © Erickson Lopez. MIT License.
const assert = require('assert');
const {
  loadThresholds,
  parseScoreFromDescription,
  getEffectiveBreakThreshold,
  evaluateScore,
  evaluatePackageScore,
  evaluateAllPackages,
  verifyMutationGate,
  MAX_REPORT_AGE_DAYS
} = require('./verify-mutation-gate');

console.log('Running tests for verify-mutation-gate.js (4 Invariant Conditions)...\n');

const describe = (name, fn) => fn();
const it = (name, fn) => fn();

describe('verify-mutation-gate unit tests', () => {
  // Test 1: loadThresholds from stryker-config.json
  it('loadThresholds loads correct values from stryker-config.json', () => {
    const thresholds = loadThresholds();
    assert.strictEqual(thresholds.high, 100, 'Threshold high should be 100');
    assert.strictEqual(thresholds.low, 98, 'Threshold low should be 98');
    assert.strictEqual(thresholds.break, 95, 'Threshold break should be 95');
    console.log('✅ Test 1 Passed: loadThresholds loads correct values from stryker-config.json');
  });

  // Test 2: parseScoreFromDescription
  it('parseScoreFromDescription correctly extracts numeric percentage', () => {
    assert.strictEqual(parseScoreFromDescription('Stryker: 100% (240/240 killed) - ✅ HIGH'), 100);
    assert.strictEqual(parseScoreFromDescription('Stryker: 98.5% (200/203 killed) - 🟡 LOW'), 98.5);
    assert.strictEqual(parseScoreFromDescription('Stryker: 95.0% - 🟠 WARNING'), 95.0);
    assert.strictEqual(parseScoreFromDescription('Stryker: 94.2% - ❌ FAILED'), 94.2);
    assert.strictEqual(parseScoreFromDescription(null), null);
    assert.strictEqual(parseScoreFromDescription('No percentage here'), null);
    console.log('✅ Test 2 Passed: parseScoreFromDescription correctly extracts numeric percentage');
  });

  // Test 3: evaluateScore
  it('evaluateScore correctly categorizes scores and break gate', () => {
    const thresholds = { high: 100, low: 98, break: 95 };

    const resHigh = evaluateScore(100, thresholds);
    assert.strictEqual(resHigh.status, '✅ HIGH');
    assert.strictEqual(resHigh.passedBreak, true);

    const resLow = evaluateScore(98.5, thresholds);
    assert.strictEqual(resLow.status, '🟡 LOW');
    assert.strictEqual(resLow.passedBreak, true);

    const resWarn = evaluateScore(96.0, thresholds);
    assert.strictEqual(resWarn.status, '🟠 WARNING');
    assert.strictEqual(resWarn.passedBreak, true);

    const resBreakExact = evaluateScore(95.0, thresholds);
    assert.strictEqual(resBreakExact.status, '🟠 WARNING');
    assert.strictEqual(resBreakExact.passedBreak, true);

    const resFail = evaluateScore(94.9, thresholds);
    assert.strictEqual(resFail.status, '❌ FAILED');
    assert.strictEqual(resFail.passedBreak, false);

    console.log('✅ Test 3 Passed: evaluateScore correctly categorizes scores and break gate');
  });
});

(async () => {
  // Test 4: verifyMutationGate with valid fresh evidence on main
  {
    const mockContext = {
      repo: { owner: 'ericksonlopezf', repo: 'dotnet-shared-kernel' },
      sha: 'fresh1234567890'
    };

    const freshDate = new Date().toISOString();

    const mockGithub = {
      rest: {
        repos: {
          listCommits: async () => ({
            data: [{ sha: 'fresh1234567890' }]
          }),
          getCombinedStatusForRef: async ({ ref }) => {
            if (ref === 'fresh1234567890') {
              return {
                data: {
                  statuses: [
                    {
                      context: 'mutation-testing/stryker',
                      state: 'success',
                      description: 'Score: 100.0% (8/8 packages >= 95%) - ✅ HIGH',
                      updated_at: freshDate,
                      target_url: 'https://github.com/ericksonlopezf/dotnet-shared-kernel/actions/runs/12345'
                    }
                  ]
                }
              };
            }
            return { data: { statuses: [] } };
          }
        }
      }
    };

    const outputs = {};
    const mockCore = {
      setOutput: (k, v) => { outputs[k] = v; }
    };

    const res = await verifyMutationGate({ github: mockGithub, context: mockContext, core: mockCore });
    assert.strictEqual(res.needsStryker, false, 'Should not need Stryker when valid evidence exists');
    assert.strictEqual(res.canProceed, true, 'Should allow publication without re-running Stryker');
    assert.strictEqual(outputs.needs_stryker, 'false');
    assert.strictEqual(outputs.can_proceed, 'true');
    console.log('✅ Test 4 Passed: verifyMutationGate reuses valid fresh Stryker evidence on main');
  }

  // Test 5: Condition 1 - No prior run on main -> needs_stryker = true
  {
    const mockContext = {
      repo: { owner: 'ericksonlopezf', repo: 'dotnet-shared-kernel' },
      sha: 'notfound123'
    };

    const mockGithub = {
      rest: {
        repos: {
          listCommits: async () => ({ data: [] }),
        },
        actions: {
          listWorkflowRuns: async () => ({ data: { workflow_runs: [] } })
        }
      }
    };

    const outputs = {};
    const mockCore = {
      setOutput: (k, v) => { outputs[k] = v; }
    };

    const res = await verifyMutationGate({ github: mockGithub, context: mockContext, core: mockCore });
    assert.strictEqual(res.needsStryker, true, 'Condition 1: Must trigger Stryker when no evidence is found');
    assert.strictEqual(res.canProceed, false);
    assert.strictEqual(outputs.needs_stryker, 'true');
    assert.strictEqual(outputs.can_proceed, 'false');
    console.log('✅ Test 5 Passed: Condition 1 (No Prior Run) triggers needs_stryker');
  }

  // Test 6: Condition 2 - Expired report (> 7 days TTL) -> needs_stryker = true
  {
    const mockContext = {
      repo: { owner: 'ericksonlopezf', repo: 'dotnet-shared-kernel' },
      sha: 'expired123'
    };

    // 26 days old (incident scenario)
    const oldDate = new Date(Date.now() - 26 * 24 * 60 * 60 * 1000).toISOString();

    const mockGithub = {
      rest: {
        repos: {
          listCommits: async () => ({
            data: [{ sha: 'expired123' }]
          }),
          getCombinedStatusForRef: async () => ({
            data: {
              statuses: [
                {
                  context: 'mutation-testing/stryker',
                  state: 'success',
                  description: 'Score: 100.0% - ✅ HIGH',
                  updated_at: oldDate,
                  target_url: 'https://github.com/ericksonlopezf/dotnet-shared-kernel/actions/runs/999'
                }
              ]
            }
          })
        }
      }
    };

    const outputs = {};
    const mockCore = {
      setOutput: (k, v) => { outputs[k] = v; }
    };

    const res = await verifyMutationGate({ github: mockGithub, context: mockContext, core: mockCore });
    assert.strictEqual(res.needsStryker, true, 'Condition 2: Expired report must trigger Stryker');
    assert.strictEqual(res.canProceed, false);
    assert.strictEqual(outputs.needs_stryker, 'true');
    assert.strictEqual(outputs.can_proceed, 'false');
    console.log('✅ Test 6 Passed: Condition 2 (TTL Expired) triggers needs_stryker');
  }

  // Test 7: Condition 3 - Production code drift in src/ -> needs_stryker = true
  {
    const mockContext = {
      repo: { owner: 'ericksonlopezf', repo: 'dotnet-shared-kernel' },
      sha: 'targetSha789'
    };

    const freshDate = new Date().toISOString();

    const mockGithub = {
      rest: {
        repos: {
          listCommits: async () => ({
            data: [{ sha: 'baseSha123' }]
          }),
          getCombinedStatusForRef: async () => ({
            data: {
              statuses: [
                {
                  context: 'mutation-testing/stryker',
                  state: 'success',
                  description: 'Score: 100.0% - ✅ HIGH',
                  updated_at: freshDate,
                  target_url: 'https://github.com/ericksonlopezf/dotnet-shared-kernel/actions/runs/1000'
                }
              ]
            }
          }),
          compareCommits: async () => ({
            data: {
              files: [
                { filename: 'src/EricksonLopez.SharedKernel/Domain/Entity.cs' },
                { filename: 'README.md' }
              ]
            }
          })
        }
      }
    };

    const outputs = {};
    const mockCore = {
      setOutput: (k, v) => { outputs[k] = v; }
    };

    const res = await verifyMutationGate({ github: mockGithub, context: mockContext, core: mockCore });
    assert.strictEqual(res.needsStryker, true, 'Condition 3: Code drift in src/ must trigger Stryker');
    assert.strictEqual(res.canProceed, false);
    assert.strictEqual(outputs.needs_stryker, 'true');
    console.log('✅ Test 7 Passed: Condition 3 (Production Code Drift) triggers needs_stryker');
  }

  // Test 8: Condition 4 - Prior run below break threshold (< 95%) -> needs_stryker = true
  {
    const mockContext = {
      repo: { owner: 'ericksonlopezf', repo: 'dotnet-shared-kernel' },
      sha: 'failedScore123'
    };

    const freshDate = new Date().toISOString();

    const mockGithub = {
      rest: {
        repos: {
          listCommits: async () => ({
            data: [{ sha: 'failedScore123' }]
          }),
          getCombinedStatusForRef: async () => ({
            data: {
              statuses: [
                {
                  context: 'mutation-testing/stryker',
                  state: 'failure',
                  description: 'Score: 92.4% (< 95%) - ❌ FAILED',
                  updated_at: freshDate,
                  target_url: 'https://github.com/ericksonlopezf/dotnet-shared-kernel/actions/runs/1001'
                }
              ]
            }
          })
        }
      }
    };

    const outputs = {};
    const mockCore = {
      setOutput: (k, v) => { outputs[k] = v; }
    };

    const res = await verifyMutationGate({ github: mockGithub, context: mockContext, core: mockCore });
    assert.strictEqual(res.needsStryker, true, 'Condition 4: Failed threshold must trigger Stryker');
    assert.strictEqual(res.canProceed, false);
    assert.strictEqual(outputs.needs_stryker, 'true');
    console.log('✅ Test 8 Passed: Condition 4 (Score Regression / Gate Failure) triggers needs_stryker');
  }

  // Test 9: skip_mutation_gate emergency bypass
  {
    process.env.SKIP_MUTATION_GATE = 'true';
    const mockContext = {
      repo: { owner: 'ericksonlopezf', repo: 'dotnet-shared-kernel' },
      sha: 'bypass123'
    };

    const outputs = {};
    const mockCore = {
      setOutput: (k, v) => { outputs[k] = v; }
    };

    const res = await verifyMutationGate({ github: {}, context: mockContext, core: mockCore });
    assert.strictEqual(res.needsStryker, false);
    assert.strictEqual(res.canProceed, true);
    assert.strictEqual(res.bypassed, true);
    delete process.env.SKIP_MUTATION_GATE;
    console.log('✅ Test 9 Passed: skip_mutation_gate bypass functions correctly');
  }

  // Test 10: getEffectiveBreakThreshold enforces 100% for Core & Abstractions and 95% for all 14 satellites
  {
    const thresholds = { high: 100, low: 98, break: 95 };
    assert.strictEqual(getEffectiveBreakThreshold('EricksonLopez.Auditing', thresholds), 100);
    assert.strictEqual(getEffectiveBreakThreshold('Core', thresholds), 100);
    assert.strictEqual(getEffectiveBreakThreshold('EricksonLopez.Auditing.Abstractions', thresholds), 100);
    assert.strictEqual(getEffectiveBreakThreshold('Abstractions', thresholds), 100);

    const satellites = [
      'EricksonLopez.Auditing.Analyzers',
      'EricksonLopez.Auditing.AzureKeyVault',
      'EricksonLopez.Auditing.Outbox',
      'EricksonLopez.Auditing.Dapper',
      'EricksonLopez.Auditing.PostgreSql',
      'EricksonLopez.Auditing.SqlServer',
      'EricksonLopez.Auditing.Sqlite',
      'EricksonLopez.Auditing.MySql',
      'EricksonLopez.Auditing.Oracle',
      'EricksonLopez.Auditing.EntityFrameworkCore',
      'EricksonLopez.Auditing.MongoDb',
      'EricksonLopez.Auditing.OpenTelemetry',
      'EricksonLopez.Auditing.Serilog',
      'EricksonLopez.Auditing.Testing'
    ];
    for (const pkg of satellites) {
      assert.strictEqual(getEffectiveBreakThreshold(pkg, thresholds), 95, `${pkg} should require 95%`);
    }
    console.log('✅ Test 10 Passed: getEffectiveBreakThreshold enforces 100% for Core & Abstractions and 95% for satellites');
  }

  // Test 11: evaluatePackageScore strictly fails Core & Abstractions at 99.99% and passes at 100.0%
  {
    const thresholds = { high: 100, low: 98, break: 95 };

    const coreFail = evaluatePackageScore('EricksonLopez.Auditing', 99.99, thresholds);
    assert.strictEqual(coreFail.effectiveBreakThreshold, 100);
    assert.strictEqual(coreFail.passedBreak, false);
    assert.strictEqual(coreFail.status, '❌ FAILED');

    const coreShortFail = evaluatePackageScore('Core', 99.99, thresholds);
    assert.strictEqual(coreShortFail.passedBreak, false);
    assert.strictEqual(coreShortFail.status, '❌ FAILED');

    const absFail = evaluatePackageScore('EricksonLopez.Auditing.Abstractions', 99.99, thresholds);
    assert.strictEqual(absFail.effectiveBreakThreshold, 100);
    assert.strictEqual(absFail.passedBreak, false);
    assert.strictEqual(absFail.status, '❌ FAILED');

    const absShortFail = evaluatePackageScore('Abstractions', 99.99, thresholds);
    assert.strictEqual(absShortFail.passedBreak, false);
    assert.strictEqual(absShortFail.status, '❌ FAILED');

    const corePass = evaluatePackageScore('EricksonLopez.Auditing', 100.0, thresholds);
    assert.strictEqual(corePass.passedBreak, true);
    assert.strictEqual(corePass.status, '✅ HIGH');

    const absPass = evaluatePackageScore('EricksonLopez.Auditing.Abstractions', 100.0, thresholds);
    assert.strictEqual(absPass.passedBreak, true);
    assert.strictEqual(absPass.status, '✅ HIGH');

    const dapperPass = evaluatePackageScore('EricksonLopez.Auditing.Dapper', 95.0, thresholds);
    assert.strictEqual(dapperPass.effectiveBreakThreshold, 95);
    assert.strictEqual(dapperPass.passedBreak, true);
    assert.strictEqual(dapperPass.status, '🟠 WARNING');

    const dapperFail = evaluatePackageScore('EricksonLopez.Auditing.Dapper', 94.99, thresholds);
    assert.strictEqual(dapperFail.passedBreak, false);
    assert.strictEqual(dapperFail.status, '❌ FAILED');

    console.log('✅ Test 11 Passed: evaluatePackageScore strictly validates Core/Abstractions (100%) and satellites (>=95%)');
  }

  // Test 12: evaluateAllPackages enforces per-package policy across all 16 packages
  {
    const thresholds = { high: 100, low: 98, break: 95 };
    const all16Passing = [
      { package: 'EricksonLopez.Auditing', mutation_score: 100.0, mutants_killed: 1293, total_mutants: 1293 },
      { package: 'EricksonLopez.Auditing.Abstractions', mutation_score: 100.0, mutants_killed: 555, total_mutants: 555 },
      { package: 'EricksonLopez.Auditing.Dapper', mutation_score: 95.0, mutants_killed: 380, total_mutants: 400 },
      { package: 'EricksonLopez.Auditing.Outbox', mutation_score: 95.0, mutants_killed: 152, total_mutants: 160 }
    ];
    const passEval = evaluateAllPackages(all16Passing, thresholds);
    assert.strictEqual(passEval.allPassed, true);
    assert.strictEqual(passEval.failedPackages.length, 0);

    const core9999 = [
      { package: 'EricksonLopez.Auditing', mutation_score: 99.99, mutants_killed: 1292, total_mutants: 1293 },
      { package: 'EricksonLopez.Auditing.Abstractions', mutation_score: 100.0, mutants_killed: 555, total_mutants: 555 },
      { package: 'EricksonLopez.Auditing.Dapper', mutation_score: 100.0, mutants_killed: 400, total_mutants: 400 }
    ];
    const failCoreEval = evaluateAllPackages(core9999, thresholds);
    assert.strictEqual(failCoreEval.allPassed, false);
    assert.strictEqual(failCoreEval.failedPackages.length, 1);
    assert.strictEqual(failCoreEval.failedPackages[0].package, 'EricksonLopez.Auditing');

    const abs9999 = [
      { package: 'EricksonLopez.Auditing', mutation_score: 100.0, mutants_killed: 1293, total_mutants: 1293 },
      { package: 'EricksonLopez.Auditing.Abstractions', mutation_score: 99.99, mutants_killed: 554, total_mutants: 555 },
      { package: 'EricksonLopez.Auditing.Dapper', mutation_score: 95.0, mutants_killed: 380, total_mutants: 400 }
    ];
    const failAbsEval = evaluateAllPackages(abs9999, thresholds);
    assert.strictEqual(failAbsEval.allPassed, false);
    assert.strictEqual(failAbsEval.failedPackages[0].package, 'EricksonLopez.Auditing.Abstractions');

    const emptyEval = evaluateAllPackages([], thresholds);
    assert.strictEqual(emptyEval.allPassed, false);

    console.log('✅ Test 12 Passed: evaluateAllPackages enforces 100% on Core/Abstractions and >=95% on satellites');
  }

  // Test 13: verifyMutationGate triggers Stryker when Core or Abstractions is 99.99% (via packageName, packages, or description)
  {
    const freshDate = new Date().toISOString();
    const makeGithub = (description) => ({
      rest: {
        repos: {
          listCommits: async () => ({ data: [{ sha: 'sha9999' }] }),
          getCombinedStatusForRef: async () => ({
            data: {
              statuses: [{
                context: 'mutation-testing/stryker',
                state: 'success',
                description,
                updated_at: freshDate,
              }]
            }
          })
        }
      }
    });

    const coreRes = await verifyMutationGate({
      github: makeGithub('Score: 99.99% - 🟡 LOW'),
      context: { repo: { owner: 'ericksonlopezf', repo: 'dotnet-auditing' }, sha: 'sha9999' },
      core: {},
      packageName: 'Core'
    });
    assert.strictEqual(coreRes.needsStryker, true, 'Core at 99.99% must fail gate');
    assert.strictEqual(coreRes.canProceed, false);

    const absRes = await verifyMutationGate({
      github: makeGithub('Score: 99.99% - 🟡 LOW'),
      context: { repo: { owner: 'ericksonlopezf', repo: 'dotnet-auditing' }, sha: 'sha9999' },
      core: {},
      packageName: 'Abstractions'
    });
    assert.strictEqual(absRes.needsStryker, true, 'Abstractions at 99.99% must fail gate');
    assert.strictEqual(absRes.canProceed, false);

    const pkgListFailRes = await verifyMutationGate({
      github: makeGithub('Score: 99.5% (15/16 packages >= 95%) - 🟡 LOW'),
      context: { repo: { owner: 'ericksonlopezf', repo: 'dotnet-auditing' }, sha: 'sha9999' },
      core: {},
      packages: [
        { package: 'EricksonLopez.Auditing', score: 100.0 },
        { package: 'EricksonLopez.Auditing.Abstractions', score: 99.99 },
        { package: 'EricksonLopez.Auditing.Dapper', score: 95.0 }
      ]
    });
    assert.strictEqual(pkgListFailRes.needsStryker, true, 'Package list with Abstractions 99.99% must fail gate');

    const descFailRes = await verifyMutationGate({
      github: makeGithub('Score: 99.8% (Core: 99.99%, Abstractions: 100%, Dapper: 95.0%)'),
      context: { repo: { owner: 'ericksonlopezf', repo: 'dotnet-auditing' }, sha: 'sha9999' },
      core: {}
    });
    assert.strictEqual(descFailRes.needsStryker, true, 'Description with Core: 99.99% must fail gate');

    const pkgListPassRes = await verifyMutationGate({
      github: makeGithub('Score: 98.5% (16/16 packages passed) - 🟡 LOW'),
      context: { repo: { owner: 'ericksonlopezf', repo: 'dotnet-auditing' }, sha: 'sha9999' },
      core: {},
      packages: [
        { package: 'EricksonLopez.Auditing', score: 100.0 },
        { package: 'EricksonLopez.Auditing.Abstractions', score: 100.0 },
        { package: 'EricksonLopez.Auditing.Dapper', score: 95.0 }
      ]
    });
    assert.strictEqual(pkgListPassRes.needsStryker, false, 'Core/Abstractions at 100% and satellite at 95% must pass gate');
    assert.strictEqual(pkgListPassRes.canProceed, true);

    console.log('✅ Test 13 Passed: verifyMutationGate enforces 100% for Core & Abstractions in integrated gate checks');
  }

  console.log('\n🎉 ALL 13 QUALITY GATE TESTS PASSED!\n');
})();
