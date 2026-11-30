// The memory search scenarios (suite memory-search, the strategy rows of quality.memory-matrix): the pt-BR and English corpora, the follow-up pairs, the
// strategy rows and their read-back, the retrieval-quality report (precision@k, recall@k, MRR per strategy and language, thresholds, Markdown and JSON),
// and that the suite loads. No host, no network.
import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import {
  CORPORA, FOLLOWUPS, MEMORY_GOLD_PT, MEMORY_QUERIES_PT, RANKING_BASE, STRATEGIES, STRATEGY_ROWS, TIER_WEIGHT_CASES, foldAccents, foldedWords, isActiveReindexRun, isTerminalReindexState, jobsOfMemories, normalizeContent, notWorse, numberFrom, parseEmbeddingSpec,
  rankingBodyFor, rankingBodyFromPolicy, rankingDifferences, sameEmbedding, sharedLongWords, unmarkedWrites, validateCorpus, validateFollowups
} from '../real-tests/lib/memory-search-cases.mjs';
import {
  aggregateCell, buildRetrievalReport, checkThresholds, cutoffFrom, loadThresholds, parseThresholds, queryMetrics, renderMarkdown, summaryRows, thresholdsFor, toJson, writeRetrievalReport
} from '../real-tests/lib/memory-quality-report.mjs';
import { readBackProblems, strategyBody } from '../real-tests/lib/memory-strategies.mjs';

const close = (a, b, epsilon = 1e-12) => assert.ok(Math.abs(a - b) <= epsilon, `${a} is not ${b}`);

// ---- corpora ---------------------------------------------------------------------------------------------------------------------

test('the English and the pt-BR corpora are sound: unique keys, valid importance, every query kind holds its rule', () => {
  for (const corpus of Object.values(CORPORA)) assert.deepEqual(validateCorpus(corpus), [], `${corpus.language}`);
});

test('the pt-BR corpus has accents, a synonym, an accent-free query, near-duplicates and an importance pair', () => {
  assert.ok(MEMORY_GOLD_PT.some((memory) => foldAccents(memory.content) !== memory.content.toLowerCase()), 'accented text');
  assert.ok(MEMORY_GOLD_PT.length >= 10);
  const kinds = new Set(MEMORY_QUERIES_PT.map((query) => query.kind));
  for (const kind of ['lexical', 'paraphrase', 'accent', 'importance']) assert.ok(kinds.has(kind), kind);
  assert.deepEqual(MEMORY_QUERIES_PT.find((query) => query.id === 'reuniao').gold, ['reuniao-a', 'reuniao-b']);
  assert.ok(MEMORY_GOLD_PT.find((memory) => memory.key === 'checklist-alta').importance > MEMORY_GOLD_PT.find((memory) => memory.key === 'checklist-baixa').importance);
  const accent = MEMORY_QUERIES_PT.find((query) => query.kind === 'accent');
  assert.equal(accent.query.toLowerCase(), foldAccents(accent.query), 'the accent query carries no accent');
});

test('the corpus validator rejects a paraphrase that shares a word, a missing gold key and a lexical query with too little overlap', () => {
  const gold = [{ key: 'a', content: 'O usuário prefere café sem açúcar.', importance: 3 }, { key: 'b', content: 'Outra memória completamente diferente.', importance: 3 }];
  const bad = { language: 'pt-BR', gold, queries: [
    { id: 'p', kind: 'paraphrase', query: 'Que café ele toma?', gold: ['a'] },
    { id: 'l', kind: 'lexical', query: 'Outra coisa qualquer', gold: ['b'] },
    { id: 'x', kind: 'lexical', query: 'Qualquer coisa', gold: ['missing'] }
  ] };
  const problems = validateCorpus(bad);
  assert.ok(problems.some((text) => /paraphrase p shares/.test(text)));
  assert.ok(problems.some((text) => /lexical query l shares fewer/.test(text)));
  assert.ok(problems.some((text) => /'missing' of x does not exist/.test(text)));
  assert.ok(validateCorpus({ language: 'en', gold: [gold[0], { ...gold[0] }], queries: [] }).some((text) => /share a key/.test(text)));
});

