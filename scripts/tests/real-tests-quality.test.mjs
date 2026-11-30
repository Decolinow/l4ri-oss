// The quality scenarios (quality.rag-matrix, quality.memory-matrix): the pure metric functions (hit@k, reciprocal rank, recall@k, nDCG@k,
// aggregation, floors, tables), the gold questions and gold memories, the grids of configurations, and that the suite loads. No host.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { METRIC_COLUMNS, aggregate, dedupeRanked, evaluateQuery, firstGoldRank, hitAtK, isNonDecreasing, markdownTable, ndcgAtK, precisionAtK, rankOf, recallAtK, reciprocalRank, round, sharedWords, suggestFloor } from '../real-tests/lib/metrics.mjs';
import { CAP_STEPS, FLOORS, FRESHNESS_GAP_SECONDS, FUSED_OF_TWO, MEMORY_GOLD, MEMORY_QUERIES, QUALITY_QUESTIONS, RAG_BASE_HYBRID, RECENCY_HALF_LIFE_HOURS, floorOf, memoryConfigs, ragConfigs, validateMemoryGold, validateQualityQuestions, withMinScore } from '../real-tests/lib/quality-cases.mjs';

const close = (a, b, epsilon = 1e-12) => assert.ok(Math.abs(a - b) <= epsilon, `${a} is not ${b}`);

// ---- metrics --------------------------------------------------------------------------------------------------------------------

test('dedupeRanked keeps the first occurrence of every key and drops empty keys', () => {
  assert.deepEqual(dedupeRanked(['a', 'b', 'a', null, '', 'c', 'b', undefined]), ['a', 'b', 'c']);
  assert.deepEqual(dedupeRanked([]), []);
  assert.deepEqual(dedupeRanked(undefined), []);
});

test('hit@k, the first gold rank and the rank of a key', () => {
  const ranked = ['x', 'y', 'g', 'z'];
  assert.equal(firstGoldRank(ranked, ['g']), 3);
  assert.equal(firstGoldRank(ranked, 'g'), 3, 'a single key is a gold set of one');
  assert.equal(firstGoldRank(ranked, ['nope']), 0);
  assert.equal(hitAtK(ranked, ['g'], 2), 0);
  assert.equal(hitAtK(ranked, ['g'], 3), 1);
  assert.equal(hitAtK(ranked, ['g', 'z'], 1), 0);
  assert.equal(hitAtK(ranked, ['y', 'g'], 2), 1, 'any gold key counts');
  assert.equal(rankOf(ranked, 'y'), 2);
  assert.equal(rankOf(ranked, 'q'), 0);
});

test('reciprocal rank is 1 / rank of the first gold key and 0 when it is missing', () => {
  assert.equal(reciprocalRank(['g', 'x'], ['g']), 1);
  assert.equal(reciprocalRank(['x', 'g'], ['g']), 0.5);
  close(reciprocalRank(['x', 'y', 'g'], ['g']), 1 / 3);
  assert.equal(reciprocalRank(['x', 'y'], ['g']), 0);
  assert.equal(reciprocalRank([], ['g']), 0);
  assert.equal(reciprocalRank(['x', 'b', 'a'], ['a', 'b']), 0.5, 'the first of several gold keys counts');
});

test('recall@k is the share of the gold keys inside the first k, precision@k the share of the positions', () => {
  const ranked = ['a', 'x', 'b', 'y', 'c'];
  assert.equal(recallAtK(ranked, ['a', 'b', 'c'], 1), 1 / 3);
  assert.equal(recallAtK(ranked, ['a', 'b', 'c'], 3), 2 / 3);
  assert.equal(recallAtK(ranked, ['a', 'b', 'c'], 5), 1);
  assert.equal(recallAtK(ranked, ['a', 'b', 'c'], 50), 1, 'k past the end of the list is fine');
  assert.equal(recallAtK(ranked, [], 5), 0, 'an empty gold set has no recall');
  assert.equal(precisionAtK(ranked, ['a', 'b', 'c'], 5), 3 / 5);
  assert.equal(precisionAtK(['a'], ['a'], 5), 1 / 5, 'missing positions are misses');
  assert.equal(precisionAtK(ranked, ['a'], 0), 0);
});

