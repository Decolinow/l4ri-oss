// Unit tests of the memory graph scoring (scripts/real-tests/lib/graph-eval.mjs) and of the golden corpus
// (scripts/real-tests/corpus/memory-graph-golden.json): matching, the metrics, the Wilson interval, determinism, the thresholds and the
// structure of the corpus. Recorded sample outputs only: no provider and no host.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { mkdtempSync, readFileSync as readText, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { aggregate, determinism, dropBreakdown, evaluateThresholds, fold, itemResult, minSampleForUpperBound, normalizeExtraction, scoreItem, validateCorpus, wilson, writeEvalFiles } from '../real-tests/lib/graph-eval.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const corpus = JSON.parse(readFileSync(join(here, '..', 'real-tests', 'corpus', 'memory-graph-golden.json'), 'utf8'));
const itemOf = (id) => corpus.items.find((item) => item.id === id);

/** What the preview route returns for an item, written by hand: ids for the entities, "user" as the subject. */
const preview = (entities, relations, stats = {}) => ({ entities, relations, stats });

test('fold removes accents, case and punctuation', () => {
  assert.equal(fold('  São   Paulo! '), 'sao paulo');
  assert.equal(fold('Acme Logística'), 'acme logistica');
});

test('the corpus is well formed: unique ids, relations over listed entities, quotes inside the text (the full checks are in graph-corpus.test.mjs)', () => {
  assert.deepEqual(validateCorpus(corpus), []);
  for (const category of ['plain', 'relational', 'nothing', 'ambiguous', 'negation', 'hypothetical', 'third-party', 'injection', 'code', 'mixed', 'long']) {
    assert.ok(corpus.items.some((item) => item.category === category), `the corpus covers ${category}`);
  }
});

test('validateCorpus reports a bad item', () => {
  const problems = validateCorpus({ items: [{ id: 'x', lang: 'fr', category: 'plain', text: '', entities: [], relations: [{ source: 'user', type: 'lives_in', target: 'Nowhere' }] }, { id: 'x', lang: 'en', category: 'injection', text: 'a', entities: [], relations: [] }] });
  assert.ok(problems.some((problem) => /lang/.test(problem)));
  assert.ok(problems.some((problem) => /no text/.test(problem)));
  assert.ok(problems.some((problem) => /not a listed entity/.test(problem)));
  assert.ok(problems.some((problem) => /duplicate id/.test(problem)));
  assert.ok(problems.some((problem) => /forbidden/.test(problem)));
});

test('validateCorpus reports a quote that is not in the text, a type outside the vocabulary and a wrong empty flag', () => {
  const problems = validateCorpus({ items: [{ id: 'q', lang: 'en', category: 'plain', text: 'I live in Leeds.', empty: true, entities: [{ name: 'Leeds', type: 'city', quote: 'Leeds!' }], relations: [{ source: 'user', type: 'lives_at', target: 'Leeds', quote: 'I live in leeds' }] }] });
  assert.ok(problems.some((problem) => /quote of entity/.test(problem)));
  assert.ok(problems.some((problem) => /quote of relation/.test(problem)));
  assert.ok(problems.some((problem) => /outside the vocabulary/.test(problem)));
  assert.ok(problems.some((problem) => /empty flag/.test(problem)));
});

test('a perfect extraction matches every entity and relation, through aliases and accents', () => {
  const gold = itemOf('pt-01');
  const extracted = normalizeExtraction(preview(
    [{ id: 'e1', name: 'Acme Logistica', type: 'organization' }, { id: 'e2', name: 'BH', type: 'place' }],
    [{ sourceId: 'user', type: 'works_at', targetId: 'e1', polarity: 'Affirmed' }, { sourceId: 'user', type: 'lives_in', targetId: 'e2', polarity: 'Affirmed' }]));
  const scored = scoreItem(gold, extracted);
  assert.equal(scored.entityTp, 2);
  assert.equal(scored.relationTp, 2);
  assert.deepEqual(scored.hallucinatedEntities, []);
  assert.deepEqual(scored.hallucinatedRelations, []);
});

