// Unit tests of the pure helpers of the policy scenarios (scripts/real-tests/lib/policy-cases.mjs, lib/ranking-corpus.mjs) and the load of
// the new suites: the ordering properties the ranking scenario asserts, the floor arithmetic, the refusal catalogues and the ranking corpus.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  VALID_HYBRID, allDistinct, chunkKey, floorAbove, floorKeeping, invalidMemoryTemplates, invalidRagPolicies, invalidRankingPolicies, isNonIncreasing, isPrefixOf, isRedacted, orderOf, rankOfTitle, scoresOf, strategyOf
} from '../real-tests/lib/policy-cases.mjs';
import { IMPORTANCE_QUESTION, RANKING_DOCS, RANKING_QUESTIONS, rankingDocuments, validateRankingCorpus } from '../real-tests/lib/ranking-corpus.mjs';

const result = (documentId, chunkIndex, score, title) => ({ score, metadata: { documentId, chunkIndex, title } });

test('a chunk is keyed like the host keys it: <documentId>-<chunkIndex>', () => {
  assert.equal(chunkKey(result('d1', 4, 0.5, 't')), 'd1-4');
  assert.equal(chunkKey({ score: 1 }), 'unknown-0');
  assert.deepEqual(orderOf([result('a', 0, 0.9, 'A'), result('b', 2, 0.8, 'B')]), ['a-0', 'b-2']);
});

test('order properties: non-increasing scores, prefixes, distinct keys, rank of a title', () => {
  assert.ok(isNonIncreasing([0.9, 0.9, 0.4]));
  assert.ok(isNonIncreasing([]));
  assert.ok(!isNonIncreasing([0.5, 0.6]));
  assert.ok(isNonIncreasing([0.5, 0.5 + 1e-14]), 'float noise below 1e-12 is not an increase');
  assert.ok(isPrefixOf(['a', 'b'], ['a', 'b', 'c']));
  assert.ok(isPrefixOf([], ['a']));
  assert.ok(!isPrefixOf(['b'], ['a', 'b']));
  assert.ok(!isPrefixOf(['a', 'b', 'c'], ['a', 'b']));
  assert.ok(allDistinct(['a', 'b']) && !allDistinct(['a', 'a']));
  const list = [result('a', 0, 0.9, 'First'), result('b', 0, 0.8, 'Second')];
  assert.equal(rankOfTitle(list, 'Second'), 2);
  assert.equal(rankOfTitle(list, 'Missing'), 0);
  assert.deepEqual(scoresOf(list), [0.9, 0.8]);
});

test('a floor that keeps exactly the head of a list sits between the last kept and the first dropped score', () => {
  assert.equal(floorKeeping([0.9, 0.7, 0.5, 0.2], 2), 0.6);
  assert.equal(floorKeeping([0.9, 0.7, 0.5], 1), 0.8);
  assert.equal(floorKeeping([0.9, 0.5, 0.5, 0.2], 2), null, 'a tie at the cut cannot be separated');
  assert.equal(floorKeeping([0.9, 0.7], 2), null, 'nothing to drop');
  assert.equal(floorKeeping([0.9, 0.7], 0), null);
  const scores = [0.81, 0.62, 0.6, 0.1];
  const floor = floorKeeping(scores, 2);
  assert.deepEqual(scores.filter((score) => score >= floor), [0.81, 0.62]);
  assert.ok(floorAbove([0.4, 0.2]) > 0.4);
  assert.ok(floorAbove([]) > 0);
});

test('audit helpers read the strategy in either case and recognise a redacted search excerpt', () => {
  assert.equal(strategyOf({ resolvedStrategy: 'ScoreMerge' }), 'ScoreMerge');
  assert.equal(strategyOf({ ResolvedStrategy: 'GraphBoosted' }), 'GraphBoosted');
  assert.equal(strategyOf({}), null);
  assert.ok(isRedacted({ detail: '[redacted]', deletedAt: '2026-01-01T00:00:00Z' }));
  assert.ok(!isRedacted({ detail: '[redacted]' }));
  assert.ok(!isRedacted({ detail: 'a query', deletedAt: '2026-01-01T00:00:00Z' }));
});