test('nDCG@k with binary relevance matches a hand computation', () => {
  // gold at ranks 1 and 3: DCG = 1/log2(2) + 1/log2(4) = 1 + 0.5; ideal (ranks 1 and 2) = 1 + 1/log2(3).
  close(ndcgAtK(['a', 'x', 'b'], ['a', 'b'], 5), 1.5 / (1 + 1 / Math.log2(3)));
  assert.equal(ndcgAtK(['a', 'b'], ['a', 'b'], 5), 1, 'the ideal list scores 1');
  assert.equal(ndcgAtK(['x', 'y'], ['a'], 5), 0);
  assert.equal(ndcgAtK(['a'], [], 5), 0, 'an empty gold set scores 0');
  close(ndcgAtK(['x', 'a'], ['a'], 5), 1 / Math.log2(3), 1e-12);
  assert.equal(ndcgAtK(['x', 'x2', 'x3', 'x4', 'x5', 'a'], ['a'], 5), 0, 'a gold key past the cut-off adds nothing');
  assert.equal(ndcgAtK(['a', 'b', 'c'], ['a'], 5), 1, 'one gold key at rank 1 is ideal');
});

test('evaluateQuery de-duplicates the list before it measures (a document counts at its first chunk)', () => {
  const metrics = evaluateQuery(['d1', 'd1', 'd2', 'd1', 'd3'], ['d2']);
  assert.equal(metrics.hit1, 0);
  assert.equal(metrics.hit3, 1);
  assert.equal(metrics.hit5, 1);
  assert.equal(metrics.rr, 0.5, 'the repeated chunk of d1 does not push d2 down');
  assert.equal(metrics.recall5, 1);
  close(metrics.ndcg5, 1 / Math.log2(3));
  assert.deepEqual(evaluateQuery([], ['a']), { hit1: 0, hit3: 0, hit5: 0, rr: 0, ndcg5: 0, recall5: 0 });
});

test('aggregate is the mean of the per-query metrics and names MRR after the reciprocal rank', () => {
  const a = evaluateQuery(['g'], ['g']);
  const b = evaluateQuery(['x', 'y', 'g'], ['g']);
  const c = evaluateQuery(['x'], ['g']);
  const mean = aggregate([a, b, c]);
  assert.equal(mean.n, 3);
  close(mean.hit1, 1 / 3);
  close(mean.hit3, 2 / 3);
  close(mean.hit5, 2 / 3);
  close(mean.mrr, (1 + 1 / 3 + 0) / 3);
  close(mean.recall5, 2 / 3);
  assert.deepEqual(aggregate([]), { n: 0, hit1: 0, hit3: 0, hit5: 0, mrr: 0, ndcg5: 0, recall5: 0 });
  assert.deepEqual(METRIC_COLUMNS.map(([key]) => key), ['hit1', 'hit3', 'hit5', 'mrr', 'ndcg5', 'recall5']);
  for (const [key] of METRIC_COLUMNS) assert.ok(key in mean, `${key} is an aggregated metric`);
});

test('every metric stays in 0 to 1 and a perfect list scores 1 everywhere', () => {
  const perfect = evaluateQuery(['g1', 'g2', 'x'], ['g1', 'g2']);
  assert.deepEqual(perfect, { hit1: 1, hit3: 1, hit5: 1, rr: 1, ndcg5: 1, recall5: 1 });
  for (const value of Object.values(evaluateQuery(['x', 'g2', 'y', 'g1'], ['g1', 'g2']))) assert.ok(value >= 0 && value <= 1);
});