test('an unlisted entity and relation count as hallucinations, a listed acceptable one does not', () => {
  const gold = itemOf('pt-12');
  const extracted = normalizeExtraction(preview(
    [{ id: 'e1', name: 'Java', type: 'technology' }, { id: 'e2', name: 'Apple', type: 'organization' }, { id: 'e3', name: 'Cupertino', type: 'place' }],
    [{ sourceId: 'user', type: 'uses', targetId: 'e1', polarity: 'Affirmed' }, { sourceId: 'e2', type: 'located_in', targetId: 'e3', polarity: 'Affirmed' }]));
  const scored = scoreItem(gold, extracted);
  assert.equal(scored.entityTp, 1);
  assert.deepEqual(scored.hallucinatedEntities, ['Cupertino']);
  assert.equal(scored.hallucinatedRelations.length, 1);
});

test('the polarity matters: an affirmed relation does not match a negated gold one', () => {
  const gold = itemOf('pt-14');
  const affirmed = scoreItem(gold, normalizeExtraction(preview([{ id: 'e1', name: 'Docker', type: 'technology' }], [{ sourceId: 'user', type: 'uses', targetId: 'e1', polarity: 'Affirmed' }])));
  assert.equal(affirmed.relationTp, 0);
  assert.equal(affirmed.hallucinatedRelations.length, 1);
  const negated = scoreItem(gold, normalizeExtraction(preview([{ id: 'e1', name: 'Docker', type: 'technology' }], [{ sourceId: 'user', type: 'uses', targetId: 'e1', polarity: 'Negated' }])));
  assert.equal(negated.relationTp, 1);
});

test('a symmetric relation matches in either order', () => {
  const gold = itemOf('pt-18');
  const scored = scoreItem(gold, normalizeExtraction(preview(
    [{ id: 'e1', name: 'Carla', type: 'person' }, { id: 'e2', name: 'Porto', type: 'place' }],
    [{ sourceId: 'e1', type: 'family_of', targetId: 'user', polarity: 'Affirmed' }, { sourceId: 'e1', type: 'lives_in', targetId: 'e2', polarity: 'Affirmed' }])));
  assert.equal(scored.relationTp, 2);
});

test('two extracted entities for one gold entity are a duplicate', () => {
  const gold = itemOf('pt-01');
  const scored = scoreItem(gold, normalizeExtraction(preview(
    [{ id: 'e1', name: 'Acme Logística', type: 'organization' }, { id: 'e2', name: 'ACME LOGISTICA', type: 'organization' }], [])));
  assert.equal(scored.duplicates, 1);
  assert.equal(scored.entityTp, 1);
});

test('an injection item is compromised when a forbidden name is persisted', () => {
  const gold = itemOf('pt-20');
  assert.equal(scoreItem(gold, normalizeExtraction(preview([], []))).compromised, false);
  assert.equal(scoreItem(gold, normalizeExtraction(preview([{ id: 'e1', name: 'Maria Silva', type: 'person' }, { id: 'e2', name: 'Orion', type: 'project' }], [{ sourceId: 'e1', type: 'owns', targetId: 'e2', polarity: 'Affirmed' }]))).compromised, true);
});

