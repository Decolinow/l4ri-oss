// Observability: the key queries of the committed Grafana dashboards, run against the live Prometheus (through the Grafana datasource proxy)
// after a little real traffic. The PromQL is read from helm/l4ri-app/files/observability/grafana/dashboards/*.json (lib/dashboard-queries.mjs),
// never copied, so a change to a dashboard is what is tested. They guard the defects of the screenshot gallery work:
//   observability.dashboard-queries   no stat query yields NaN or an infinite value, Dependency health reads 0 or 1, and the failure and error ratios
//                                     read a number (0 while nothing failed) instead of no data
//   observability.rag-panels          the no-result panel reads a series after a legitimate no-result search (the OpenTelemetry bucket label `0.0`),
//                                     the ingestion success ratio reads no data (not 0) while nothing was ingested and a ratio above 0 after an
//                                     ingestion, the rerank metric exists
// Needs the observability profile (scripts/local-stack.sh --observability): the scenarios skip when Grafana is not reachable or its administrator
// password is not available (GRAFANA_ADMIN_PASSWORD, or the state file of the local stack). Settings the traffic changes are put back.
import { readFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { useFixture } from '../lib/fixtures.mjs';
import { exprOf, findPanel, isFiniteSample, loadDashboards, sampleValues, splitGuardedRatio, substitute, withEmptyNumerator } from '../lib/dashboard-queries.mjs';
import { floorAbove } from '../lib/policy-cases.mjs';
import { searchCollection, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { runAgent } from '../lib/helpers.mjs';
import { clip, sleep } from '../lib/util.mjs';

export const suite = 'observability';

const GRAFANA = (process.env.LARI_GRAFANA_URL || process.env.GRAFANA_URL || 'http://127.0.0.1:3001').replace(/\/$/, '');
const DATASOURCE = 'lari-prometheus';
const NEEDS_RANKING = ['collection:ranking', 'documents:ranking'];
const NOTE_TITLE = 'lari-demo-tmp-observability-note';

function grafanaPassword() {
  if (process.env.GRAFANA_ADMIN_PASSWORD) return process.env.GRAFANA_ADMIN_PASSWORD;
  try {
    const file = join(process.env.LARI_STATE_DIR || join(homedir(), '.local', 'state', 'lari-local'), 'env');
    const line = readFileSync(file, 'utf8').split('\n').map((entry) => entry.trim()).find((entry) => entry.startsWith('GRAFANA_ADMIN_PASSWORD='));
    return line ? line.slice('GRAFANA_ADMIN_PASSWORD='.length) : null;
  } catch { return null; }
}

/** An instant PromQL query through Grafana's datasource proxy. Returns { result, error }. `time` (unix seconds) evaluates it in the past. */
async function prom(query, { time } = {}) {
  const params = new URLSearchParams({ query });
  if (time !== undefined) params.set('time', String(time));
  const login = `${process.env.GRAFANA_ADMIN_USER || 'admin'}:${grafanaPassword()}`;
  const response = await fetch(`${GRAFANA}/api/datasources/proxy/uid/${DATASOURCE}/api/v1/query?${params}`, {
    headers: { authorization: `Basic ${Buffer.from(login).toString('base64')}` }, signal: AbortSignal.timeout(20_000)
  });
  const json = await response.json().catch(() => null);
  return { result: json?.data?.result ?? [], error: response.ok && json?.status === 'success' ? null : (json?.error ?? json?.message ?? `HTTP ${response.status}`) };
}

/** Skips the scenario unless the Grafana of the observability profile answers with a Prometheus behind it. */
async function needObservability(t) {
  if (!grafanaPassword()) t.skip('the observability profile is not usable here: set GRAFANA_ADMIN_PASSWORD (or make the state file of the local stack readable)');
  try {
    const answer = await prom('up');
    if (answer.error) t.skip(`Grafana (${GRAFANA}) did not answer a Prometheus query: ${clip(answer.error, 160)} (is the observability profile up?)`);
  } catch (error) {
    t.skip(`Grafana is not reachable at ${GRAFANA} (${error.message}): start the stack with --observability, or set LARI_GRAFANA_URL`);
  }
}

/** Runs a query until the answer is accepted (or the time is up) and returns the last answer. Prometheus scrapes every 15 seconds; a rate needs two samples. */
async function until(query, accept = (result) => result.length > 0, { timeoutMs = 150_000, options } = {}) {
  const started = Date.now();
  let last = [];
  while (Date.now() - started < timeoutMs) {
    last = (await prom(query, options)).result;
    if (accept(last)) return last;
    await sleep(10_000);
  }
  return last;
}

const dashboards = loadDashboards();
const queryOf = (uid, id, index = 0) => exprOf(findPanel(dashboards, uid, id), index);

/** The failure and error ratios whose numerator carries the `or vector(0)` guard (panels the screenshot work fixed). */
const RATIOS = [
  ['lari-overview', 103, 'Run failure ratio'], ['lari-overview', 104, 'Model error ratio'], ['lari-overview', 105, 'API 5xx ratio'],
  ['lari-api', 601, '5xx ratio'], ['lari-api', 603, 'Rate-limited share'], ['lari-agents', 206, 'Tool failure ratio']
];

export const scenarios = [
  {
    id: 'observability.dashboard-queries',
    title: 'The dashboard queries return numbers on a live stack: no NaN or infinite stat, Dependency health reads 0 or 1, failure and error ratios read 0 (not no data) while nothing failed',
    async run(t, ctx) {
      await needObservability(t);
      // A little real traffic: the API answers every call below (the HTTP ratios), one model run feeds the run and model ratios.
      for (let call = 0; call < 5; call++) await ctx.client.get('/api/lari/status');
      if (!ctx.chatUnavailableReason()) {
        await useFixture(t, ctx, 'agent:minimal');
        const { result } = await runAgent(ctx.client, 'lari-demo-minimal', 'Reply with exactly the word OK.');
        t.check('the traffic run completed', JSON.stringify(result).includes('Completed'), clip(JSON.stringify(result), 200));
      } else t.note(`no model run was made: ${ctx.chatUnavailableReason()}`);

      // 1. No stat panel of any dashboard may evaluate to NaN or an infinite value (it would be drawn as -inf+ or NaN).
      const bad = [];
      let evaluated = 0;
      for (const { uid, panels } of dashboards) {
        for (const panel of panels.filter((candidate) => candidate.type === 'stat')) {
          for (const target of panel.targets ?? []) {
            if (!target.expr || /loki/i.test(JSON.stringify(target.datasource ?? ''))) continue;
            const answer = await prom(substitute(target.expr));
            if (answer.error) { bad.push(`${uid} ${panel.id} ${panel.title}: ${clip(answer.error, 100)}`); continue; }
            evaluated++;
            const values = sampleValues(answer.result);
            // A stat quantile ends in `>= 0`, which drops the NaN of an empty window (no data, with the panel's noValue text), so no value here is NaN or infinite.
            if (values.some((value) => !isFiniteSample(value))) bad.push(`${uid} ${panel.id} ${panel.title}: ${values.join(',')}`);
          }
        }
      }
      t.metric('statQueriesEvaluated', evaluated);
      t.check('every stat query of every dashboard evaluates, and none yields NaN, +Inf or -Inf', bad.length === 0 && evaluated > 40, { evaluated, bad });

      // 2. Dependency health: one series per dependency, each exactly 0 or 1.
      const health = await until(substitute(queryOf('lari-infra', 501)));
      t.check('Dependency health has a series for the dependencies', health.length >= 1, health.length);
      t.check('Dependency health reads only 0 or 1 (never -Inf, +Inf or NaN)', sampleValues(health).every((value) => value === '0' || value === '1'), sampleValues(health));

      // 3. The failure and error ratios read a number between 0 and 1; with the numerator emptied they read exactly 0 (the guard), not no data.
      for (const [uid, id, label] of RATIOS) {
        const expr = queryOf(uid, id);
        const parts = splitGuardedRatio(expr);
        t.check(`${label} (${uid} ${id}) keeps its guarded shape (numerator or vector(0)) / clamp_min(denominator, 1)`, parts !== null, expr);
        if (!parts) continue;
        const live = await until(substitute(expr), undefined, { timeoutMs: 90_000 });
        const values = sampleValues(live);
        t.check(`${label}: reads one number between 0 and 1 on the live stack`, values.length === 1 && isFiniteSample(values[0]) && Number(values[0]) >= 0 && Number(values[0]) <= 1, values);
        const emptied = sampleValues((await prom(substitute(withEmptyNumerator(parts)))).result);
        t.check(`${label}: with no failure at all it reads exactly 0, not no data`, emptied.length === 1 && Number(emptied[0]) === 0, emptied);
      }
    }
  },
  {
    id: 'observability.rag-panels',
    needs: NEEDS_RANKING,
    title: 'The retrieval panels read data: a no-result search shows in the no-result panel (le 0.0), the ingestion ratio is empty before any ingestion and above 0 after one, the rerank metric exists',
    async run(t, ctx) {
      await needObservability(t);
      const collection = await useFixture(t, ctx, 'collection:ranking');
      const documents = await useFixture(t, ctx, 'documents:ranking');
      if ((documents.ready ?? 0) < 7) t.skip(`the ranking corpus is not indexed (${documents.ready ?? 0}/7 documents ready): run --seed`);
      const raw = collection.raw;
      ctx.defer('restore the hybrid settings of the ranking collection', () => ctx.fixtures.restore('collection:ranking'), { always: true, scenario: true });
      const put = (hybridSearch) => ctx.client.put(`/api/admin/rag/collections/${raw.id}`, {
        name: raw.name, description: raw.description, embeddingDimensions: raw.embeddingDimensions, isEnabled: true, hybridSearch,
        queryLogEnabled: raw.queryLogEnabled, embeddingModuleName: raw.embeddingModuleName, embeddingModel: raw.embeddingModel
      });
      const base = { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, fusionType: 'ReciprocalRankFusion', rrfK: 60, maxResults: 7, minScore: null, rerankerEnabled: false };
      t.must('the ranking collection accepts the baseline settings', (await put(base)).status === 200, 'PUT');

      // 1. Searches that legitimately find nothing (a relevance floor above every score), in bursts so that rate() has scrapes to compare.
      const question = 'What is the price of the premium plan?';
      const scores = (await searchCollection(ctx, raw.id, question, 7)).results.map((result) => result.score ?? result.metadata?.score ?? 0);
      const floor = floorAbove(scores.filter((score) => Number.isFinite(score)));
      t.must('the floor above every score is accepted', (await put({ ...base, minScore: floor })).status === 200, floor);
      for (let burst = 0; burst < 3; burst++) {
        for (let n = 0; n < 3; n++) t.check('a search under the floor returns no result', (await searchCollection(ctx, raw.id, `${question} ${burst}${n}`, 7)).results.length === 0, 'results');
        if (burst < 2) await sleep(20_000);
      }
      const noResult = await until(substitute(queryOf('lari-rag', 411)), (result) => result.some((sample) => Number(sample.value?.[1]) > 0));
      t.check('the "Searches with no result, by mode" panel query returns a series above 0 after a no-result search (the OpenTelemetry bucket label is 0.0)', noResult.some((sample) => Number(sample.value?.[1]) > 0), sampleValues(noResult));
      t.check('every value of that panel is a finite ratio of at most 1', sampleValues(noResult).every((value) => isFiniteSample(value) && Number(value) <= 1 + 1e-9), sampleValues(noResult));
      await put(base);

      // 2. Ingestion success: no data while nothing was ingested (a ratio of 0 would read "0 percent success"), above 0 after an ingestion.
      const ingestion = substitute(queryOf('lari-rag', 401), { range: '15m' });
      const longAgo = Math.floor(Date.now() / 1000) - 400 * 86_400;
      const before = await prom(ingestion, { time: longAgo });
      t.check('before any ingestion the ingestion success ratio has no sample at all (it never reads 0)', before.error === null && before.result.length === 0, sampleValues(before.result));
      const upload = await uploadDocument(ctx, raw.id, { fileName: `${NOTE_TITLE}.md`, title: NOTE_TITLE, content: 'Observability note. The traffic check ingests this short text once and deletes it again.' });
      ctx.defer('delete the observability note', async () => {
        for (const doc of (await ctx.client.get(`/api/admin/rag/collections/${raw.id}/documents`)).json ?? []) if (doc.title === NOTE_TITLE) await ctx.client.del(`/api/admin/rag/documents/${doc.id}`);
      }, { always: true, scenario: true });
      t.must('the small note is uploaded', [200, 201, 202].includes(upload.status), upload.error ?? upload.status);
      const indexed = await waitIndexed(ctx, raw.id, { timeoutMs: 180_000 });
      t.check('the note is indexed', indexed.docs.some((doc) => doc.title === NOTE_TITLE && doc.status === 'Ready'), indexed.docs.map((doc) => `${doc.title}:${doc.status}`));
      const after = await until(ingestion, (result) => result.some((sample) => Number(sample.value?.[1]) > 0));
      t.check('after an ingestion the ingestion success ratio is above 0 and at most 1', after.length === 1 && Number(after[0].value[1]) > 0 && Number(after[0].value[1]) <= 1, sampleValues(after));

      // 3. The rerank metric: the memory search counts every search by outcome (applied, skipped, ...), so the series exists on a stack that served one.
      const rerank = await prom('count(lari_memory_rerank_total)');
      if (rerank.result.length === 0) t.skipCheck('the rerank metric exists', 'no memory search has run on this stack yet (run scripts/screenshots/live-traffic.mjs or a memory scenario first)');
      else t.check('the rerank metric lari_memory_rerank_total exists and the dashboard panel query answers', Number(rerank.result[0].value[1]) > 0 && !(await prom(substitute(queryOf('lari-rag', 422)))).error, sampleValues(rerank.result));
    }
  }
];
