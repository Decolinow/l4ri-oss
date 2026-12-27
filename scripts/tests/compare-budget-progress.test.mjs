import assert from 'node:assert/strict';
import { test } from 'node:test';
import { differences, pick } from '../compare-budget-progress.mjs';

const report = (wouldBlockNextCall, estimatedNextCallTokens) => ({ budgets: [{ budgetId: 'b1', wouldBlockNextCall, estimatedNextCallTokens, currentSpend: 5 }] });

test('only the block flag and the estimate are compared', () => {
  assert.deepEqual(pick(report(true, 100)), { b1: { wouldBlockNextCall: true, estimatedNextCallTokens: 100 } });
  assert.deepEqual(differences(pick(report(true, 100)), pick(report(true, 100)), 'b'), []);
});

test('a different value and a missing budget are reported', () => {
  assert.equal(differences(pick(report(true, 100)), pick(report(false, 90)), 'b').length, 2);
  assert.deepEqual(differences(pick(report(true, 100)), {}, 'b'), ['b: budget b1 is missing']);
});
