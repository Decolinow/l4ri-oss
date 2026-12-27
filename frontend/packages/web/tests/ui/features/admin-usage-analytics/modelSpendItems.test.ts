import { expect, test } from 'vitest';
import { modelSpendItems, readableModelName } from '../../../../dist/features/admin-usage-analytics/usageBreakdown.js';

test('the spend by model, media included, adds up to the total', () => {
  const items = modelSpendItems({
    byModel: [{ provider: 'openai', modelId: 'gpt', totalCost: 3 }, { provider: 'fal', modelId: 'flux', totalCost: 1 }],
    byGeneration: [
      { provider: 'fal', modelId: 'flux', cost: 2 },
      { provider: 'voice', modelId: null, cost: 4 },
    ],
  });
  expect(items.map((item) => [item.label, item.value])).toEqual([['openai / gpt', 3], ['fal / flux', 3], ['voice (model not named)', 4]]);
  expect(items.reduce((sum, item) => sum + item.value, 0)).toBe(10);
});

test('says a known model the way a person does, without the provider or the date', () => {
  expect(readableModelName('anthropic', 'claude-opus-4-1-20250805')).toBe('Claude Opus 4.1');
  expect(readableModelName('anthropic', 'claude-sonnet-5')).toBe('Claude Sonnet 5');
  expect(readableModelName('google-gemini', 'gemini-2.5-flash')).toBe('Gemini 2.5 Flash');
  expect(readableModelName('google-gemini', 'unknown')).toBe('Gemini (model not named)');
});
