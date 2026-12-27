import { expect, test } from 'vitest';
import { modelRefusalMessage } from '../../../../dist/features/admin-agents/agentAdvanced.js';

test('rewords the catalog refusal of a copy model and leaves other messages alone', () => {
  expect(modelRefusalMessage("The copy model 'x-1' is not in the catalog of provider 'anthropic'."))
    .toBe('The copy model x-1 is not in the catalog of provider anthropic.');
  expect(modelRefusalMessage('Something else failed.')).toBe('Something else failed.');
});
