// PAID. The suite behind `rag-measure.mjs paid`: every arm of lib/measure.mjs on the Portuguese sets, with accuracy, latency, tokens and
// cost, under a spend ceiling. Do not run it directly: it refuses without the variables rag-measure.mjs sets. It needs an idle TEST
// host, because the cost of a run is read from the usage of the whole tenant.
import { score, summarize } from '../extra/keyword-eval.mjs';
import { loadPortugueseCorpus, readCorpusFile } from '../lib/corpus.mjs';
import { MEMORY_ARMS, RAG_ARMS, SpendGuard, failureReason, modelSubset, skipReason, stepTokens, usdOf } from '../lib/measure.mjs';
import { CORPORA, rankingBodyFromPolicy } from '../lib/memory-search-cases.mjs';
import { getTenantRanking, openLane, putTenantRanking, runQueries, useTenantRanking, writeLane } from '../lib/memory-lab.mjs';
import { aggregate } from '../lib/metrics.mjs';
import { createCollection, pickEmbeddingProvider, probeEmbedding, searchCollection, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { sleep } from '../lib/util.mjs';

export const suite = 'measure';

let shared;

/** The guard of the run (one for all scenarios) and the usage window it reads. */
export function run(t) {
  const maxUsd = Number(process.env.LARI_MEASURE_MAX_USD);
  if (!maxUsd) t.skip('a paid measurement: start it with rag-measure.mjs paid');
  shared ??= {
    guard: new SpendGuard(maxUsd),
    prices: { inputPerM: Number(process.env.LARI_MEASURE_PRICE_IN), outputPerM: Number(process.env.LARI_MEASURE_PRICE_OUT) },
    since: new Date().toISOString()
  };
  return shared;
}

/** Usage of this run once the background writes stopped moving. */
export async function usage(ctx, state) {
  const read = async () => (await ctx.client.get(`/api/admin/analytics/usage?since=${encodeURIComponent(state.since)}&source=raw`, { expect: 200 })).json;
  let last = await read();
  for (let attempt = 0; attempt < 8; attempt++) {
    await sleep(1500);
    const next = await read();
    const settled = next.totalTokens === last.totalTokens;
    last = next;
    if (settled) break;
  }
  state.guard.observe(last);
  return last;
}

export const reserve = (state, step, size) => state.guard.reserve(usdOf(stepTokens(step, size), state.prices));
const spentBetween = (before, after) => ({ tokens: after.totalTokens - before.totalTokens, costUsd: after.totalCost - before.totalCost });

export const scenarios = [
  {
    id: 'measure.rag',
    title: 'PAID: every optional search setting against the current behaviour, Portuguese set',
    async run(t, ctx) {
      const state = run(t);
      const corpus = loadPortugueseCorpus();
      const questions = corpus.questions.filter((question) => question.difficulty !== 'negative');
      const negatives = corpus.questions.filter((question) => question.difficulty === 'negative');
      const size = { corpusTokens: Math.ceil(corpus.files.reduce((sum, file) => sum + readCorpusFile(file).length, 0) / 4) };
      const provider = pickEmbeddingProvider(ctx);
      if (!provider || provider.name === 'local-echo') t.requiresRealProvider('the measurement is meaningless without a real embedding provider');
      await usage(ctx, state);
      reserve(state, 'ingest', size);
      const probe = await probeEmbedding(ctx, provider.name);
      t.must('the embedding size could be measured', !probe.error, probe.error);
      const name = ctx.tmp('measure');
      const collection = await createCollection(ctx, { name, dimensions: probe.dimensions, module: provider.name, scenario: true });
      for (const file of corpus.files) {
        const upload = await uploadDocument(ctx, collection.id, { fileName: file.replace(/\//g, '-'), title: file, content: readCorpusFile(file) });
        t.must(`uploaded ${file}`, Boolean(upload.doc), upload.error);
      }
      const indexed = await waitIndexed(ctx, collection.id, { timeoutMs: 900_000, expected: corpus.files.length });
      t.must('every document is indexed', indexed.ready.length === corpus.files.length, { ready: indexed.ready.length, failed: indexed.failed.length });
      t.metric('embedding', provider.name);
      // The reranker is only the one named here (a small cheap chat client): a host default could be a dear model.
      const rerankModelId = String(process.env.LARI_MEASURE_RERANK_MODEL ?? '').trim();
      const modelArms = process.env.LARI_MEASURE_MODEL_ARMS === '1';
      const effective = await ctx.client.get(`/api/admin/rag/collections/${collection.id}/search-settings/effective`);
      const host = { modelArms, rerankModelId, hydeAvailable: effective.json?.hydeAvailable, hydeStatus: effective.status };
      const modelQuestions = modelSubset(questions);

      const byArm = {};
      let before = await usage(ctx, state);
      for (const arm of RAG_ARMS) {
        const skipped = skipReason(arm, host);
        if (skipped) {
          t.skipCheck(`rag:${arm.id}`, skipped);
          t.metric(`rag:${arm.id}`, { didNotRun: skipped });
          continue;
        }
        if (arm.hybridSearch) {
          const hybridSearch = arm.call === 'rerank' ? { ...arm.hybridSearch, rerankModelId } : arm.hybridSearch;
          const saved = await ctx.client.put(`/api/admin/rag/collections/${collection.id}`, {
            name, description: collection.description, embeddingDimensions: probe.dimensions, isEnabled: true,
            embeddingModuleName: provider.name, hybridSearch
          });
          t.must(`the collection accepts ${arm.id}`, saved.status === 200, `HTTP ${saved.status} ${saved.text.slice(0, 200)}`);
        }
        const rows = [];
        let asked = 0;
        let failed = null;
        let negativeEmpty = 0;
        for (const question of arm.call ? modelQuestions : [...questions, ...negatives]) {
          reserve(state, 'search', size);
          if (arm.call) reserve(state, arm.call, size);
          const started = Date.now();
          const { results, summary, error } = await searchCollection(ctx, collection.id, question.question, 10, { explain: Boolean(arm.call) });
          t.must(`search answered (${arm.id}, ${question.id})`, !error, error);
          asked++;
          if (question.difficulty === 'negative') negativeEmpty += results.length === 0 ? 1 : 0;
          else rows.push(score(question, results, Date.now() - started));
          // A degraded stage or a host without a summary ends the arm at once: nothing more is spent on it.
          failed = failureReason(arm, { asked, explained: Boolean(summary), degradations: summary?.degradations });
          if (failed) break;
          // The reservations assume a price: a dearer model is caught by the ledger during the arm, not only at its end.
          if (arm.call && (asked === 3 || asked % 8 === 0)) {
            const now = await usage(ctx, state);
            if (asked === 3) failed = failureReason(arm, { asked, explained: true, tokens: now.totalTokens - before.totalTokens });
            if (failed) break;
          }
        }
        const after = await usage(ctx, state);
        // Without the model the row would only repeat the fused order: it is reported as not run, never as figures.
        failed ??= failureReason(arm, { asked, explained: true, tokens: after.totalTokens - before.totalTokens });
        if (arm.call) t.check(`${arm.id}: the model was called`, !failed, failed);
        if (failed) {
          t.metric(`rag:${arm.id}`, { didNotRun: failed });
          before = after;
          continue;
        }
        const { sourceRecall5, byDifficulty, ...summary } = summarize(rows);
        byArm[arm.id] = new Map(rows.map((row) => [row.id, row]));
        // Against the base on the same questions: an arm that calls a model runs on a subset.
        const paired = rows.map((row) => [row, byArm[arm.base]?.get(row.id)]).filter(([, base]) => base);
        const changed = paired.filter(([row, base]) => row.order !== base.order).length;
        const baseHit1 = paired.length ? paired.reduce((sum, [, base]) => sum + base.hit1, 0) / paired.length : undefined;
        const spent = spentBetween(before, after);
        const emptyRate = arm.call || !negatives.length ? undefined : negativeEmpty / negatives.length;
        t.metric(`rag:${arm.id}`, { ...summary, recall5: sourceRecall5, ...spent, usdPerQuestion: spent.costUsd / asked, emptyRate, rankingsChanged: changed, baseHit1 });
        if (arm.id === 'vector-only') t.check('the keyword source took part in the runs before', changed > 0, 'every ranking equals vector-only: check the host log for keyword:failed');
        before = after;
      }
    }
  },
  {
    id: 'measure.memory',
    title: 'PAID: optional memory ranking settings against the current policy, Portuguese set',
    async run(t, ctx) {
      const state = run(t);
      const original = await getTenantRanking(ctx);
      if (original.status !== 200) t.skip(`the memory ranking policy is not available (HTTP ${original.status})`);
      const current = rankingBodyFromPolicy(original.json);
      await useTenantRanking(t, ctx);
      await usage(ctx, state);
      reserve(state, 'memory-save');
      const lane = await openLane(t, ctx, { id: 'measure-pt', userName: 'lari-demo-tmp-measure-pt', corpus: CORPORA['pt-BR'] });
      const written = await writeLane(t, ctx, lane);
      t.must('every gold memory was saved', written.missing.length === 0, written.missing);
      const model = String(process.env.LARI_MEMORY_RERANK_MODEL ?? '').trim();
      let before = await usage(ctx, state);
      for (const arm of MEMORY_ARMS) {
        const skipped = !arm.needsModel ? null
          : process.env.LARI_MEASURE_MODEL_ARMS !== '1' ? 'model arms were not asked for (--model-arms or LARI_MEASURE_MODEL_ARMS=1)'
            : model ? null : 'set LARI_MEMORY_RERANK_MODEL to the name of a registered chat client';
        if (skipped) {
          t.skipCheck(`memory:${arm.id}`, skipped);
          t.metric(`memory:${arm.id}`, { didNotRun: skipped });
          continue;
        }
        reserve(state, arm.needsModel ? 'memory-arm-rerank' : 'memory-arm');
        const saved = await putTenantRanking(ctx, { ...current, ...arm.policy, ...(arm.needsModel ? { rerankModelId: model } : {}) });
        t.must(`the policy accepts ${arm.id}`, saved.status === 200, `HTTP ${saved.status}`);
        const started = Date.now();
        const results = await runQueries(t, ctx, lane, lane.queries);
        t.must(`the model made every search call (${arm.id})`, results !== null, 'a search_memory call is missing');
        // The searches are tool calls of one agent run, so this time includes the chat model: compare arms, not absolute values.
        const ms = Math.round((Date.now() - started) / results.length);
        const after = await usage(ctx, state);
        const { n, hit1, hit5, mrr, recall5 } = aggregate(results.map(({ hit1: h1, hit3, hit5: h5, rr, ndcg5, recall5: r5 }) => ({ hit1: h1, hit3, hit5: h5, rr, ndcg5, recall5: r5 })));
        t.metric(`memory:${arm.id}`, { questions: n, hit1, hit5, mrr, recall5, p50Ms: ms, ...spentBetween(before, after) });
        before = after;
      }
    }
  }
];
