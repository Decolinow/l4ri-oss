import { describe, expect, it } from 'vitest';
import { formatRelativeTime } from '../../../../dist/features/trace/runHistoryQuery.js';
import { interfaceRelativeTimeFormat } from '../../../../dist/utils/formatting.js';

const NOW = Date.parse('2026-12-09T12:00:00Z');

describe('relative time follows the interface language, not the regional format', () => {
  it('says "8 minutes ago" for a Portuguese (Brazil) tenant', () => {
    expect(formatRelativeTime('2026-12-09T11:52:00Z', 'pt-BR', NOW)).toBe('8 minutes ago');
  });

  it('keeps the same words for every locale and every unit', () => {
    for (const locale of ['pt-BR', 'de-DE', 'en-GB']) {
      expect(formatRelativeTime('2026-12-09T09:00:00Z', locale, NOW)).toBe('3 hours ago');
      expect(formatRelativeTime('2026-12-07T12:00:00Z', locale, NOW)).toBe('2 days ago');
      expect(formatRelativeTime('2026-12-09T12:00:20Z', locale, NOW)).toBe('now');
    }
  });

  it('offers the English formatter to other screens (module list uses the short style)', () => {
    expect(interfaceRelativeTimeFormat({ numeric: 'auto', style: 'short' }).format(-3, 'hour')).toBe('3 hr. ago');
  });
});
