import { describe, expect, test } from 'vitest';
import { isPaletteShortcut, rankPaletteEntries } from '../../../../dist/app/frontend/paletteEntries.js';

const entries = [
  { id: 'p1', kind: 'page', label: 'Budgets', hint: 'Administration', path: '/admin/budgets' },
  { id: 'p2', kind: 'page', label: 'Usage analytics', hint: 'Spend and budgets', path: '/admin/analytics' },
  { id: 'a1', kind: 'agent', label: 'Support Bot', path: '/admin/agents' },
  { id: 'u1', kind: 'user', label: 'Ana Souza', hint: 'ana@example.com', path: '/admin/users' },
  { id: 'r1', kind: 'run', label: 'Support Bot run', hint: 'Completed', path: '/runs/r1' },
] as const;

describe('rankPaletteEntries', () => {
  test('puts a label that starts with the text before one that only contains it, and a hint match last', () => {
    expect(rankPaletteEntries(entries as never, 'budget').map((e) => e.id)).toEqual(['p1', 'p2']);
    expect(rankPaletteEntries(entries as never, 'ana@').map((e) => e.id)).toEqual(['u1']);
  });
  test('keeps the kind order with no text and caps each kind', () => {
    expect(rankPaletteEntries(entries as never, '').map((e) => e.kind)).toEqual(['page', 'page', 'agent', 'user', 'run']);
    expect(rankPaletteEntries(entries as never, '', 1).map((e) => e.id)).toEqual(['p1', 'a1', 'u1', 'r1']);
  });
  test('matches nothing for text no entry has', () => {
    expect(rankPaletteEntries(entries as never, 'zzz')).toEqual([]);
  });
});

describe('isPaletteShortcut', () => {
  const key = (overrides: Record<string, unknown>) => ({ key: 'k', ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, ...overrides }) as never;
  test('Ctrl+K and Cmd+K open it; a bare K or Ctrl+Shift+K does not', () => {
    expect(isPaletteShortcut(key({ ctrlKey: true }))).toBe(true);
    expect(isPaletteShortcut(key({ metaKey: true, key: 'K' }))).toBe(true);
    expect(isPaletteShortcut(key({}))).toBe(false);
    expect(isPaletteShortcut(key({ ctrlKey: true, shiftKey: true }))).toBe(false);
  });
});