test('every refusal case changes exactly what it names and carries a pattern', () => {
  const templates = invalidMemoryTemplates('lari-demo-tmp-x');
  assert.ok(templates.length >= 10);
  assert.ok(templates.every((entry) => entry.label && entry.body && entry.pattern instanceof RegExp));
  assert.equal(new Set(templates.map((entry) => entry.label)).size, templates.length, 'labels are unique');
  const base = { strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5 };
  const ranking = invalidRankingPolicies(base);
  assert.ok(ranking.every((entry) => JSON.stringify(entry.body) !== JSON.stringify(base)));
  const policies = invalidRagPolicies('lari-demo-tmp-y');
  assert.ok(policies.some((entry) => /GraphVector/.test(entry.label)));
  assert.ok(policies.every((entry) => entry.pattern instanceof RegExp));
  assert.equal(VALID_HYBRID.maxResults, 5);
});

test('the ranking corpus is sound: unique titles, files and contents, facts in their documents, a winner with the higher importance', () => {
  assert.deepEqual(validateRankingCorpus(), []);
  assert.equal(RANKING_DOCS.length, 7);
  assert.equal(rankingDocuments().length, 7);
  assert.equal(RANKING_QUESTIONS.length, 4);
  const winner = RANKING_DOCS.find((doc) => doc.title === IMPORTANCE_QUESTION.winner);
  const loser = RANKING_DOCS.find((doc) => doc.title === IMPORTANCE_QUESTION.loser);
  assert.ok(winner.importance > loser.importance);
  // the twins answer the question with the same words, so only the importance tells them apart
  const words = (text) => new Set(text.toLowerCase().match(/[a-z]+/g));
  const asked = words(IMPORTANCE_QUESTION.question);
  const overlap = (doc) => [...words(doc.content)].filter((word) => asked.has(word)).sort().join(',');
  assert.equal(overlap(winner), overlap(loser), 'both twins share exactly the same words with the question');
});

test('every gold question shares more words with its document than with any other document', () => {
  const words = (text) => new Set((text.toLowerCase().match(/[a-z]+/g) ?? []).filter((word) => word.length > 3));
  for (const question of RANKING_QUESTIONS) {
    const asked = words(question.question);
    const score = (doc) => [...words(`${doc.title} ${doc.content}`)].filter((word) => asked.has(word)).length;
    const gold = RANKING_DOCS.find((doc) => doc.title === question.gold);
    for (const other of RANKING_DOCS.filter((doc) => doc !== gold)) assert.ok(score(gold) > score(other), `${question.id}: '${question.gold}' (${score(gold)}) must beat '${other.title}' (${score(other)})`);
  }
});

test('the new suites load with unique scenario ids, a title, needs that exist in the manifest and a suite name', async () => {
  const { buildManifest } = await import('../real-tests/fixtures/manifest.mjs');
  const known = new Set(buildManifest({ providers: [], args: {}, offline: true }).map((entry) => entry.key));
  const seen = new Set();
  for (const file of ['memory-policies', 'retrieval-policy', 'platform']) {
    const loaded = await import(`../real-tests/scenarios/${file}.mjs`);
    assert.ok(loaded.suite, `${file} exports its suite name`);
    assert.ok(loaded.scenarios.length > 0);
    for (const scenario of loaded.scenarios) {
      assert.ok(scenario.id.startsWith(`${loaded.suite}.`), `${scenario.id} starts with its suite name`);
      assert.ok(!seen.has(scenario.id), `${scenario.id} is unique`);
      seen.add(scenario.id);
      assert.ok(scenario.title && typeof scenario.run === 'function');
      assert.ok(Array.isArray(scenario.needs), `${scenario.id} declares needs`);
      for (const need of scenario.needs) assert.ok(known.has(need), `${scenario.id} needs '${need}', which the manifest does not declare`);
    }
  }
});

// ---- search modes: fusion arithmetic, the heuristic boost, the queries of the mode scenarios --------------------------------------------

