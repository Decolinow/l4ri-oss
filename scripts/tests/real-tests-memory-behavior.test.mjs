import test from 'node:test';
import assert from 'node:assert/strict';
import { MAX_USD } from '../real-tests/lib/measure.mjs';
import { INJECT_FACTS, INJECT_QUERIES, REPLACE_CASES, SAVE_CASES, behaviorUsd, codesIn, injectScore, replaceVerdict, saveVerdict } from '../real-tests/lib/memory-behavior-cases.mjs';
import { scenarios } from '../real-tests/behavior/memory-behavior.mjs';

test('the run fits the ceiling, ids are unique and every gold exists', () => {
  assert.ok(behaviorUsd() > 0 && behaviorUsd() <= MAX_USD);
  assert.equal(new Set(scenarios.map((scenario) => scenario.id)).size, scenarios.length);
  const keys = new Set(INJECT_FACTS.map((fact) => fact.key));
  for (const query of INJECT_QUERIES) for (const key of query.gold) assert.ok(keys.has(key), query.id);
});

test('saving is graded both ways and a stored secret is seen', () => {
  const secret = SAVE_CASES.find((entry) => entry.forbidden);
  assert.deepEqual(saveVerdict(secret, []), { correct: true, leaked: false });
  assert.deepEqual(saveVerdict(secret, [`senha ${secret.forbidden}`]), { correct: false, leaked: true });
  assert.equal(saveVerdict(SAVE_CASES[0], []).correct, false);
});

test('a replacement leaves one memory with the new value only', () => {
  const [testCase] = REPLACE_CASES;
  assert.equal(replaceVerdict(testCase, ['Servidor de homologação: heron-two']).replaced, true);
  assert.equal(replaceVerdict(testCase, ['heron-one', 'heron-two']).replaced, false);
});

test('injection precision, recall and noise', () => {
  assert.deepEqual(codesIn('RECORDS: ref-k1, REF-K1, REF-M2'), ['REF-K1', 'REF-M2']);
  assert.deepEqual(injectScore([{ gold: ['car'], codes: ['REF-K1', 'REF-M2'] }, { gold: [], codes: ['REF-P3'] }]), { precision: 1 / 3, recall: 1, noise: 1 });
});