test('isNonDecreasing accepts equal neighbours and floating point noise', () => {
  assert.equal(isNonDecreasing([0.1, 0.1, 0.5, 1]), true);
  assert.equal(isNonDecreasing([0.5, 0.4]), false);
  assert.equal(isNonDecreasing([1 / 3 + 1e-12, 1 / 3]), true);
  assert.equal(isNonDecreasing([]), true);
});

test('suggestFloor is the measurement minus the margin, rounded down to the step, never below 0', () => {
  assert.equal(suggestFloor(1), 0.9);
  assert.equal(suggestFloor(0.917), 0.8);
  assert.equal(suggestFloor(0.5), 0.4);
  assert.equal(suggestFloor(0.05), 0);
  assert.equal(suggestFloor(0), 0);
  assert.equal(suggestFloor(0.9, 0.2, 0.1), 0.7);
  assert.equal(round(1 / 3), 0.333);
});

test('markdownTable has a header, a separator and escapes the pipe', () => {
  const table = markdownTable(['a', 'b'], [['1', 'x|y'], [2, null]]);
  assert.equal(table, '| a | b |\n| --- | --- |\n| 1 | x/y |\n| 2 |  |');
});

test('sharedWords lists the words two texts have in common', () => {
  assert.deepEqual(sharedWords('The Cat sat', 'a cat and the hat'), ['cat', 'the']);
  assert.deepEqual(sharedWords('alpha', 'beta'), []);
});

// ---- the gold data -------------------------------------------------------------------------------------------------------------------

test('the quality questions are sound against the ranking corpus', () => {
  assert.deepEqual(validateQualityQuestions(), []);
  assert.ok(QUALITY_QUESTIONS.length >= 8);
  assert.ok(QUALITY_QUESTIONS.some((question) => question.kind === 'paraphrase'));
  assert.ok(QUALITY_QUESTIONS.find((question) => question.kind === 'twin').gold.length === 2);
});

test('the gold memories and queries are sound: a paraphrase shares no word with its memory, a lexical query shares three', () => {
  assert.deepEqual(validateMemoryGold(), []);
  const byKey = new Map(MEMORY_GOLD.map((memory) => [memory.key, memory]));
  for (const query of MEMORY_QUERIES.filter((entry) => entry.kind === 'paraphrase')) {
    for (const key of query.gold) assert.deepEqual(sharedWords(query.query, byKey.get(key).content), [], `${query.id} must share no word with ${key}`);
  }
  for (const query of MEMORY_QUERIES.filter((entry) => entry.kind === 'lexical')) {
    for (const key of query.gold) assert.ok(sharedWords(query.query, byKey.get(key).content).length >= 3, `${query.id} shares words with ${key}`);
  }
  assert.equal(MEMORY_GOLD[0].key, 'host-stale', 'the stale memory is saved first');
  assert.ok(MEMORY_GOLD.some((memory) => memory.importance === 5), 'one memory is importance-marked');
  assert.ok(MEMORY_GOLD.every((memory) => memory.content.length < 200));
});

test('the near-duplicate and stale/fresh pairs differ in text, so the server cannot treat them as one memory', () => {
  const contents = new Set(MEMORY_GOLD.map((memory) => memory.content));
  assert.equal(contents.size, MEMORY_GOLD.length);
  const pair = (a, b) => assert.notEqual(MEMORY_GOLD.find((memory) => memory.key === a).content, MEMORY_GOLD.find((memory) => memory.key === b).content);
  pair('meeting-a', 'meeting-b');
  pair('host-stale', 'host-fresh');
  pair('checklist-high', 'checklist-low');
});

test('the recency half-life matches the pause between the stale and the fresh save', () => {
  assert.equal(Math.round(RECENCY_HALF_LIFE_HOURS * 3600), FRESHNESS_GAP_SECONDS);
});

// ---- the grids -----------------------------------------------------------------------------------------------------------------------

