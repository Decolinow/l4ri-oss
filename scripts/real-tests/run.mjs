#!/usr/bin/env node
// Real-world validation harness for any Lari.AI host. Node 22 or later, built-ins only.
// Usage: node scripts/real-tests/run.mjs --url <host> [--suite all|smoke|...] [options]
// Credentials come from the environment only: LARI_URL, LARI_TEST_USER, LARI_TEST_PASSWORD, LARI_TENANT (default "default").
import { parseArgs } from 'node:util';
import { existsSync, readdirSync, statSync } from 'node:fs';
import { delimiter, dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { ApiClient } from './lib/client.mjs';
import { Context } from './lib/context.mjs';
import { EndScenario, FAILED, Scenario, failedResult, printScenario, printSummary, writeReports } from './lib/report.mjs';
import * as accounts from './lib/accounts.mjs';
import * as util from './lib/util.mjs';
import { errorMessage, redactor } from './lib/util.mjs';
import { validateCorpus } from './lib/corpus.mjs';
import { Fixtures, deleteDemoObjects, isCapRefusal, isTmpName, printFixtures, printSpendCap } from './lib/fixtures.mjs';

const here = dirname(fileURLToPath(import.meta.url));

const SUITES = ['smoke', 'providers', 'tools', 'agents', 'skills', 'hooks', 'approvals', 'background', 'long-input', 'pricing', 'budgets', 'usage', 'observability', 'memory', 'memory-graph', 'memory-policies', 'memory-search', 'integrations', 'rag', 'retrieval-policy', 'quality', 'platform', 'runs', 'auth', 'chat', 'admin', 'access', 'rag-extras', 'rag-docs', 'mcp-oauth', 'cli', 'persistence'];
// What `--suite all` runs. The persistence suite is two-phase and runs only when asked for.
const ALL = SUITES.filter((suite) => suite !== 'persistence');
const FILE_OF = { observability: 'observability-dashboards', 'long-input': 'long-input', auth: 'auth-extras', chat: 'chat-extras', admin: 'admin-extras', access: 'access-profiles', 'rag-extras': 'rag-extras', 'mcp-oauth': 'mcp-oauth', cli: 'cli-agent' };

/** The suites of the extra folders (OC-1): every `<dir>/<suite>.mjs`, except `*.test.mjs` and `_*.mjs` (helpers), as name to file. */
function externalSuites(folders) {
  const found = new Map();
  for (const folder of folders) {
    const directory = resolve(folder);
    if (!existsSync(directory) || !statSync(directory).isDirectory()) throw new UsageError(`No scenarios folder at ${directory}.`);
    for (const file of readdirSync(directory).sort()) {
      if (!file.endsWith('.mjs') || file.endsWith('.test.mjs') || file.startsWith('_')) continue;
      const name = file.slice(0, -'.mjs'.length);
      if (SUITES.includes(name) || name === 'all' || found.has(name)) throw new UsageError(`The suite '${name}' of ${directory} already exists. Give it another file name.`);
      found.set(name, join(directory, file));
    }
  }
  return found;
}

const HELP = `Usage: node scripts/real-tests/run.mjs --url <host> [options]

  --url <url>              Host to test (or LARI_URL). Required; there is no default.
  --suite <name[,name]>    all (default) | ${SUITES.join(' | ')}
  --scenarios-dir <dir>    Extra suites folder of another repository (repeatable; or LARI_REAL_TESTS_SCENARIOS_DIR, a path list).
                           Every <dir>/<suite>.mjs is a suite; scenarios reach the harness helpers through ctx.lib.
  --provider <name>        Chat provider module for the model-backed suites (anthropic, google-gemini, openrouter, local-echo).
                           Default: the first configured one of anthropic, google-gemini, openrouter, then local-echo.
  --exclude-provider <n[,n]>  Treat these provider modules as not configured for this run (for example one without credit).
  --corpus <small|full>    RAG corpus: small (default: 18 questions, about 16 files, cheap) or full (40 questions, 44 files; for a periodic quality check).
  --scenario <id[,id]>     Run only these scenarios (ids from --list); the suites that contain them are loaded.
  --model <id>             Chat model. Default: the provider's default (cheapest tier) model.
  --embedding-module <n>   Embedding provider module for the rag suite. Default: the first configured embedding-capable one.
  --allow-tenant-mode-change  Let the tenant isolation test switch a single-tenant host to multi-tenant for its duration and back.
                           Off by default: it changes a host-wide setting. Use it on a test host only.
  --seed                   Register the whole base data (the "Lari Docs Support Desk": agents, tools, MCP server, prompts, skill, memory
                           policy, the lari-demo-docs collection and its documents) and exit, printing what was created, updated or
                           left unchanged and what was skipped for lack of a provider key. Idempotent: a second run writes nothing.
  --reset-fixtures         Delete every lari-demo- object (base data and leftovers) first, then register again what is needed.
  --no-seed                Fail fast when a needed base object is missing instead of registering it (a run that must not change the host).
  --keep                   Keep the transient objects (lari-demo-tmp-*, sessions). The base data is never deleted by a run; host-wide
                           price overrides are always reverted.
  --phase <prepare|verify> Persistence suite only: write the markers, or check them after a host update.
  --report <dir>           Report folder (default scripts/real-tests/reports/<timestamp>).
  --validate-corpus        Check every gold fact of the RAG question set against the doc files, then exit (no host needed).
  --list                   List the suites and scenarios, then exit.
  --help

Environment: LARI_URL, LARI_TEST_USER, LARI_TEST_PASSWORD, LARI_TENANT (default "default").`;

async function main() {
  const { values: args } = parseArgs({
    options: {
      url: { type: 'string' },
      suite: { type: 'string', default: 'all' },
      'scenarios-dir': { type: 'string', multiple: true },
      provider: { type: 'string' },
      model: { type: 'string' },
      'embedding-module': { type: 'string' },
      'exclude-provider': { type: 'string' },
      scenario: { type: 'string' },
      corpus: { type: 'string' },
      keep: { type: 'boolean', default: false },
      seed: { type: 'boolean', default: false },
      'reset-fixtures': { type: 'boolean', default: false },
      'no-seed': { type: 'boolean', default: false },
      'allow-tenant-mode-change': { type: 'boolean', default: false },
      phase: { type: 'string' },
      report: { type: 'string' },
      'validate-corpus': { type: 'boolean', default: false },
      list: { type: 'boolean', default: false },
      help: { type: 'boolean', default: false }
    },
    allowPositionals: false
  });
  if (args.help) return console.log(HELP);
  if (args.corpus) process.env.LARI_RAG_CORPUS = args.corpus;

  if (args['validate-corpus']) {
    const problems = validateCorpus({ log: console.log });
    process.exitCode = problems.length ? 1 : 0;
    return;
  }

  const external = externalSuites(args['scenarios-dir'] ?? (process.env.LARI_REAL_TESTS_SCENARIOS_DIR ?? '').split(delimiter).filter(Boolean));
  const known = [...SUITES, ...external.keys()];
  const requested = args.suite.split(',').map((name) => name.trim()).filter(Boolean);
  const suites = requested.includes('all') ? [...new Set([...ALL, ...external.keys(), ...requested.filter((name) => name !== 'all')])] : requested;
  for (const suite of suites) if (!known.includes(suite)) throw new UsageError(`Unknown suite '${suite}'. Known: all, ${known.join(', ')}.`);

  const modules = [];
  for (const suite of suites) {
    const imported = await import(external.has(suite) ? pathToFileURL(external.get(suite)).href : `./scenarios/${FILE_OF[suite] ?? suite}.mjs`);
    modules.push({ suite, scenarios: imported.scenarios });
  }
  if (args.list) {
    for (const { suite, scenarios } of modules) {
      console.log(suite);
      for (const scenario of scenarios) console.log(`  ${scenario.id}  ${scenario.title}${scenario.needs?.length ? `  [needs: ${scenario.needs.join(', ')}]` : ''}`);
    }
    return;
  }

  const url = args.url ?? process.env.LARI_URL;
  const user = process.env.LARI_TEST_USER;
  const password = process.env.LARI_TEST_PASSWORD;
  const tenant = process.env.LARI_TENANT || 'default';
  if (!url) throw new UsageError('No host: pass --url or set LARI_URL (there is no default; use a test host, not a production one).');
  if (!user || !password) throw new UsageError('Set LARI_TEST_USER and LARI_TEST_PASSWORD (a dedicated test administrator of the test tenant).');
  if (args.phase && !['prepare', 'verify'].includes(args.phase)) throw new UsageError("--phase is 'prepare' or 'verify'.");
  if (suites.includes('persistence') && !args.phase) throw new UsageError("The persistence suite needs --phase prepare (before the update) or --phase verify (after it).");
  redactor.add(password);

  const client = new ApiClient({ url, tenant, user, password });
  const ctx = new Context({ client, args });
  // Modules of another repository cannot import `lib/` by a relative path: the helpers travel in the context.
  ctx.lib = { ApiClient, accounts, util };
  if (suites.includes('persistence') && args.phase === 'prepare') ctx.keep = true;
  const startedAt = new Date().toISOString();
  const reportDir = resolve(args.report ?? join(here, 'reports', ctx.stamp));
  ctx.reportDir = reportDir;
  ctx.stateDir = join(here, '.state');
  const results = [];

  console.log(`Lari.AI real-world validation against ${url} (tenant ${tenant}; base data lari-demo-, transient lari-demo-tmp-)`);
  try {
    await client.login();
    await ctx.init();
  } catch (error) {
    console.error(redactor.redact(`Cannot start: ${errorMessage(error)}`));
    process.exitCode = 2;
    return;
  }
  const mode = ctx.offline ? 'OFFLINE local-echo dry run: model-dependent checks are reported as requires-real-provider' : `chat provider ${ctx.provider?.name ?? 'none'}, model ${ctx.model ?? 'none'}`;
  console.log(`Account ${ctx.me.userName ?? ctx.me.email}, ${mode}`);
  console.log(`Configured providers: ${ctx.configuredProviders().map((provider) => provider.name).join(', ') || 'none'}\n`);

  ctx.fixtures = new Fixtures(ctx, { mode: args['no-seed'] ? 'no-seed' : 'ensure' });
  if (args['no-seed'] && (args.seed || args['reset-fixtures'])) throw new UsageError('--no-seed cannot be combined with --seed or --reset-fixtures.');

  try {
    if (args['reset-fixtures']) {
      const removed = await ctx.fixtures.reset();
      console.log(`Reset: deleted ${removed.length} lari-demo- objects (${removed.filter((entry) => !entry.ok).length} could not be deleted).\n`);
    }
    if (args.seed) {
      // Only the base data: ensure everything declared, print what happened, exit. A second run must write nothing.
      const seeded = await ctx.fixtures.ensureMany(ctx.fixtures.keys());
      printFixtures(seeded, { writes: ctx.fixtures.writes });
      await printSpendCap(client);
      const skipped = seeded.filter((entry) => entry.status === 'skipped');
      if (skipped.length > 0) console.log(`\nSkipped for lack of a provider: ${skipped.filter((entry) => entry.cause === 'provider').length}; skipped because of the host: ${skipped.filter((entry) => entry.cause !== 'provider').length}. Register the provider keys (Administration, Platform setup, System, Status) and run --seed again to complete them.`);
      if (seeded.some((entry) => entry.status === 'error')) process.exitCode = 1;
      return;
    }
  } catch (error) {
    console.error(redactor.redact(`Seed failed: ${errorMessage(error)}`));
    process.exitCode = 3;
    return;
  }

  const onlyScenarios = args.scenario ? new Set(args.scenario.split(',').map((id) => id.trim()).filter(Boolean)) : null;
  const selected = modules.flatMap(({ suite, scenarios }) => scenarios.filter((def) => !onlyScenarios || onlyScenarios.has(def.id)).map((def) => ({ suite, def })));
  if (onlyScenarios) {
    const unknown = [...onlyScenarios].filter((id) => !selected.some(({ def }) => def.id === id));
    if (unknown.length > 0) throw new UsageError(`Unknown scenario(s): ${unknown.join(', ')} (see --list).`);
  }
  const cap = await printSpendCap(client);
  try {
    // A stopped run leaves transient objects behind: their names are stable, so they are swept first and never accumulate.
    const swept = await deleteDemoObjects(client, { filter: isTmpName });
    if (swept.length > 0) console.log(`Swept ${swept.length} transient objects left by an earlier run.`);
    // Only the base data the selected scenarios declare in `needs` is ensured, once, before they run.
    const needs = [...new Set(selected.flatMap(({ def }) => def.needs ?? []))];
    if (needs.length > 0) {
      const ensured = await ctx.fixtures.ensureMany(needs);
      const all = [...ctx.fixtures.results.values()];
      if (all.length !== ensured.length || all.some((entry) => entry.status !== 'unchanged')) printFixtures(all.sort((a, b) => ctx.fixtures.keys().indexOf(a.key) - ctx.fixtures.keys().indexOf(b.key)), { writes: ctx.fixtures.writes, title: 'Base data this run needs:' });
      else console.log(`Base data: ${all.length} objects unchanged, 0 writes.`);
      console.log('');
    }
    {
      for (const { suite, def } of selected) {
        const scenario = new Scenario({ ...def, suite }, ctx);
        let result;
        try {
          await def.run(scenario, ctx);
          result = scenario.result();
        } catch (error) {
          if (error instanceof EndScenario) result = scenario.result(error.status, error.message);
          else result = failedResult(scenario, error);
        }
        for (const failure of await ctx.cleanup({ scenarioOnly: true })) ctx.finding(`Cleanup left something behind: ${failure}`);
        if (isCapRefusal(result, cap)) {
          result.safetyCap = true;
          result.reason = `SAFETY CAP REACHED (not a product failure): ${result.reason ?? ''}`;
          ctx.finding('The tenant-wide safety cap (the demo budget) was reached: model runs are refused until the cap is raised in Administration, Budgets. Failures with a Budget exceeded / Scope: Tenant message are not product failures.');
        }
        results.push(result);
        printScenario(result);
        if (def.id === 'smoke.login' && result.status === FAILED) break;
      }
    }
  } finally {
    const failures = await ctx.cleanup();
    for (const failure of failures) ctx.finding(`Cleanup left something behind: ${failure}`);
    const header = {
      url,
      tenant,
      startedAt,
      finishedAt: new Date().toISOString(),
      provider: ctx.provider?.name ?? 'none',
      model: ctx.model,
      offline: ctx.offline,
      configuredProviders: ctx.configuredProviders().map((provider) => provider.name),
      prefix: ctx.prefix,
      suites,
      keep: ctx.keep,
      currency: 'USD',
      fixtureMode: args['no-seed'] ? 'no-seed' : 'ensure',
      fixtureWrites: ctx.fixtures.writes,
      safetyCap: cap,
      corpus: process.env.LARI_RAG_CORPUS || 'small'
    };
    const paths = writeReports(reportDir, header, results, { findings: ctx.findings, fixtures: ctx.fixtures.summary() });
    printSummary(header, results);
    for (const finding of ctx.findings) console.log(redactor.redact(`Finding: ${finding}`));
    console.log(`Reports: ${paths.markdown}`);
    if (results.some((result) => result.status === FAILED)) process.exitCode = 1;
  }
}

class UsageError extends Error {}

main().catch((error) => {
  console.error(redactor.redact(error instanceof UsageError ? error.message : `Harness error: ${error.stack ?? error}`));
  process.exitCode = error instanceof UsageError ? 2 : 3;
});
