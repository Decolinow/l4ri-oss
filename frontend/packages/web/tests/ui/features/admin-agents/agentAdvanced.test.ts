import { expect, test } from 'vitest';
import {
  advancedDraftFromAgent, buildAdvancedFields, emptyAdvanced, validateAdvanced,
} from '../../../../dist/features/admin-agents/agentAdvanced.js';

const stored = {
  taskBudgetTokens: 50000,
  outcome: { criteria: [{ name: 'Facts', description: 'Only facts.' }], maxAttempts: 2, passScore: 9, minCriterionScore: 7 },
} as any;

test('sends nothing for untouched settings', () => {
  expect(buildAdvancedFields(advancedDraftFromAgent(stored), stored, false)).toEqual({});
  expect(buildAdvancedFields(emptyAdvanced, undefined, false)).toEqual({});
});

test('sends changes, clears what was turned off and keeps what the editor does not show', () => {
  const draft = { ...advancedDraftFromAgent(stored), taskBudgetTokens: null, reviewMaxAttempts: 3, toolExposureMode: 'Deferred' as const };

  expect(buildAdvancedFields(draft, stored, false)).toEqual({
    clearTaskBudget: true,
    toolExposureMode: 'Deferred',
    outcome: {
      criteria: [{ name: 'Facts', description: 'Only facts.' }], maxAttempts: 3, passScore: 9, maxCostUsd: null, minCriterionScore: 7,
      chatClientName: undefined, modelId: undefined,
    },
  });
  expect(buildAdvancedFields({ ...draft, reviewEnabled: false }, stored, false).clearOutcome).toBe(true);
});

test('refuses a small budget and a review without criteria', () => {
  expect(validateAdvanced({ ...emptyAdvanced, taskBudgetTokens: 10 })).toContain('20000');
  expect(validateAdvanced({ ...emptyAdvanced, reviewEnabled: true })).not.toBeNull();
  expect(validateAdvanced(emptyAdvanced)).toBeNull();
});
