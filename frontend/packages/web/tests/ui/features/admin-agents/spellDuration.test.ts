import { expect, test } from 'vitest';
import { spellDuration } from '../../../../dist/features/admin-agents/AgentProviderSettings.js';

test('a duration code is written out and another value is kept', () => {
  expect(spellDuration('5m')).toBe('5 minutes');
  expect(spellDuration('1h')).toBe('1 hour');
  expect(spellDuration('Automatic')).toBe('Automatic');
});