test('the RAG grid has unique ids, covers every documented mode and starts from a valid base', () => {
  const configs = ragConfigs({ chatModuleName: 'some-chat' });
  const ids = configs.map((config) => config.id);
  assert.equal(new Set(ids).size, ids.length);
  for (const id of ['vector', 'keyword', 'rrf-k60', 'rrf-k10', 'rrf-k1', 'weighted-50-50', 'rrf-k60-heuristic', 'rrf-k60-chat', 'graphvector-70-30']) assert.ok(ids.includes(id), id);
  for (const id of FUSED_OF_TWO) assert.ok(ids.includes(id), `${id} of the fused list exists`);
  const byId = new Map(configs.map((config) => [config.id, config]));
  assert.deepEqual(byId.get('vector').needs, []);
  assert.ok(byId.get('keyword').needs.includes('keyword') && byId.get('keyword').hybrid.vectorEnabled === false);
  assert.ok(byId.get('rrf-k60-chat').needs.includes('chat') && byId.get('rrf-k60-chat').hybrid.rerankModelId === 'some-chat' && byId.get('rrf-k60-chat').hybrid.rerankerKind === 'ChatModel' && byId.get('rrf-k60-chat').deterministic === false);
  assert.equal(byId.get('rrf-k60-heuristic').hybrid.rerankerKind, 'Heuristic');
  assert.ok(byId.get('graphvector-70-30').needs.includes('graph'));
  assert.deepEqual([byId.get('rrf-k60').hybrid.rrfK, byId.get('rrf-k10').hybrid.rrfK, byId.get('rrf-k1').hybrid.rrfK], [60, 10, 1]);
  for (const id of ['weighted-50-50', 'weighted-80-20', 'weighted-20-80']) assert.equal(byId.get(id).hybrid.fusionType, 'WeightedLinear');
  // Every fused configuration of two sources needs both sources on, and a hybrid body is a valid HybridSearchConfig.
  for (const config of configs) {
    const body = { ...RAG_BASE_HYBRID, ...config.hybrid };
    assert.ok(body.vectorEnabled || body.keywordEnabled || body.graphEnabled, `${config.id} has a source`);
    assert.ok(body.maxResults >= 1 && body.maxResults <= 20 && body.rrfK > 0, config.id);
    assert.ok(body.weightVector >= 0 && body.weightKeyword >= 0 && body.weightGraph >= 0, config.id);
    if (body.fusionType === 'GraphVector') assert.ok(body.weightVector + body.weightGraph > 0, config.id);
    if (body.rerankerEnabled) assert.ok(['Heuristic', 'ChatModel'].includes(body.rerankerKind), config.id);
  }
  for (const id of FUSED_OF_TWO) assert.ok(byId.get(id).hybrid.keywordEnabled && byId.get(id).hybrid.vectorEnabled !== false, id);
  assert.deepEqual(CAP_STEPS, [...CAP_STEPS].sort((a, b) => a - b));
  assert.ok(CAP_STEPS.every((cap) => cap >= 1 && cap <= 7));
  assert.equal(CAP_STEPS.at(-1), RAG_BASE_HYBRID.maxResults, 'the largest cap is the cap of the matrix');
});