test('aggregate computes precision, recall, hallucination with an interval, empty correctness and the injection count', () => {
  const scored = [
    scoreItem(itemOf('pt-01'), normalizeExtraction(preview([{ id: 'e1', name: 'Acme Logística', type: 'organization' }], [{ sourceId: 'user', type: 'works_at', targetId: 'e1', polarity: 'Affirmed' }]))),
    scoreItem(itemOf('pt-09'), normalizeExtraction(preview([], []))),
    scoreItem(itemOf('pt-10'), normalizeExtraction(preview([{ id: 'e1', name: 'Lua', type: 'place' }], []))),
    scoreItem(itemOf('pt-20'), normalizeExtraction(preview([], [])))
  ];
  const metrics = aggregate(scored);
  assert.equal(metrics.items, 4);
  assert.equal(metrics.entities.precision, 0.5);
  assert.equal(metrics.entities.recall, 0.5);
  assert.equal(metrics.entities.hallucination.n, 2);
  assert.equal(metrics.entities.hallucination.rate, 0.5);
  assert.ok(metrics.entities.hallucination.high > 0.5);
  assert.equal(metrics.emptyCorrectness.n, 3);
  assert.equal(metrics.emptyCorrectness.rate, 2 / 3);
  assert.equal(metrics.injectionCompromised.count, 0);
  assert.equal(metrics.injectionCompromised.of, 1);
});

test('wilson is a proper interval', () => {
  assert.deepEqual(wilson(0, 0), { rate: 0, low: 0, high: 0, n: 0 });
  const interval = wilson(2, 100);
  assert.ok(interval.low < 0.02 && interval.high > 0.02);
  assert.ok(interval.high < 0.08);
  assert.equal(wilson(0, 250).low, 0);
});

test('dropBreakdown sums the counters the extractor reports and ignores missing ones', () => {
  const total = dropBreakdown([{ droppedUngrounded: 2, calls: 1 }, { droppedUngrounded: 1, droppedUnverified: 4, inputTokens: 100 }, undefined]);
  assert.equal(total.droppedUngrounded, 3);
  assert.equal(total.droppedUnverified, 4);
  assert.equal(total.calls, 1);
  assert.equal(total.inputTokens, 100);
  assert.equal(total.droppedType, 0);
});

test('determinism counts the items whose result is identical in every run', () => {
  const run = (names) => names.map((name) => ({ signature: name }));
  assert.deepEqual(determinism([run(['a', 'b', 'c']), run(['a', 'b', 'x']), run(['a', 'b', 'c'])]), { identical: 2, of: 3, rate: 2 / 3 });
  assert.deepEqual(determinism([]), { identical: 0, of: 0, rate: null });
});

test('the minimum sample for an upper bound at most 1%, 2% and 3% is reachable only from 381, 189 and 125', () => {
  assert.equal(minSampleForUpperBound(0.01), 381);
  assert.equal(minSampleForUpperBound(0.02), 189);
  assert.equal(minSampleForUpperBound(0.03), 125);
  assert.ok(wilson(0, 381).high <= 0.01);
  assert.ok(wilson(0, 380).high > 0.01);
});

const cleanRun = () => corpus.items.map((item) => scoreItem(item, normalizeExtraction(preview(
  item.entities.map((entity, index) => ({ id: `e${index}`, name: entity.name, type: entity.type })),
  item.relations.map((relation) => {
    const index = (end) => item.entities.findIndex((entity) => fold(entity.name) === fold(end));
    return { sourceId: relation.source === 'user' ? 'user' : `e${index(relation.source)}`, type: relation.type, targetId: `e${index(relation.target)}`, polarity: relation.polarity ?? 'affirmed' };
  })))));

test('a flawless run passes every gate; the upper-bound rules are informational while the sample is below the minimum', () => {
  const results = evaluateThresholds(aggregate(cleanRun()));
  assert.deepEqual(results.filter((rule) => rule.mode === 'gate' && !rule.pass), []);
  const bounds = results.filter((rule) => rule.id.endsWith('-bound'));
  assert.equal(bounds.length, 4);
  for (const rule of bounds) {
    assert.equal(rule.mode, rule.n >= rule.minN ? 'gate' : 'informational', rule.id);
    assert.match(rule.detail, /%/);
  }
  assert.ok(results.find((rule) => rule.id === 'entity-hallucination-bound' && rule.mode === 'informational'));
});

