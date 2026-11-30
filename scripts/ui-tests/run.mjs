#!/usr/bin/env node
// Real UI validation: drives the actual web console in Chrome against a running stack with real providers. Complements the API harness
// (scripts/real-tests). Node 20 or later; the only package is playwright-core, installed next to the screenshot tooling.
//   node scripts/ui-tests/run.mjs --url http://localhost:3000 --api http://localhost:8080 [--suite all] [--headed] [--report dir]
// Credentials come from the environment only: LARI_TEST_USER, LARI_TEST_PASSWORD, LARI_TENANT (default "default").
import { parseArgs } from 'node:util';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { ApiClient } from '../real-tests/lib/client.mjs';
import { EndScenario, FAILED, failedResult, printScenario, printSummary } from '../real-tests/lib/report.mjs';
import { errorMessage, redactor } from '../real-tests/lib/util.mjs';
import { Fixtures, printSpendCap } from '../real-tests/lib/fixtures.mjs';
import { UiContext } from './lib/context.mjs';
import { acquireLock, releaseLock } from './lib/lock.mjs';
import { launchBrowser } from './lib/playwright.mjs';
import { writeUiReports } from './lib/report.mjs';
import { UiScenario } from './lib/scenario.mjs';
import { sweepUiObjects } from './lib/sweep.mjs';
import { selectScenarios } from './lib/select.mjs';

const here = dirname(fileURLToPath(import.meta.url));

export const SUITES = ['auth', 'navigation', 'chat', 'approvals', 'rag', 'memory', 'admin', 'a11y', 'access', 'runs'];
// The file of a suite when it is not named like the suite (every suite has a file of its own name now).
const FILE_OF = {};

const HELP = `Usage: node scripts/ui-tests/run.mjs --url <web console> --api <API> [options]

  --url <url>            Web console to drive (or LARI_UI_URL). Required; there is no default (use a test stack).
  --api <url>            API behind it (or LARI_URL). Required: used to sign in once, to prepare and clean objects.
  --suite <name[,name]>  all (default) | ${SUITES.join(' | ')}
  --scenario <id[,id]>   Only these scenarios (ids from --list); their suites are loaded.
  --list                 List the suites and scenarios, then exit (no stack needed).
  --report <dir>         Report folder (default scripts/ui-tests/reports/<timestamp>): report.md, report.json, screenshots/, traces/.
  --headed               Show the browser window.
  --provider <name>      Chat provider for the model-backed scenarios (default: the first configured real one).
  --model <id>           Chat model (default: the provider's cheapest default).
  --max-model-runs <n>   Cost guard: model runs allowed in one invocation (default 8; the scenarios use the minimal agent and tiny prompts).
  --strict-defects       Treat a product defect already found by these tests as a failure (default: reported, not failed).
  --no-seed              Fail when a needed base agent is missing instead of registering it.
  --keep                 Keep the transient objects (they are swept at the start of the next run anyway).
  --sweep                Only remove the objects of earlier runs (lari-ui-tmp-) and exit; with --dry-run list them instead.
  --dry-run              With --sweep: list, delete nothing.
  --locale <tag>         Locale of the browser (default en-US).
  --timeout <seconds>    Time limit of one scenario (default 240).
  --help

Environment: LARI_UI_URL, LARI_URL, LARI_TEST_USER, LARI_TEST_PASSWORD, LARI_TENANT (default "default"), CHROME_PATH, LARI_PLAYWRIGHT_DIR.`;

class UsageError extends Error {}

async function loadModules(suites) {
  const modules = [];
  for (const suite of suites) {
    const imported = await import(`./scenarios/${FILE_OF[suite] ?? suite}.mjs`);
    modules.push({ suite, scenarios: imported.scenarios });
  }
  return modules;
}

async function withTimeout(promise, seconds, label) {
  let timer;
  const limit = new Promise((_resolve, reject) => { timer = setTimeout(() => reject(new Error(`${label} exceeded the time limit of ${seconds} s`)), seconds * 1000); });
  try { return await Promise.race([promise, limit]); } finally { clearTimeout(timer); }
}