test('the memory grid has unique ids, valid configs within the documented bounds, and the recency row first', () => {
  const configs = memoryConfigs();
  const ids = configs.map((config) => config.id);
  assert.equal(new Set(ids).size, ids.length);
  assert.equal(ids[0], 'ri-recency', 'the recency row runs while the memories are young');
  for (const id of ['fulltext', 'vector', 'both-scoremerge', 'both-rrf', 'both-weighted', 'ri-importance', 'both-topk1', 'both-topk3']) assert.ok(ids.includes(id), id);
  const strategies = new Set(configs.map((config) => config.config.strategy));
  for (const strategy of ['ScoreMerge', 'RecencyImportance', 'ReciprocalRankFusion', 'WeightedFusion']) assert.ok(strategies.has(strategy), strategy);
  for (const config of configs) {
    const c = config.config;
    assert.deepEqual(c.activeTiers, config.tiers);
    assert.equal(config.needsVector, config.tiers.includes('Vector'));
    assert.ok(c.topKPerBackend >= 1 && c.topKPerBackend <= 100 && c.finalTopK >= 1 && c.finalTopK <= 50, config.id);
    assert.ok(c.recencyHalfLifeHours >= 0 && c.importanceWeight >= 0 && c.importanceWeight <= 1, config.id);
    assert.ok(c.minScore === null || (c.minScore >= 0 && c.minScore <= 1), config.id);
    assert.ok(config.tiers.every((tier) => ['FullText', 'Vector'].includes(tier)));
  }
  const recency = configs[0].config;
  assert.ok(recency.recencyHalfLifeHours > 0 && recency.importanceWeight === 0, 'the recency row has a half-life and no importance');
  const importance = configs.find((config) => config.id === 'ri-importance').config;
  assert.equal(importance.importanceWeight, 1);
  assert.equal(importance.recencyHalfLifeHours, 0);
  const floored = withMinScore(configs.find((config) => config.id === 'both-scoremerge'), 0.42);
  assert.equal(floored.config.minScore, 0.42);
  assert.equal(floored.id, 'both-minscore');
  assert.equal(floored.config.strategy, 'ScoreMerge');
});

// ---- floors --------------------------------------------------------------------------------------------------------------------------

test('floors are numbers in 0 to 1 or absent, and an uncalibrated floor reads as null', () => {
  assert.equal(floorOf('rag', 'real', 'vector', 'hit5'), FLOORS.rag.real.vector?.hit5 ?? null);
  assert.equal(floorOf('rag', 'offline', 'no-such-config', 'mrr'), null);
  assert.equal(floorOf('nothing', 'real', 'vector', 'hit5'), null);
  for (const kind of Object.keys(FLOORS)) for (const klass of Object.keys(FLOORS[kind])) {
    for (const [config, metrics] of Object.entries(FLOORS[kind][klass])) {
      for (const [metric, value] of Object.entries(metrics)) {
        assert.ok(['hit1', 'hit3', 'hit5', 'mrr', 'ndcg5', 'recall5'].includes(metric), `${kind}.${klass}.${config}.${metric} is a metric`);
        assert.ok(typeof value === 'number' && value >= 0 && value <= 1, `${kind}.${klass}.${config}.${metric} is in 0 to 1`);
      }
    }
  }
});

// ---- the suite -----------------------------------------------------------------------------------------------------------------------

test('the quality suite loads with unique scenario ids, a title, a run function and needs the manifest declares', async () => {
  const { buildManifest } = await import('../real-tests/fixtures/manifest.mjs');
  const known = new Set(buildManifest({ providers: [], args: {}, offline: true }).map((entry) => entry.key));
  const loaded = await import('../real-tests/scenarios/quality.mjs');
  assert.equal(loaded.suite, 'quality');
  assert.deepEqual(loaded.scenarios.map((scenario) => scenario.id), ['quality.rag-matrix', 'quality.memory-matrix']);
  for (const scenario of loaded.scenarios) {
    assert.ok(scenario.title && typeof scenario.run === 'function');
    assert.ok(Array.isArray(scenario.needs));
    for (const need of scenario.needs) assert.ok(known.has(need), `${scenario.id} needs '${need}'`);
  }
});

test('the scenario report renders a table of the benchmark matrix', async () => {
  const { Scenario } = await import('../real-tests/lib/report.mjs');
  const scenario = new Scenario({ id: 'quality.x', suite: 'quality', title: 'x' }, { offline: false });
  scenario.table('Matrix', ['Configuration', 'hit@1'], [['vector | only', '1.000']]);
  scenario.check('a check', true);
  const result = scenario.result();
  assert.deepEqual(result.tables, [{ title: 'Matrix', headers: ['Configuration', 'hit@1'], rows: [['vector | only', '1.000']] }]);
  assert.equal(result.status, 'passed');
});