test('accent folding and word helpers', () => {
  assert.equal(foldAccents('Preferência Ação ÇÃO'), 'preferencia acao cao');
  assert.deepEqual(foldedWords('Preferência, ação!'), ['preferencia', 'acao']);
  assert.deepEqual(sharedLongWords('qual a preferencia de formato', 'a preferência por formato'), ['formato', 'preferencia']);
  assert.equal(normalizeContent('  O  USUÁRIO \n tem '), 'o usuário tem');
  assert.equal(normalizeContent('Ação'.normalize('NFD')), normalizeContent('Ação'.normalize('NFC')));
});

test('the follow-up pairs are short, share no long word with their memory alone and name the topic in the previous message', () => {
  assert.deepEqual(validateFollowups(), []);
  assert.deepEqual(new Set(FOLLOWUPS.map((pair) => pair.language)), new Set(['en', 'pt-BR']));
  for (const pair of FOLLOWUPS) assert.ok(pair.followup.length < 60);
});

// ---- strategy rows ---------------------------------------------------------------------------------------------------------------

test('the strategy rows cover the five strategies once, and only GraphBoosted needs the graph recall', () => {
  assert.deepEqual(STRATEGY_ROWS.map((row) => row.strategy), STRATEGIES);
  assert.equal(new Set(STRATEGY_ROWS.map((row) => row.id)).size, STRATEGY_ROWS.length);
  assert.deepEqual(STRATEGY_ROWS.filter((row) => row.needs.length > 0).map((row) => [row.strategy, row.needs]), [['GraphBoosted', ['graphRecall']]]);
  assert.deepEqual(STRATEGIES, ['ScoreMerge', 'RecencyImportance', 'ReciprocalRankFusion', 'WeightedFusion', 'GraphBoosted']);
});

test('a strategy body is the base with the strategy and its own knobs, inside the documented limits', () => {
  for (const row of STRATEGY_ROWS) {
    const body = strategyBody(row);
    assert.equal(body.strategy, row.strategy);
    assert.equal(body.finalTopK, 5);
    assert.ok(body.topKPerBackend >= 1 && body.topKPerBackend <= 50);
    assert.equal(body.enableCrossEncoderRerank, false);
    assert.equal(body.autoInjectIntoContext, false);
  }
  assert.equal(strategyBody(STRATEGY_ROWS.find((row) => row.strategy === 'ReciprocalRankFusion')).rrfK, 60);
  assert.deepEqual(strategyBody(STRATEGY_ROWS.find((row) => row.strategy === 'WeightedFusion')).tierWeights, { vector: 0.6, fulltext: 0.3, graph: 0.1 });
  assert.deepEqual(rankingBodyFor({ strategy: 'ScoreMerge', policy: {} }, { finalTopK: 3 }), { ...RANKING_BASE, finalTopK: 3 });
});

test('the read-back finds a wrong strategy, a field that was not kept and a wrong effective knob', () => {
  const row = STRATEGY_ROWS.find((entry) => entry.strategy === 'WeightedFusion');
  const sent = strategyBody(row);
  const effective = { strategy: 'WeightedFusion', resolvedStrategy: 'WeightedFusion', strategyDegradedReason: null, source: 'tenant', tierWeights: { vector: 0.6, fulltext: 0.3, graph: 0.1 }, rrfK: 60 };
  const good = { ...sent, effective };
  assert.deepEqual(readBackProblems(row, sent, good), []);
  assert.ok(readBackProblems(row, sent, { ...good, strategy: 'ScoreMerge' }).some((text) => /strategy ScoreMerge/.test(text)));
  assert.ok(readBackProblems(row, sent, { ...good, minScore: 0.4 }).some((text) => /minScore/.test(text)));
  assert.ok(readBackProblems(row, sent, { ...good, effective: { ...effective, tierWeights: { vector: 0.6, fulltext: 0.9, graph: 0.1 } } }).some((text) => /fulltext/.test(text)));
  const degraded = readBackProblems(row, sent, { ...good, effective: { ...effective, resolvedStrategy: 'ScoreMerge', strategyDegradedReason: 'ranker_not_registered' } });
  assert.ok(degraded.some((text) => /resolvedStrategy ScoreMerge instead of WeightedFusion \(ranker_not_registered\)/.test(text)), 'a strategy the host degrades is not a measurement of it');
  assert.ok(degraded.some((text) => /strategyDegradedReason/.test(text)));
  assert.ok(readBackProblems(row, sent, { ...good, effective: { ...effective, source: 'template' } }).some((text) => /effective.source template/.test(text)));
  assert.ok(readBackProblems(row, sent, { ...good, effective: { ...effective, resolvedStrategy: undefined } }).some((text) => /no effective.resolvedStrategy/.test(text)));
  assert.ok(readBackProblems(row, sent, { ...good, effective: { ...effective, strategy: 'ScoreMerge' } }).some((text) => /effective.strategy ScoreMerge/.test(text)));
  const rrf = STRATEGY_ROWS.find((entry) => entry.strategy === 'ReciprocalRankFusion');
  assert.ok(readBackProblems(rrf, strategyBody(rrf), { ...strategyBody(rrf), effective: { strategy: 'ReciprocalRankFusion', resolvedStrategy: 'ReciprocalRankFusion', source: 'tenant', rrfK: 10 } }).some((text) => /rrfK/.test(text)));
});