async function main() {
  const { values: args } = parseArgs({
    options: {
      url: { type: 'string' }, api: { type: 'string' }, suite: { type: 'string', default: 'all' }, scenario: { type: 'string' }, list: { type: 'boolean', default: false },
      report: { type: 'string' }, headed: { type: 'boolean', default: false }, provider: { type: 'string' }, model: { type: 'string' }, 'max-model-runs': { type: 'string', default: '8' },
      'no-seed': { type: 'boolean', default: false }, 'strict-defects': { type: 'boolean', default: false }, keep: { type: 'boolean', default: false }, sweep: { type: 'boolean', default: false }, 'dry-run': { type: 'boolean', default: false },
      locale: { type: 'string', default: 'en-US' }, timeout: { type: 'string', default: '240' }, help: { type: 'boolean', default: false }
    },
    allowPositionals: false
  });
  if (args.help) return console.log(HELP);

  const requested = args.suite.split(',').map((name) => name.trim()).filter(Boolean);
  const suites = requested.includes('all') ? [...SUITES] : requested;
  for (const suite of suites) if (!SUITES.includes(suite)) throw new UsageError(`Unknown suite '${suite}'. Known: all, ${SUITES.join(', ')}.`);
  const modules = await loadModules(suites);
  const { selected, unknown } = selectScenarios(modules, args.scenario);
  if (unknown.length > 0) throw new UsageError(`Unknown scenario(s): ${unknown.join(', ')} (see --list).`);
  if (args.list) {
    for (const { suite, scenarios } of modules) {
      console.log(suite);
      for (const scenario of scenarios) console.log(`  ${scenario.id}  ${scenario.title}${scenario.pending ? '  [pending]' : ''}${scenario.needs?.length ? `  [needs: ${scenario.needs.join(', ')}]` : ''}`);
    }
    return;
  }

  const webUrl = (args.url ?? process.env.LARI_UI_URL ?? '').replace(/\/+$/, '');
  const apiUrl = (args.api ?? process.env.LARI_URL ?? '').replace(/\/+$/, '');
  const user = process.env.LARI_TEST_USER;
  const password = process.env.LARI_TEST_PASSWORD;
  const tenant = process.env.LARI_TENANT || 'default';
  if (!args.sweep && !webUrl) throw new UsageError('No web console: pass --url or set LARI_UI_URL (there is no default; use a test stack).');
  if (!apiUrl) throw new UsageError('No API: pass --api or set LARI_URL.');
  if (!user || !password) throw new UsageError('Set LARI_TEST_USER and LARI_TEST_PASSWORD (a dedicated test administrator of the test tenant).');
  const maxModelRuns = Number(args['max-model-runs']);
  if (!Number.isInteger(maxModelRuns) || maxModelRuns < 0) throw new UsageError('--max-model-runs is a whole number.');
  redactor.add(password);

  const lockFile = join(here, '.state', 'ui-run.lock');
  const lock = acquireLock(lockFile);
  if (!lock.held) throw new UsageError(`Another UI run holds the lock (process ${lock.pid}, since ${lock.since}). Only one live run at a time; if it is gone, delete ${lockFile}.`);
  try {
    await run({ args, suites, selected, webUrl, apiUrl, user, password, tenant, maxModelRuns });
  } finally {
    releaseLock(lockFile);
  }
}

