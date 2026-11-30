// Usage: the usage ledger, the daily rollups, the repricing action and the Parquet export, checked through the admin API.
//   usage.ledger-complete     a chat run leaves one ledger row per model call, priced when it was written, and a later price change
//                             does not move it
//   usage.rollup-equals-raw   the report from rollups plus raw rows equals the report of source=raw for the closed days of the last week
//   usage.reprice             repricing an interval writes the new price into the rows, marks the days dirty and is audited (opt-in:
//                             it rewrites the cost of the tenant's rows of that day, so it runs only with LARI_TEST_ALLOW_REPRICE=1)
//   usage.export              a forced export of yesterday writes a manifest and Parquet parts whose row counts match the report and
//                             that carry no raw user id (the file check needs LARI_TEST_EXPORT_ROOT: the provider folder, readable from here)
// The runs are made by the minimal agent of the base data (lari-demo-minimal); the scenarios read its ledger rows by agent id. Delegation and CLI attempts
// are covered by the unit tests of the ledger (UsageLedgerCompletenessTests) and by the agents suite; this suite does not run them.
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { useFixture } from '../lib/fixtures.mjs';
import { runAgent, setChatPrice, settledExecution } from '../lib/helpers.mjs';

export const suite = 'usage';

const PROMPT = 'Reply with exactly the word OK.';
const IN_PER_1M = 1000;
const OUT_PER_1M = 2000;
const overrideCost = (usage) => (usage.input * IN_PER_1M + usage.output * OUT_PER_1M) / 1e6;
const near = (actual, expected) => Math.abs(actual - expected) <= Math.abs(expected) * 0.02 + 1e-9;

const dayOf = (date) => date.toISOString().slice(0, 10);
const addDays = (date, days) => new Date(date.getTime() + days * 86_400_000);

function needChat(t, ctx) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
}

/** The rows of the per-execution view that belong to an agent: { records, tokens, cost, unpriced }. */
async function executionRows(ctx, agentId) {
  const report = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
  const rows = (report.byExecution ?? []).filter((entry) => entry.agentId === agentId);
  return {
    rows,
    records: rows.reduce((sum, row) => sum + (row.records ?? 0), 0),
    tokens: rows.reduce((sum, row) => sum + (row.tokens ?? 0), 0),
    cost: rows.reduce((sum, row) => sum + (row.cost ?? 0), 0),
    unpriced: rows.reduce((sum, row) => sum + (row.unpricedRecords ?? 0), 0)
  };
}

/** The rows of an agent that the base data shares with other scenarios: what the ledger holds now minus what it held before the scenario. */
const since = (now, base) => ({
  rows: now.rows,
  records: now.records - base.records,
  tokens: now.tokens - base.tokens,
  cost: now.cost - base.cost,
  unpriced: now.unpriced - base.unpriced
});