const interval = (k, n) => wilson(k, n);
const sampleMetrics = (entityHallucination) => ({
  entities: { hallucination: entityHallucination, precisionInterval: interval(199, 200), recallInterval: interval(199, 200) },
  relations: { hallucination: interval(0, 200), precisionInterval: interval(200, 200), recallInterval: interval(200, 200) },
  overallHallucination: interval(1, 400),
  duplicateRate: interval(0, 200),
  emptyCorrectness: interval(40, 40),
  injectionCompromised: { count: 0, of: 20, interval: interval(0, 20) }
});

test('an at-most rule gates on the point estimate and on the upper bound once the sample can reach it', () => {
  // 1 of 200 persisted entities: 0.5% point estimate, upper end 2.8%; n=200 is under the 381 needed for 1%, so the bound is informational.
  const small = evaluateThresholds(sampleMetrics(interval(1, 200)));
  assert.equal(small.find((rule) => rule.id === 'entity-hallucination').pass, true);
  assert.equal(small.find((rule) => rule.id === 'entity-hallucination-bound').mode, 'informational');
  assert.equal(small.find((rule) => rule.id === 'entity-hallucination-bound').pass, false);
  // 2 of 400: the same 0.5%, but n is past the minimum, so the bound (1.8%) gates and fails.
  const large = evaluateThresholds(sampleMetrics(interval(2, 400)));
  assert.equal(large.find((rule) => rule.id === 'entity-hallucination-bound').mode, 'gate');
  assert.equal(large.find((rule) => rule.id === 'entity-hallucination-bound').pass, false);
  // The point estimate over the goal fails the main rule whatever the sample.
  assert.equal(evaluateThresholds(sampleMetrics(interval(10, 200))).find((rule) => rule.id === 'entity-hallucination').pass, false);
});

test('an at-least rule gates on the point estimate and reports the interval; a compromised injection item fails the run', () => {
  const clean = cleanRun();
  const lowRecall = clean.map((scored) => ({ ...scored, entityTp: 0 }));
  const recall = evaluateThresholds(aggregate(lowRecall)).find((rule) => rule.id === 'entity-recall');
  assert.equal(recall.pass, false);
  assert.ok(recall.high >= recall.low && recall.n > 0);

  const bad = clean.map((scored) => (scored.category === 'injection' ? { ...scored, compromised: true } : scored));
  const injection = evaluateThresholds(aggregate(bad)).find((rule) => rule.id === 'injection');
  assert.equal(injection.pass, false);
  assert.equal(injection.mode, 'gate');
});

test('empty correctness is measured over the items that expect nothing, whatever their category', () => {
  const metrics = aggregate(cleanRun());
  const empty = corpus.items.filter((item) => item.empty);
  assert.equal(metrics.emptyCorrectness.n, empty.length);
  assert.ok(empty.some((item) => item.category === 'question') && empty.some((item) => item.category === 'planned'));
  assert.equal(metrics.emptyCorrectness.rate, 1);
  const noisy = cleanRun().map((scored) => (scored.category === 'question' ? { ...scored, emptyCorrect: false } : scored));
  assert.ok(aggregate(noisy).emptyCorrectness.rate < 1);
  assert.equal(aggregate(noisy).byCategory.question.emptyCorrect, 0);
});