async function run({ args, suites, selected, webUrl, apiUrl, user, password, tenant, maxModelRuns }) {
  const client = new ApiClient({ url: apiUrl, tenant, user, password });
  if (args.sweep) {
    await client.login();
    const swept = await sweepUiObjects(client, { dryRun: args['dry-run'] });
    for (const item of swept) console.log(item.dryRun ? `would remove ${item.kind}: ${item.name}` : `${item.ok ? 'removed' : `FAILED (HTTP ${item.status})`} ${item.kind}: ${item.name}`);
    console.log(swept.length === 0 ? 'Nothing to sweep.' : `${swept.length} objects ${args['dry-run'] ? 'found' : 'processed'}.`);
    return;
  }

  const stamp = new Date().toISOString().replace(/[-:]/g, '').replace(/\.\d+Z$/, '').toLowerCase();
  const reportDir = resolve(args.report ?? join(here, 'reports', stamp));
  const startedAt = new Date().toISOString();
  const ui = { strictDefects: args['strict-defects'], baseUrl: webUrl, tenant, client, headed: args.headed, locale: args.locale, maxModelRuns, browser: null, apiUrl };
  const ctx = new UiContext({ client, args: { provider: args.provider, model: args.model, keep: args.keep }, ui });
  const results = [];

  console.log(`Lari.AI real UI validation of ${webUrl} (API ${apiUrl}, tenant ${tenant}; transient objects lari-ui-tmp-)`);
  try {
    await client.login();
    await ctx.init();
    const web = await fetch(webUrl, { signal: AbortSignal.timeout(15_000) });
    if (!web.ok) throw new Error(`the web console answered HTTP ${web.status}`);
  } catch (error) {
    console.error(redactor.redact(`Cannot start: ${errorMessage(error)}`));
    process.exitCode = 2;
    return;
  }
  console.log(`Account ${ctx.me.userName ?? ctx.me.email}, chat provider ${ctx.provider?.name ?? 'none'}, model ${ctx.model ?? 'none'}, at most ${maxModelRuns} model runs\n`);
  ctx.fixtures = new Fixtures(ctx, { mode: args['no-seed'] ? 'no-seed' : 'ensure' });
  const cap = await printSpendCap(client);

  ui.browser = await launchBrowser({ headed: args.headed });
  try {
    const swept = await sweepUiObjects(client);
    if (swept.length > 0) console.log(`Swept ${swept.length} transient objects left by an earlier run.`);
    const needs = [...new Set(selected.flatMap(({ def }) => def.needs ?? []))];
    if (needs.length > 0) {
      await ctx.fixtures.ensureMany(needs);
      console.log(`Base data this run needs: ${needs.length} objects ready (${ctx.fixtures.writes} writes).\n`);
    }
    for (const { suite, def } of selected) {
      const scenario = new UiScenario({ ...def, suite }, ctx);
      let result;
      try {
        if (def.pending) throw new EndScenario('skipped', def.pending);
        await withTimeout(def.run(scenario, ctx), Number(args.timeout), def.id);
        scenario.finalize();
        result = scenario.result();
      } catch (error) {
        if (error instanceof EndScenario) {
          scenario.finalize();
          result = scenario.result(error.status, error.message);
        } else {
          result = failedResult(scenario, error);
        }
      }
      const failed = result.status === FAILED;
      await scenario.closeAll({ failed, dir: reportDir, id: def.id });
      result.artifacts = scenario.artifacts;
      for (const failure of await ctx.cleanup({ scenarioOnly: true })) ctx.finding(`Cleanup left something behind: ${failure}`);
      results.push(result);
      printScenario(result);
      if (result.artifacts.length > 0) console.log(`      artifacts: ${result.artifacts.join(', ')}`);
    }
  } finally {
    await ui.browser?.close().catch(() => {});
    for (const failure of await ctx.cleanup()) ctx.finding(`Cleanup left something behind: ${failure}`);
    const header = { url: webUrl, api: apiUrl, tenant, startedAt, finishedAt: new Date().toISOString(), provider: ctx.provider?.name ?? 'none', model: ctx.model, headed: args.headed, locale: args.locale, suites, safetyCap: cap, maxModelRuns, modelRuns: ctx.modelRuns };
    const paths = writeUiReports(reportDir, header, results, { findings: ctx.findings });
    printSummary({ currency: 'USD' }, results);
    const defects = results.flatMap((result) => (result.defects ?? []).map((text) => `${result.id}: ${text}`));
    if (defects.length > 0) console.log(['', `Product defects observed (${defects.length}, not counted as failures):`, ...defects.map((text) => `  - ${text}`)].join('\n'));
    for (const finding of ctx.findings) console.log(redactor.redact(`Finding: ${finding}`));
    console.log(`Reports: ${paths.markdown}`);
    if (results.some((result) => result.status === FAILED)) process.exitCode = 1;
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main().catch((error) => {
  console.error(redactor.redact(error instanceof UsageError ? error.message : `Harness error: ${error.stack ?? error}`));
  process.exitCode = error instanceof UsageError ? 2 : 3;
});