export const scenarios = [
  {
    id: 'usage.ledger-complete',
    needs: ['agent:minimal'],
    title: 'A chat run leaves one priced ledger row per model call, and a later price change does not move it',
    async run(t, ctx) {
      needChat(t, ctx);
      const agent = await useFixture(t, ctx, 'agent:minimal');
      await settledExecution(ctx, agent.id);
      const base = await executionRows(ctx, agent.id);
      const first = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(first.result, first.usage);
      t.must('the run completed', first.result.state === 'Completed', first.result.terminal?.message);
      const settled = await settledExecution(ctx, agent.id);
      const ledger = since(await executionRows(ctx, agent.id), base);
      t.check('the ledger holds a row for the call (the usage is visible in the per-execution view)', ledger.records >= 1, ledger);
      t.check('the ledger tokens equal the tokens of the run trace', ledger.tokens === first.usage.total, { ledger: ledger.tokens, trace: first.usage.total, settled });
      t.check('the row names its executor and provider', ledger.rows.every((row) => Boolean(row.executor)) && ledger.rows.some((row) => Boolean(row.provider)), ledger.rows);
      if (first.usage.priced > 0) {
        t.check('the cost of the row is the cost of the trace', near(ledger.cost, first.usage.cost), { ledger: ledger.cost, trace: first.usage.cost });
        t.check('a priced call has no unpriced row', ledger.unpriced === 0, ledger);
      } else {
        t.check('a call of a model with no price is counted as unpriced, not as free', ledger.unpriced >= 1, ledger);
      }
      t.metric('firstRun', { tokens: first.usage.total, cost: first.usage.cost, records: ledger.records });

      // The cost is frozen when the row is written: a price override applies to the next call only.
      let second = null;
      const price = await setChatPrice(t, ctx, {
        inputPer1M: IN_PER_1M,
        outputPer1M: OUT_PER_1M,
        verify: async () => {
          second = await runAgent(ctx.client, agent.name, PROMPT);
          t.addRun(second.result, second.usage);
          return second.usage.priced > 0 && near(second.usage.cost, overrideCost(second.usage));
        }
      });
      t.addEvidence('overrideId', price.id);
      await settledExecution(ctx, agent.id);
      const after = since(await executionRows(ctx, agent.id), base);
      const expected = (first.usage.priced > 0 ? first.usage.cost : 0) + overrideCost(second.usage);
      t.check('the first row kept the price it was written with; only the second call carries the override price', near(after.cost, expected), { total: after.cost, expected, first: first.usage.cost, second: overrideCost(second.usage) });
      await price.remove();
    }
  },
  {
    id: 'usage.rollup-equals-raw',
    title: 'The report from rollups equals the report of source=raw for the closed days of the last week',
    async run(t, ctx) {
      const status = (await ctx.client.get('/api/admin/analytics/usage/rollups', { expect: 200 })).json;
      t.metric('rollupStatus', status);
      if (!status.storeAvailable) t.skip('this host has no rollup store (MongoDB or PostgreSQL), so every figure is read from the raw rows');
      if (!status.enabled) t.skip('the daily rollups are switched off (Billing:Analytics:Rollups:Enabled=false), so there is nothing to compare');
      // Closed days only: the live day changes between the two calls.
      const today = new Date();
      const since = `${dayOf(addDays(today, -7))}T00:00:00Z`;
      const until = `${dayOf(addDays(today, -1))}T23:59:59Z`;
      const query = `since=${encodeURIComponent(since)}&until=${encodeURIComponent(until)}`;
      const auto = (await ctx.client.get(`/api/admin/analytics/usage?${query}&source=auto`, { expect: 200 })).json;
      const raw = (await ctx.client.get(`/api/admin/analytics/usage?${query}&source=raw`, { expect: 200 })).json;
      if (!(raw.sessionCount > 0 || raw.totalTokens > 0 || (raw.byExecution ?? []).length > 0)) {
        t.skip('no usage rows exist in the closed days of the last week (a host installed today has only today): run this scenario again from the next UTC day');
      }
      t.check('source=auto read at least one day from the rollups (the job has rolled the week)', (auto.rolledDays ?? 0) >= 1, { rolledDays: auto.rolledDays, rawDays: auto.rawDays });
      t.check('source=raw read every day from the raw rows', raw.rolledDays === 0, { rolledDays: raw.rolledDays });
      t.check('both reports touch the same number of days', (auto.rolledDays ?? 0) + (auto.rawDays ?? 0) === (raw.rolledDays ?? 0) + (raw.rawDays ?? 0), { auto: [auto.rolledDays, auto.rawDays], raw: [raw.rolledDays, raw.rawDays] });
      for (const field of ['sessionCount', 'totalTokens', 'unavailableCalls']) t.check(`${field} is equal`, (auto[field] ?? 0) === (raw[field] ?? 0), { auto: auto[field], raw: raw[field] });
      t.check('totalCost is equal', near(auto.totalCost, raw.totalCost), { auto: auto.totalCost, raw: raw.totalCost });
      t.check('the daily buckets are equal', JSON.stringify((auto.dailyBuckets ?? []).map((bucket) => [bucket.date, bucket.totalTokens, Number(bucket.totalCost.toFixed(8))])) === JSON.stringify((raw.dailyBuckets ?? []).map((bucket) => [bucket.date, bucket.totalTokens, Number(bucket.totalCost.toFixed(8))])), 'the buckets differ');
      for (const group of ['byAgent', 'byUser', 'byModel', 'byExecution', 'byGeneration']) {
        t.check(`${group} has the same number of rows`, (auto[group] ?? []).length === (raw[group] ?? []).length, { auto: (auto[group] ?? []).length, raw: (raw[group] ?? []).length });
      }
      const sum = (report, field) => (report.byExecution ?? []).reduce((total, row) => total + (row[field] ?? 0), 0);
      t.check('the executions have the same calls and tokens', sum(auto, 'records') === sum(raw, 'records') && sum(auto, 'tokens') === sum(raw, 'tokens'), { auto: [sum(auto, 'records'), sum(auto, 'tokens')], raw: [sum(raw, 'records'), sum(raw, 'tokens')] });
      const bad = await ctx.client.get(`/api/admin/analytics/usage?${query}&source=sideways`);
      t.check('another value of source is HTTP 400', bad.status === 400, `HTTP ${bad.status}`);
    }
  },
  {
    id: 'usage.reprice',
    needs: ['agent:minimal'],
    title: 'Repricing an interval rewrites the cost of its rows, marks the days dirty and is audited',
    async run(t, ctx) {
      needChat(t, ctx);
      if (process.env.LARI_TEST_ALLOW_REPRICE !== '1') {
        t.skip('this scenario rewrites the cost of the tenant\'s ledger rows of today (and puts the table prices back afterwards): set LARI_TEST_ALLOW_REPRICE=1 on a test host to run it');
      }
      const status = (await ctx.client.get('/api/admin/analytics/usage/rollups', { expect: 200 })).json;
      const agent = await useFixture(t, ctx, 'agent:minimal');
      await settledExecution(ctx, agent.id);
      const base = await executionRows(ctx, agent.id);
      const first = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(first.result, first.usage);
      t.must('the first run completed', first.result.state === 'Completed', first.result.terminal?.message);
      await settledExecution(ctx, agent.id);

      const today = dayOf(new Date());
      const interval = { since: today, until: today };
      let second = null;
      const price = await setChatPrice(t, ctx, {
        inputPer1M: IN_PER_1M,
        outputPer1M: OUT_PER_1M,
        verify: async () => {
          second = await runAgent(ctx.client, agent.name, PROMPT);
          t.addRun(second.result, second.usage);
          return second.usage.priced > 0 && near(second.usage.cost, overrideCost(second.usage));
        }
      });
      t.addEvidence('overrideId', price.id);
      // Whatever happens next, the table prices are written back into today's rows.
      ctx.defer('reprice today again with the table prices', async () => {
        await price.remove().catch(() => undefined);
        await ctx.client.post('/api/admin/analytics/usage/reprice', { ...interval, dryRun: false });
      }, { always: true, scenario: true });
      await settledExecution(ctx, agent.id);

      const dry = await ctx.client.post('/api/admin/analytics/usage/reprice', { ...interval, dryRun: true });
      t.must('the dry run answered HTTP 200', dry.status === 200, `HTTP ${dry.status} ${dry.json?.message ?? ''}`);
      t.check('the dry run reports the rows it looked at and says it is a dry run', dry.json.dryRun === true && dry.json.rows >= 2, dry.json);
      t.check('the first row would change (it was written with the table price)', dry.json.changed >= 1, dry.json);
      const beforeReal = since(await executionRows(ctx, agent.id), base);
      t.check('the dry run changed nothing', near(beforeReal.cost, (first.usage.priced > 0 ? first.usage.cost : 0) + overrideCost(second.usage)), beforeReal);

      const real = await ctx.client.post('/api/admin/analytics/usage/reprice', { ...interval, dryRun: false });
      t.must('the repricing answered HTTP 200', real.status === 200, `HTTP ${real.status} ${real.json?.message ?? ''}`);
      t.check('the repricing changed rows and marked the day', real.json.changed >= 1 && real.json.daysMarked >= 1 && real.json.dryRun === false, real.json);
      const afterReal = await executionRows(ctx, agent.id);
      // The base agent is shared: its earlier rows of today are repriced too, so the total can only grow by at least the two rows of this scenario.
      const expectedReal = overrideCost(first.usage) + overrideCost(second.usage);
      const grown = afterReal.cost - base.cost;
      t.check('both rows of the agent now carry the override price', grown >= expectedReal * 0.98 - 1e-9, { grown, expected: expectedReal });

      const audit = (await ctx.client.get('/api/admin/security-audit?limit=100', { expect: 200 })).json ?? [];
      const entry = audit.find((item) => item.identifier === 'usage-reprice' && /"changed"/.test(item.detail ?? ''));
      t.check('the action is in the security audit trail (identifier usage-reprice, with the interval and the counts)', Boolean(entry), audit.slice(0, 3));
      if (status.storeAvailable && status.enabled) {
        const marked = (await ctx.client.get('/api/admin/analytics/usage/rollups', { expect: 200 })).json;
        t.note(`Rollup status after the repricing: ${marked.dirtyDays} dirty day(s) (today is not rolled before it closes, so the mark may have nothing to wait for). The day is clean again after the next pass of the job (PassIntervalMinutes).`);
      }

      const outside = await ctx.client.post('/api/admin/analytics/usage/reprice', { since: dayOf(addDays(new Date(), -400)), until: today, dryRun: true });
      t.check('an interval over 92 days is refused with HTTP 400', outside.status === 400, `HTTP ${outside.status}`);
      await price.remove();
      // Put the table prices back now (the deferred step does it again if this line is not reached).
      await ctx.client.post('/api/admin/analytics/usage/reprice', { ...interval, dryRun: false });
    }
  },
  {
    id: 'usage.export',
    title: 'A forced export of yesterday writes a manifest and Parquet parts that match the report and hold no raw user id',
    async run(t, ctx) {
      const statusResponse = await ctx.client.get('/api/admin/analytics/usage/export/status');
      if (statusResponse.status === 404) t.skip('the host did not register the Parquet usage export (no export state store: MongoDB or PostgreSQL is needed)');
      t.must('the export status answered HTTP 200', statusResponse.status === 200, `HTTP ${statusResponse.status}`);
      const status = statusResponse.json;
      if (!status.enabled) t.skip('the export is switched off on this host (Billing:Export:Enabled=false, with Billing:Export:UserKeySecret set)');
      if (!status.moduleEnabled) t.skip('the tenant has not enabled the Usage export (Parquet) module: enable it on the Modules screen');
      const yesterday = dayOf(addDays(new Date(), -1));
      const run = await ctx.client.post('/api/admin/analytics/usage/export', { since: yesterday, until: yesterday, force: true });
      t.must('the export answered HTTP 200', run.status === 200, `HTTP ${run.status} ${run.json?.message ?? ''}`);
      t.check('the run reported no error', (run.json.errors ?? []).length === 0, run.json.errors);
      const after = (await ctx.client.get('/api/admin/analytics/usage/export/status', { expect: 200 })).json;
      t.check('the status shows a successful run', Boolean(after.lastSuccessAt) && !after.lastError, after);

      const report = (await ctx.client.get(`/api/admin/analytics/usage?since=${yesterday}T00:00:00Z&until=${yesterday}T23:59:59Z&source=raw`, { expect: 200 })).json;
      const ledgerRows = (report.byExecution ?? []).reduce((sum, row) => sum + (row.records ?? 0), 0)
        + (report.supporting?.calls ?? 0)
        + (report.byGeneration ?? []).filter((row) => row.unit == null).reduce((sum, row) => sum + (row.unpricedRecords ?? 0), 0);
      t.metric('reportLedgerRows', ledgerRows);
      if (ledgerRows === 0) t.note('The tenant has no usage rows yesterday, so a run on a day with rows is needed to compare the files with the report.');

      const root = process.env.LARI_TEST_EXPORT_ROOT;
      if (!root) {
        t.skipCheck('the manifest and the parts match the report', 'set LARI_TEST_EXPORT_ROOT to the folder of the storage provider (the local provider volume of the host) to read the files', 'skipped');
        return;
      }
      const manifestPath = findFile(root, `date=${yesterday}.json`, 8);
      t.check('the manifest of the day exists on the provider volume', Boolean(manifestPath), `no date=${yesterday}.json under ${root}`);
      if (!manifestPath) return;
      const manifest = JSON.parse(readFileSync(manifestPath, 'utf8'));
      t.check('the manifest names the schema, the date and the user key algorithm', manifest.schema === 1 && manifest.date === yesterday && manifest.userKeyAlgorithm === 'hmac-sha256-hex', manifest);
      if (ledgerRows > 0) t.check('the ledger rows of the manifest equal the rows of the report', manifest.datasets?.ledger?.rows === ledgerRows, { manifest: manifest.datasets?.ledger?.rows, report: ledgerRows });
      const parts = Object.values(manifest.datasets ?? {}).flatMap((dataset) => dataset.parts ?? []);
      t.check('every part of the manifest is a file of the provider volume', parts.every((part) => Boolean(findFile(root, part.key.split('/').at(-1), 10, part.key))), parts.map((part) => part.key));
      // No raw user id may be in any Parquet part of the day.
      const needles = [ctx.me.id, ctx.me.userId, ctx.me.userName, ctx.me.email].filter((value) => typeof value === 'string' && value.length >= 6);
      const leaked = [];
      for (const part of parts) {
        const file = findFile(root, part.key.split('/').at(-1), 10, part.key);
        if (!file) continue;
        const bytes = readFileSync(file).toString('latin1');
        for (const needle of needles) if (bytes.includes(needle)) leaked.push({ part: part.key, needle: needle.length > 8 ? `${needle.slice(0, 4)}...` : needle });
      }
      t.check('no part contains the id, name or e-mail of the test account', leaked.length === 0, leaked);
    }
  }
];

/** The first file with the name under the folder (depth limited); `endsWith` narrows the match to a path suffix. */
function findFile(folder, name, depth, endsWith) {
  if (depth < 0) return null;
  let entries;
  try { entries = readdirSync(folder); } catch { return null; }
  for (const entry of entries) {
    const path = join(folder, entry);
    let info;
    try { info = statSync(path); } catch { continue; }
    if (info.isDirectory()) {
      const found = findFile(path, name, depth - 1, endsWith);
      if (found) return found;
    } else if (entry === name && (!endsWith || path.replaceAll('\\', '/').endsWith(endsWith))) {
      return path;
    }
  }
  return null;
}