test('the body that restores a policy carries every field of the PUT, and the differences list what did not survive', () => {
  const policy = { strategy: 'RecencyImportance', topKPerBackend: 30, finalTopK: 6, minScore: 0.25, recencyHalfLifeHours: 72, importanceWeight: 0.5, enableCrossEncoderRerank: true, rerankModelId: 'model-a', autoInjectIntoContext: true, autoInjectTokenBudget: 800, tierWeights: { vector: 0.7 }, rrfK: 30, rerankCandidates: 25, autoInjectUsePreviousMessage: false, effective: {}, limits: {} };
  const body = rankingBodyFromPolicy(policy);
  assert.deepEqual(Object.keys(body).sort(), Object.keys(RANKING_BASE).sort());
  assert.equal(body.minScore, 0.25);
  assert.equal(body.rerankModelId, 'model-a');
  assert.equal(body.autoInjectUsePreviousMessage, false);
  assert.deepEqual(rankingDifferences(body, policy), []);
  assert.deepEqual(rankingDifferences(body, { ...policy, minScore: null, rerankModelId: null }).sort(), ['minScore', 'rerankModelId']);
  assert.deepEqual(rankingDifferences({ tierWeights: { vector: 0.7 } }, { tierWeights: { vector: 0.8 } }), ['tierWeights']);
  assert.deepEqual(rankingDifferences({ tierWeights: null }, { tierWeights: {} }), []);
  assert.deepEqual(rankingBodyFromPolicy({ strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5 }), { ...RANKING_BASE });
});

test('the tier weight cases put all the weight on one tier', () => {
  for (const entry of TIER_WEIGHT_CASES) assert.equal(Object.values(entry.tierWeights).filter((weight) => weight > 0).length, 1, entry.id);
});

// ---- lanes and their cleanup ----------------------------------------------------------------------------------------------------

import { deactivateLater } from '../real-tests/lib/accounts.mjs';
import { openLane } from '../real-tests/lib/memory-lab.mjs';

const fakeContext = () => {
  const cleanups = [];
  return {
    cleanups,
    offline: false,
    provider: { name: 'p' },
    model: 'm',
    client: { url: 'http://host', tenant: 't' },
    chatUnavailableReason: () => null,
    createAgent: async () => ({ name: 'lab-agent' }),
    defer: (label, fn, options = {}) => cleanups.push({ label, fn, ...options })
  };
};
const scenarioT = { must: () => {}, check: () => true, addRun: () => {}, addEvidence: () => {} };

test('an account is deactivated at the end of the scenario by default and at the end of the run when asked', () => {
  const ctx = fakeContext();
  deactivateLater(ctx, 'lari-demo-tmp-a');
  deactivateLater(ctx, 'lari-demo-tmp-b', { scenario: false });
  assert.deepEqual(ctx.cleanups.map((entry) => [entry.label, entry.scenario, entry.always]), [['deactivate the account lari-demo-tmp-a', true, true], ['deactivate the account lari-demo-tmp-b', false, true]]);
});