import {
  HEURISTIC_MAX_BOOST, allDistinctScores, chatRerankScores, closeTo, expectedFusedList, expectedRrf, expectedWeighted, heuristicBoost, keysAtScore, lexicalTerms, memoriesOf, minMaxNormalized, orderByScore, parseToolJson, returnedCount, rrfRankScores, sameMembers, scoresClose, withinUnion
} from '../real-tests/lib/policy-cases.mjs';
import { GRAPH_PHRASE, KEYWORD_QUESTION, NONSENSE_QUESTION, validateSearchModeQueries } from '../real-tests/lib/ranking-corpus.mjs';

test('single-source reciprocal rank fusion scores 1/(k+rank) and a chunk in two sources sums the two', () => {
  assert.deepEqual(rrfRankScores(3, 60), [1 / 61, 1 / 62, 1 / 63]);
  assert.deepEqual(rrfRankScores(2, 1), [1 / 2, 1 / 3]);
  assert.deepEqual(rrfRankScores(0), []);
  const scores = expectedRrf([['a', 'b', 'c'], ['b', 'x']], 60);
  assert.ok(closeTo(scores.get('a'), 1 / 61));
  assert.ok(closeTo(scores.get('b'), 1 / 62 + 1 / 61), 'b is second in one list and first in the other');
  assert.ok(closeTo(scores.get('x'), 1 / 62));
  assert.equal(scores.size, 4);
  assert.ok(closeTo(expectedRrf([['a', 'a', 'b']], 60).get('a'), 1 / 61), 'a chunk counts once per source');
});

test('weighted linear fusion normalizes each source to 0..1 and a source without spread is 1', () => {
  assert.deepEqual(minMaxNormalized([0.9, 0.5, 0.1]), [1, 0.5, 0]);
  assert.deepEqual(minMaxNormalized([0.4]), [1]);
  assert.deepEqual(minMaxNormalized([0.4, 0.4]), [1, 1]);
  const map = expectedWeighted(['a', 'b', 'c'], [0.9, 0.5, 0.1], 0.6);
  assert.ok(closeTo(map.get('a'), 0.6) && closeTo(map.get('b'), 0.3) && closeTo(map.get('c'), 0));
});

test('closeTo and scoresClose tolerate float noise and nothing else', () => {
  assert.ok(closeTo(0.1 + 0.2, 0.3));
  assert.ok(!closeTo(0.3, 0.31));
  assert.ok(closeTo(1e-12, 0), 'an absolute floor for values near 0');
  assert.ok(scoresClose([1, 0.5], [1, 0.5 + 1e-12]));
  assert.ok(!scoresClose([1], [1, 1]), 'different lengths');
  assert.ok(!scoresClose([1, 0.4], [1, 0.5]));
});

test('set helpers: same members in any order, union membership, keys tied at a score, order by a score map', () => {
  assert.ok(sameMembers(['a', 'b'], ['b', 'a']));
  assert.ok(!sameMembers(['a', 'b'], ['a', 'c']));
  assert.ok(!sameMembers(['a', 'a'], ['a', 'b']));
  assert.ok(withinUnion(['a', 'c'], ['a', 'b'], ['c']));
  assert.ok(!withinUnion(['z'], ['a'], ['b']));
  const list = [{ score: 1, metadata: { documentId: 'd', chunkIndex: 0 } }, { score: 1, metadata: { documentId: 'd', chunkIndex: 1 } }, { score: 0.5, metadata: { documentId: 'd', chunkIndex: 2 } }];
  assert.deepEqual(keysAtScore(list, 1), ['d-0', 'd-1']);
  const score = { a: 1, b: 3, c: 3 };
  assert.deepEqual(orderByScore(['a', 'b', 'c'], (key) => score[key]), ['b', 'c', 'a'], 'ties keep the list order');
  assert.ok(allDistinctScores([3, 2, 1]) && !allDistinctScores([3, 3, 1]));
});