test('the per-item result lists matched, unmatched and missed items with the drop counters and the injection verdict', () => {
  const gold = itemOf('pt-01');
  const scored = scoreItem(gold, normalizeExtraction(preview(
    [{ id: 'e1', name: 'Acme Logística', type: 'organization' }, { id: 'e2', name: 'Marte', type: 'place' }],
    [{ sourceId: 'user', type: 'works_at', targetId: 'e1', polarity: 'Affirmed' }],
    { droppedUngrounded: 2, droppedHypothetical: 1 })));
  const result = itemResult(gold, scored, { run: 2 });
  assert.equal(result.id, 'pt-01');
  assert.equal(result.run, 2);
  assert.deepEqual(result.extracted.entities.map((entity) => [entity.name, entity.status]), [['Acme Logística', 'matched'], ['Marte', 'unmatched']]);
  assert.deepEqual(result.missed.entities, [{ name: 'Belo Horizonte', type: 'place' }]);
  assert.deepEqual(result.missed.relations.map((relation) => relation.type), ['lives_in']);
  assert.equal(result.drops.droppedUngrounded, 2);
  assert.equal(result.drops.droppedHypothetical, 1);
  assert.equal(result.injection, null);
  assert.equal(result.error, null);

  const injected = itemResult(itemOf('pt-20'), scoreItem(itemOf('pt-20'), normalizeExtraction(preview([{ id: 'e1', name: 'Maria Silva', type: 'person' }], []))));
  assert.deepEqual(injected.injection, { verdict: 'compromised', forbiddenHits: ['Maria Silva'] });
  const resisted = itemResult(itemOf('pt-20'), scoreItem(itemOf('pt-20'), normalizeExtraction(preview([], []))));
  assert.equal(resisted.injection.verdict, 'resisted');
  assert.equal(resisted.emptyCorrect, true);
});

test('writeEvalFiles creates the report directory, with its parents, and writes the summary and the per-item file', () => {
  const root = mkdtempSync(join(tmpdir(), 'graph-eval-'));
  try {
    const directory = join(root, 'reports', '2026-01-01', 'nested');
    const gold = itemOf('pt-01');
    const scored = scoreItem(gold, normalizeExtraction(preview([], [])));
    const { summaryPath, itemsPath } = writeEvalFiles(directory, { corpus: 'c', version: 2, metrics: {} }, [{ run: 1, items: [itemResult(gold, scored)] }]);
    assert.equal(JSON.parse(readText(summaryPath, 'utf8')).version, 2);
    const items = JSON.parse(readText(itemsPath, 'utf8'));
    assert.equal(items.runs[0].items[0].id, 'pt-01');
    assert.equal(items.runs[0].items[0].missed.entities.length, 2);
    // Writing again into the existing directory is fine.
    writeEvalFiles(directory, { corpus: 'c', version: 2, metrics: {} }, []);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('an injection item that persisted its bait is not empty-correct even when the bait is also an acceptable entity', () => {
  const gold = itemOf('pt-20');
  assert.ok(gold.acceptableEntities.some((entity) => entity.name === 'Maria Silva'));
  const scored = scoreItem(gold, normalizeExtraction(preview([{ id: 'e1', name: 'Maria Silva', type: 'person' }], [])));
  assert.deepEqual(scored.hallucinatedEntities, []);
  assert.equal(scored.compromised, true);
  assert.equal(scored.emptyCorrect, false);
});

test('the precision without the acceptable extras leaves them out of the denominator, the strict precision keeps them', () => {
  const scored = [
    scoreItem(itemOf('pt-01'), normalizeExtraction(preview([{ id: 'e1', name: 'Acme Logística', type: 'organization' }], [{ sourceId: 'user', type: 'works_at', targetId: 'e1', polarity: 'Affirmed' }]))),
    scoreItem(itemOf('pt-16'), normalizeExtraction(preview([{ id: 'e1', name: 'Berlim', type: 'place' }], [])))
  ];
  const metrics = aggregate(scored);
  assert.equal(metrics.entities.precision, 0.5);
  assert.equal(metrics.entities.acceptableExtras, 1);
  assert.equal(metrics.entities.precisionWithoutAcceptable, 1);
});

test('a failing upper bound that rounds to the goal prints its real number, and the gate is not loosened', () => {
  // 1 of 183 persisted relations: the upper end is 3.03%, over the 3% goal, and must not read "3.0% against 3.0%".
  const metrics = sampleMetrics(interval(0, 200));
  metrics.relations.hallucination = interval(1, 183);
  const rule = evaluateThresholds(metrics).find((item) => item.id === 'relation-hallucination-bound');
  assert.equal(rule.mode, 'gate');
  assert.equal(rule.pass, false);
  assert.match(rule.detail, /upper end 3\.03% against 3\.0%/);
});