test('a lane of one scenario registers its cleanups for the end of the scenario, a run lane for the end of the run, and a lane is opened once', async () => {
  const user = { del: async () => ({ status: 200 }) };
  for (const [scope, expected] of [['scenario', true], ['run', false]]) {
    const ctx = fakeContext();
    const lane = await openLane(scenarioT, ctx, { id: `x-${scope}`, userName: 'lari-demo-tmp-x', corpus: CORPORA.en, clear: false, scope, existing: { user, userId: 'u1' } });
    assert.equal(lane.scope, scope);
    assert.equal(lane.userId, 'u1');
    assert.equal(lane.agent.name, 'lab-agent');
    assert.deepEqual(ctx.cleanups.map((entry) => entry.scenario), [expected], `the erase of the memories of a ${scope} lane`);
    assert.equal(await openLane(scenarioT, ctx, { id: `x-${scope}`, userName: 'lari-demo-tmp-x', corpus: CORPORA.en }), lane, 'the lab keeps the lane of a run');
    assert.equal(ctx.cleanups.length, 1);
  }
});

// ---- embedding and run helpers ---------------------------------------------------------------------------------------------------

test('the alternative embedding is parsed from JSON and refuses what is not usable', () => {
  assert.deepEqual(parseEmbeddingSpec('{"module":" google-gemini ","model":"m-1","dimensions":768}'), { embedding: { module: 'google-gemini', model: 'm-1', dimensions: 768 } });
  assert.deepEqual(parseEmbeddingSpec('{"model":"m-1"}'), { embedding: { model: 'm-1' } });
  for (const text of [undefined, '', '  ']) assert.equal(parseEmbeddingSpec(text).error, 'empty');
  assert.match(parseEmbeddingSpec('{oops').error, /JSON/);
  assert.match(parseEmbeddingSpec('[1]').error, /object/);
  assert.match(parseEmbeddingSpec('{"dimensions":0}').error, /dimensions/);
  assert.match(parseEmbeddingSpec('{"dimensions":9000}').error, /dimensions/);
  assert.match(parseEmbeddingSpec('{}').error, /none of/);
});

test('an embedding equals the one in use by module, model and length, ignoring case', () => {
  const active = { module: 'Google-Gemini', model: 'm-1', dimensions: 768 };
  assert.equal(sameEmbedding({ module: 'google-gemini', model: 'M-1', dimensions: 768 }, active), true);
  assert.equal(sameEmbedding({ model: 'm-1' }, active), false, 'a missing module is the host default, not the active one');
  assert.equal(sameEmbedding({ module: 'google-gemini', model: 'm-1', dimensions: 1024 }, active), false);
  assert.equal(sameEmbedding({ module: 'google-gemini', model: 'm-1' }, active), true, 'an absent length follows the active one');
});

test('run states: terminal states end a run and an active run is one that is not over', () => {
  for (const state of ['Completed', 'Cancelled', 'Failed']) assert.equal(isTerminalReindexState(state), true);
  for (const state of ['Pending', 'Running']) assert.equal(isActiveReindexRun({ state }), true);
  assert.equal(isActiveReindexRun({ state: 'Completed' }), false);
  assert.equal(isActiveReindexRun(null), false);
});

test('not worse allows a tolerance and names the metric that fell', () => {
  assert.deepEqual(notWorse({ mrr: 0.8, recall5: 0.9 }, { mrr: 0.8, recall5: 0.9 }), { ok: true, worse: [] });
  assert.equal(notWorse({ mrr: 0.8, recall5: 0.9 }, { mrr: 0.75, recall5: 0.95 }).ok, false);
  assert.equal(notWorse({ mrr: 0.8, recall5: 0.9 }, { mrr: 0.75, recall5: 0.95 }, ['mrr', 'recall5'], 0.1).ok, true);
  assert.deepEqual(notWorse({ mrr: 0.8 }, { mrr: 0.5 }, ['mrr']).worse, [{ metric: 'mrr', before: 0.8, after: 0.5 }]);
});

test('numbers from the environment fall back when they are empty, not numeric or below the minimum', () => {
  assert.equal(numberFrom(undefined, 600), 600);
  assert.equal(numberFrom('', 600), 600);
  assert.equal(numberFrom('abc', 600), 600);
  assert.equal(numberFrom('30', 600, 10), 30);
  assert.equal(numberFrom('5', 600, 10), 600);
  assert.equal(numberFrom('0.1', 0), 0.1);
});

