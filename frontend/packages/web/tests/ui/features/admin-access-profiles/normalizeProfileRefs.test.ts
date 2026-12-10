import { expect, test } from 'vitest';
import { normalizeProfileRefs } from '../../../../dist/features/admin-access-profiles/accessCatalog.js';

test('keeps object references and fills a missing name with the id', () => {
  expect(normalizeProfileRefs([{ id: 'viewer', name: 'Viewer', builtIn: true }, { id: 'apf_x' }])).toEqual([
    { id: 'viewer', name: 'Viewer', builtIn: true },
    { id: 'apf_x', name: 'apf_x', builtIn: false },
  ]);
});

test('turns bare text into references, so a string list and an object list read the same', () => {
  expect(normalizeProfileRefs(['viewer', ' operator '])).toEqual([
    { id: 'viewer', name: 'viewer', builtIn: false },
    { id: 'operator', name: 'operator', builtIn: false },
  ]);
});

test('skips entries that are neither, and anything that is not a list', () => {
  expect(normalizeProfileRefs([null, 3, {}, { id: 7 }, '', '  '])).toEqual([]);
  expect(normalizeProfileRefs(undefined)).toEqual([]);
  expect(normalizeProfileRefs('viewer')).toEqual([]);
});