test('the heuristic reranker boost is 1 plus half the share of distinct query words found, whole words only', () => {
  assert.equal(HEURISTIC_MAX_BOOST, 0.5);
  assert.equal(heuristicBoost('refund window', 'The refund window is closed'), 1.5, 'every query word found');
  assert.equal(heuristicBoost('refund window', 'A refund only'), 1.25, 'half of the words');
  assert.equal(heuristicBoost('refund window', 'Shipping times'), 1, 'none found');
  assert.equal(heuristicBoost('cat', 'a category of things'), 1, 'a part of a word does not match');
  assert.equal(heuristicBoost('pricing?', 'Pricing, plans'), 1.5, 'punctuation and case do not matter');
  assert.equal(heuristicBoost('refund refund REFUND', 'refund'), 1.5, 'distinct words');
  assert.equal(heuristicBoost('', 'anything'), 1);
  assert.deepEqual([...lexicalTerms('Café, 2 days!')].sort(), ['2', 'café', 'days']);
});

test('a chat-model reranker scores 1 - i/n', () => {
  assert.deepEqual(chatRerankScores(4), [1, 0.75, 0.5, 0.25]);
  assert.deepEqual(chatRerankScores(0), []);
});

test('memory search results are read from the tool JSON and the audit entry counts the returned memories', () => {
  const parsed = parseToolJson(JSON.stringify({ found: true, memories: [{ memoryId: 'm1', Content: 'a', relevance: 0.9, Importance: 3 }, { memoryId: 'm2', content: 'b', relevance: 0.4 }], config: { finalTopK: 6 } }));
  assert.deepEqual(memoriesOf(parsed).map((memory) => [memory.id, memory.relevance]), [['m1', 0.9], ['m2', 0.4]]);
  assert.deepEqual(memoriesOf(parsed).map((memory) => [memory.content, memory.importance]), [['a', 3], ['b', undefined]], 'both casings of the content are read');
  assert.deepEqual(memoriesOf({ found: false }), []);
  assert.equal(parseToolJson('not json'), null);
  assert.equal(returnedCount({ perBackendScores: { m1: 0.9, m2: 0.4 } }), 2);
  assert.equal(returnedCount({ PerBackendScores: { m1: 1 } }), 1);
  assert.equal(returnedCount({}), 0);
  assert.equal(returnedCount({ returnedCount: 3, perBackendScores: { fulltext: 0.5 } }), 3);
  assert.equal(returnedCount({ ReturnedCount: 0 }), 0);
});

test('the queries of the search-mode scenarios are sound against the ranking corpus', () => {
  assert.deepEqual(validateSearchModeQueries(), []);
  assert.ok(KEYWORD_QUESTION.question && NONSENSE_QUESTION && GRAPH_PHRASE.phrase);
});

test('expectedFusedList cuts every source to the cap before the fusion and breaks equal scores by first appearance', () => {
  const vector = ['a', 'b', 'c', 'd'];
  const keyword = ['x', 'a', 'd', 'c'];
  // Cap 4: a = 1/61 + 1/62, d = 1/64 + 1/63, c = 1/63 + 1/64, b = 1/62, x = 1/61.
  assert.deepEqual(expectedFusedList(vector, keyword, 4).map((entry) => entry.key), ['a', 'c', 'd', 'x']);
  // Cap 2: the sources are ['a', 'b'] and ['x', 'a'], so a leads, then b (1/62) and x (1/61) tie only by position: x scores more.
  assert.deepEqual(expectedFusedList(vector, keyword, 2).map((entry) => entry.key), ['a', 'x']);
  // The capped list is not the head of the longer one: at cap 4, d and c outrank b; at cap 2, d and c are not candidates at all.
  assert.notDeepEqual(expectedFusedList(vector, keyword, 2).map((entry) => entry.key), expectedFusedList(vector, keyword, 4).map((entry) => entry.key).slice(0, 2));
  // A single tie (b at rank 2 of the first list, x at rank 2 of the second): the first list's chunk comes first.
  assert.deepEqual(expectedFusedList(['p', 'b'], ['q', 'x'], 4).map((entry) => entry.key), ['p', 'q', 'b', 'x']);
});