test('the erasure marks are read from the audit entries and the vector jobs of erased memories are found', () => {
  const entries = [
    { action: 'Write', memoryId: 'a', detail: '[deleted]', deletedAt: '2026-01-01T00:00:00Z' },
    { action: 'Write', memoryId: 'b', detail: 'The user likes tea', deletedAt: null },
    { action: 'Write', memoryId: 'c', detail: '[deleted]', deletedAt: null },
    { action: 'Search', memoryId: 'a', detail: 'tea' },
    { action: 'Write', memoryId: 'other', detail: 'x' }
  ];
  assert.deepEqual(unmarkedWrites(entries, ['a', 'b', 'c']).map((entry) => entry.memoryId), ['b', 'c']);
  assert.deepEqual(unmarkedWrites([{ Action: 0, MemoryId: 'z', Detail: 'text' }], ['z']).map((entry) => entry.MemoryId), ['z'], 'numeric action and PascalCase fields');
  assert.deepEqual(jobsOfMemories({ items: [{ memoryId: 'a' }, { memoryId: 'q' }] }, ['a']), [{ memoryId: 'a' }]);
  assert.deepEqual(jobsOfMemories({ items: [] }, ['a']), []);
});

// ---- metrics and the report ------------------------------------------------------------------------------------------------------

test('query metrics: precision@k counts positions, recall@k the gold keys found, reciprocal rank the first gold, a key twice counts once', () => {
  const metrics = queryMetrics(['x', 'g1', 'g1', 'g2', 'y'], ['g1', 'g2'], 5);
  close(metrics.precision, 2 / 5);
  close(metrics.recall, 1);
  close(metrics.rr, 1 / 2);
  assert.equal(metrics.hit, 1);
  assert.deepEqual(queryMetrics(['x'], ['g'], 5), { precision: 0, recall: 0, rr: 0, hit: 0 });
  close(queryMetrics(['a', 'x', 'y', 'b'], ['a', 'b'], 3).recall, 1 / 2);
  close(queryMetrics(['a'], ['a'], 1).precision, 1);
});

test('the aggregate of a cell is the mean of its queries and is zero without queries', () => {
  const cell = aggregateCell([{ ranked: ['g'], gold: ['g'] }, { ranked: ['x', 'g'], gold: ['g'] }], 5);
  assert.equal(cell.n, 2);
  close(cell.mrr, 0.75);
  close(cell.hit, 1);
  close(cell.precision, (1 / 5 + 1 / 5) / 2);
  assert.deepEqual(aggregateCell([], 5), { n: 0, precision: 0, recall: 0, mrr: 0, hit: 0 });
  assert.equal(cutoffFrom(undefined), 5);
  assert.equal(cutoffFrom('3'), 3);
  assert.equal(cutoffFrom('50'), 5);
  assert.equal(cutoffFrom('x'), 5);
});

const row = (strategy, language, lists, extra = {}) => ({ strategy, language, requested: strategy, resolved: strategy, queries: lists.map(([id, kind, ranked, gold]) => ({ id, kind, ranked, gold })), ...extra });

const ROWS = [
  row('ScoreMerge', 'en', [['q1', 'lexical', ['a', 'b'], ['a']], ['q2', 'paraphrase', ['x', 'c'], ['c']]]),
  row('ScoreMerge', 'pt-BR', [['q1', 'lexical', ['a'], ['a']], ['q2', 'accent', ['x'], ['r']]]),
  row('ReciprocalRankFusion', 'en', [['q1', 'lexical', ['a'], ['a']], ['q2', 'paraphrase', ['c'], ['c']]]),
  row('ReciprocalRankFusion', 'pt-BR', [['q1', 'lexical', ['a'], ['a']]]),
  row('GraphBoosted', 'en', [], { skipped: 'the host has the graph recall off' }),
  row('GraphBoosted', 'pt-BR', [['q1', 'lexical', ['a'], ['a']]], { resolved: 'ScoreMerge' })
];

