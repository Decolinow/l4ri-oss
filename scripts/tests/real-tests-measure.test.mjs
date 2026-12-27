import test from 'node:test';
import assert from 'node:assert/strict';
import { MAX_USD, MEMORY_ARMS, MODEL_QUESTIONS, RAG_ARMS, SpendCeilingError, SpendGuard, compareMarkdown, failureReason, fingerprint, measureMarkdown, modelSubset, rowsOf, skipReason } from '../real-tests/lib/measure.mjs';
import { CORPORA } from '../real-tests/lib/memory-search-cases.mjs';
import { plan } from '../real-tests/rag-measure.mjs';
import { scenarios } from '../real-tests/measure/measure.mjs';

test('every arm is compared with one that runs before it, and the unconfigured arm runs first', () => {
  for (const arms of [RAG_ARMS, MEMORY_ARMS]) {
    const seen = new Set();
    for (const arm of arms) {
      assert.ok(!arm.base || seen.has(arm.base), arm.id);
      seen.add(arm.id);
    }
  }
  assert.equal(RAG_ARMS[0].hybridSearch, null);
});

test('the plan is deterministic, fits the ceiling and every memory query has its gold', () => {
  const first = plan();
  assert.deepEqual(plan(), first);
  assert.ok(first.questions >= 85, String(first.questions));
  assert.ok(first.usd.total > 0 && first.usd.total <= MAX_USD, String(first.usd.total));
  const keys = new Set(CORPORA['pt-BR'].gold.map((memory) => memory.key));
  for (const query of CORPORA['pt-BR'].queries) for (const key of query.gold) assert.ok(keys.has(key), `${query.id}: ${key}`);
  assert.equal(fingerprint(['a\r\nb']), fingerprint(['a\nb']));
});

test('the model arms take an evenly spaced subset, and are compared with their base on it', () => {
  const questions = Array.from({ length: 90 }, (_, index) => index);
  const subset = modelSubset(questions);
  assert.equal(new Set(subset).size, MODEL_QUESTIONS);
  assert.ok(subset[0] === 0 && subset.at(-1) >= 87);
  assert.deepEqual(modelSubset([1, 2]), [1, 2]);
  const row = (hit1, extra) => ({ questions: 10, hit1, ...extra });
  const markdown = measureMarkdown({ rows: { 'rag:rrf': row(0.5), 'rag:rerank': row(0.8, { baseHit1: 0.7 }) } });
  assert.match(markdown, /\| rerank \| rrf \|.*\| 1 \|/);
});

test('the guard never passes the ceiling and refuses a spend it cannot know', () => {
  assert.throws(() => new SpendGuard(MAX_USD + 1));
  const guard = new SpendGuard(1);
  guard.reserve(0.6);
  assert.throws(() => guard.reserve(0.5), SpendCeilingError);
  guard.observe({ totalCost: 0.9, supporting: { unpricedCalls: 0 } });
  assert.throws(() => guard.reserve(0.2), SpendCeilingError);
  assert.throws(() => guard.observe({ totalCost: 1.2 }), SpendCeilingError);
  assert.throws(() => guard.observe({ totalCost: 0, supporting: { unpricedCalls: 1 } }), SpendCeilingError);
});

test('the paid suite does nothing when it was not started by rag-measure', async () => {
  const skip = new Error('skipped');
  for (const scenario of scenarios) await assert.rejects(() => scenario.run({ skip: () => { throw skip; } }, {}), skip);
});

test('the tables show each arm against its base, and two runs of different sets are not compared', () => {
  const row = (hit1) => ({ questions: 10, hit1, p50Ms: 5, tokens: 100, costUsd: 0.001 });
  const rows = rowsOf({ scenarios: [{ metrics: { 'rag:current': row(0.5), 'rag:rrf': row(0.8), embedding: 'x' } }] });
  assert.deepEqual(Object.keys(rows), ['rag:current', 'rag:rrf']);
  assert.match(measureMarkdown({ commit: 'c', date: 'd', url: 'u', set: 's', rows }), /\| rrf \| current \| 10 \| 0\.8 \|.*\| 3 \|/);
  assert.match(compareMarkdown({ set: 's', rows }, { set: 's', rows }), /0\.8 \/ 0\.8/);
  assert.throws(() => compareMarkdown({ set: 's', rows }, { set: 't', rows }));
});

test('a model arm runs only when asked for, with a named reranker and a host that has HyDE', () => {
  const arm = (id) => RAG_ARMS.find((item) => item.id === id);
  const host = { modelArms: true, rerankModelId: 'small', hydeAvailable: true, hydeStatus: 200 };
  assert.equal(skipReason(arm('rrf'), { modelArms: false }), null);
  assert.equal(skipReason(arm('rerank'), host), null);
  assert.equal(skipReason(arm('hyde'), host), null);
  assert.match(skipReason(arm('rerank'), { ...host, modelArms: false }), /not asked for/);
  assert.match(skipReason(arm('vector+rerank'), { ...host, rerankModelId: '' }), /LARI_MEASURE_RERANK_MODEL/);
  assert.match(skipReason(arm('hyde'), { ...host, hydeAvailable: false }), /no HyDE/);
  assert.match(skipReason(arm('hyde'), { ...host, hydeAvailable: undefined, hydeStatus: 404 }), /HTTP 404/);
  assert.ok(plan(undefined, { modelArms: false }).usd.total < plan().usd.total);
});

test('a model arm without tokens or with a degraded stage did not run, and is not shown as figures', () => {
  const rerank = RAG_ARMS.find((item) => item.id === 'rerank');
  const ran = { asked: 3, tokens: 2000, explained: true, degradations: ['keyword:failed'] };
  assert.equal(failureReason(rerank, ran), null);
  assert.match(failureReason(rerank, { ...ran, tokens: 0 }), /no model tokens/);
  assert.match(failureReason(rerank, { ...ran, degradations: ['reranker:failed'] }), /reranker:failed/);
  assert.match(failureReason(RAG_ARMS.find((item) => item.id === 'hyde'), { ...ran, degradations: ['hyde:no-answers'] }), /hyde:no-answers/);
  assert.match(failureReason(rerank, { ...ran, explained: false }), /no search summary/);
  const rows = { 'rag:rrf': { questions: 10, hit1: 0.5 }, 'rag:rerank': { didNotRun: 'no model tokens' } };
  assert.match(measureMarkdown({ rows }), /\| rerank \| rrf \| did not run: no model tokens \|/);
});