test('the report has one cell per measured strategy and language, lists skipped rows and rows that ran another strategy', () => {
  const report = buildRetrievalReport(ROWS, { k: 5, generatedAt: '2026-01-01T00:00:00.000Z' });
  assert.deepEqual(report.cells.map((cell) => `${cell.strategy}/${cell.language}`), ['ScoreMerge/en', 'ScoreMerge/pt-BR', 'ReciprocalRankFusion/en', 'ReciprocalRankFusion/pt-BR']);
  assert.deepEqual(report.skipped, [{ strategy: 'GraphBoosted', language: 'en', reason: 'the host has the graph recall off' }]);
  assert.deepEqual(report.degraded, [{ strategy: 'GraphBoosted', language: 'pt-BR', requested: 'GraphBoosted', resolved: 'ScoreMerge' }]);
  const scoreMergeEn = report.cells[0];
  close(scoreMergeEn.mrr, 0.75);
  close(scoreMergeEn.recall, 1);
  close(scoreMergeEn.precision, (1 / 5 + 1 / 5) / 2);
  assert.equal(report.cells[1].mrr, 0.5, 'a query with no gold found counts as 0');
  assert.deepEqual(Object.keys(scoreMergeEn.byKind).sort(), ['lexical', 'paraphrase']);
  assert.deepEqual(report.languages, ['en', 'pt-BR']);
});

test('thresholds are parsed strictly: a typo in a metric name is an error, not a guard that turns itself off', () => {
  assert.deepEqual(parseThresholds(undefined), { thresholds: {} });
  assert.deepEqual(parseThresholds('{"pt-BR":{"ReciprocalRankFusion":{"mrr":0.6}}}'), { thresholds: { 'pt-BR': { ReciprocalRankFusion: { mrr: 0.6 } } } });
  assert.match(parseThresholds('{"en":{"*":{"mmr":0.5}}}').error, /unknown metric 'mmr'/);
  assert.match(parseThresholds('{"en":{"*":{"mrr":1.5}}}').error, /from 0 to 1/);
  assert.match(parseThresholds('{"en":{"*":{"mrr":"high"}}}').error, /from 0 to 1/);
  assert.match(parseThresholds('{"en":1}').error, /keyed by strategy/);
  assert.match(parseThresholds('nope').error, /JSON/);
  assert.match(parseThresholds('[]').error, /object/);
});

test('the thresholds are loaded from inline JSON or a file, and a file that cannot be read is an error', () => {
  assert.deepEqual(loadThresholds('{"en":{"*":{"hit":0.5}}}').thresholds, { en: { '*': { hit: 0.5 } } });
  assert.deepEqual(loadThresholds('thresholds.json', () => '{"*":{"*":{"recall":0.4}}}').thresholds, { '*': { '*': { recall: 0.4 } } });
  assert.match(loadThresholds('missing.json', () => { throw new Error('ENOENT'); }).error, /could not be read/);
  assert.deepEqual(loadThresholds('').thresholds, {});
});

test('a threshold applies by language and strategy, with * as a wildcard and the exact entry winning', () => {
  const thresholds = { '*': { '*': { hit: 0.1 }, ScoreMerge: { mrr: 0.2 } }, 'pt-BR': { '*': { mrr: 0.3 }, ReciprocalRankFusion: { mrr: 0.9 } } };
  assert.deepEqual(thresholdsFor(thresholds, 'en', 'ScoreMerge'), { hit: 0.1, mrr: 0.2 });
  assert.deepEqual(thresholdsFor(thresholds, 'pt-BR', 'ScoreMerge'), { hit: 0.1, mrr: 0.3 });
  assert.deepEqual(thresholdsFor(thresholds, 'pt-BR', 'ReciprocalRankFusion'), { hit: 0.1, mrr: 0.9 });
  assert.deepEqual(thresholdsFor({}, 'en', 'ScoreMerge'), {});
});

test('the checks mark a cell below its threshold and list the cells with no threshold as measured by the owner', () => {
  const report = buildRetrievalReport(ROWS, { k: 5 });
  const { checks, unbound } = checkThresholds(report, { 'pt-BR': { ScoreMerge: { mrr: 0.75 } }, en: { '*': { recall: 1 } } });
  const ptScoreMerge = checks.find((check) => check.language === 'pt-BR' && check.strategy === 'ScoreMerge');
  assert.equal(ptScoreMerge.ok, false, 'the pt-BR ScoreMerge MRR is 0.5, below 0.75');
  assert.equal(checks.filter((check) => check.language === 'en').every((check) => check.ok), true);
  assert.deepEqual(unbound, [{ strategy: 'ReciprocalRankFusion', language: 'pt-BR' }]);
  const none = checkThresholds(report, {});
  assert.equal(none.checks.length, 0);
  assert.equal(none.unbound.length, report.cells.length);
});

test('the Markdown report has the summary table, the thresholds, the owner section, the skipped and the degraded rows', () => {
  const report = buildRetrievalReport(ROWS, { k: 5, generatedAt: '2026-01-01T00:00:00.000Z' });
  const text = renderMarkdown(report, { thresholds: { en: { '*': { mrr: 0.5 } } } });
  assert.match(text, /^# Memory retrieval quality/);
  assert.match(text, /\| ScoreMerge \| en \| 2 \| 0\.200 \| 1\.000 \| 0\.750 \| 1\.000 \|/);
  assert.match(text, /## Thresholds/);
  assert.match(text, /## Measured by the owner/);
  assert.match(text, /- ReciprocalRankFusion, pt-BR/);
  assert.match(text, /## Not measured[\s\S]*graph recall off/);
  assert.match(text, /## Ran another strategy[\s\S]*GraphBoosted \| pt-BR \| GraphBoosted \| ScoreMerge/);
  assert.doesNotMatch(renderMarkdown(buildRetrievalReport([ROWS[0]], { k: 5 }), { thresholds: { en: { '*': { mrr: 0.1 } } } }), /Measured by the owner/);
  assert.equal(summaryRows(report).length, 4);
  assert.equal(summaryRows(report)[0][0], 'ScoreMerge');
});

test('the JSON report carries the cells, the thresholds, the checks and the cells measured by the owner, rounded', () => {
  const report = buildRetrievalReport(ROWS, { k: 5 });
  const json = toJson(report, { thresholds: { en: { ScoreMerge: { mrr: 0.5 } } } });
  assert.equal(json.k, 5);
  assert.equal(json.cells.length, 4);
  assert.equal(json.cells[0].mrr, 0.75);
  assert.equal(json.thresholdChecks.length, 1);
  assert.equal(json.thresholdChecks[0].ok, true);
  assert.equal(json.measuredByOwner.length, 3);
  assert.equal(json.degraded.length, 1);
  assert.doesNotThrow(() => JSON.parse(JSON.stringify(json)));
});

test('the report files are written into the folder', () => {
  const directory = mkdtempSync(join(tmpdir(), 'memory-quality-'));
  try {
    const paths = writeRetrievalReport(join(directory, 'nested'), buildRetrievalReport(ROWS, { k: 5 }));
    assert.match(readFileSync(paths.markdown, 'utf8'), /Memory retrieval quality/);
    assert.equal(JSON.parse(readFileSync(paths.json, 'utf8')).cells.length, 4);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

// ---- the suite -------------------------------------------------------------------------------------------------------------------

test('the memory-search suite loads with unique scenario ids, titles, needs and the suite prefix', async () => {
  const loaded = await import('../real-tests/scenarios/memory-search.mjs');
  assert.equal(loaded.suite, 'memory-search');
  const ids = loaded.scenarios.map((scenario) => scenario.id);
  assert.equal(new Set(ids).size, ids.length);
  assert.deepEqual(ids.sort(), ['memory-search.backfill', 'memory-search.embedding-guard', 'memory-search.erase-audit', 'memory-search.followups', 'memory-search.minscore-roundtrip', 'memory-search.outbox-visibility', 'memory-search.reindex', 'memory-search.rerank', 'memory-search.tier-weights']);
  for (const scenario of loaded.scenarios) {
    assert.ok(scenario.id.startsWith('memory-search.'));
    assert.ok(scenario.title && typeof scenario.run === 'function');
    assert.ok(Array.isArray(scenario.needs));
  }
});

test('the quality suite still loads and the memory matrix keeps its id', async () => {
  const loaded = await import('../real-tests/scenarios/quality.mjs');
  assert.ok(loaded.scenarios.some((scenario) => scenario.id === 'quality.memory-matrix'));
});

test('the memory-search suite is registered in the runner', () => {
  const source = readFileSync(new URL('../real-tests/run.mjs', import.meta.url), 'utf8');
  assert.match(source, /'memory-search'/);
});
