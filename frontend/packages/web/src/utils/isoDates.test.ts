import { describe, expect, it } from 'vitest';
import { readableDates } from './isoDates';

describe('readableDates', () => {
  it('writes a wall-clock time inside a sentence without moving it', () => {
    const shown = readableDates('Due 2026-12-25T10:00:00.');
    expect(shown).not.toContain('T10');
    expect(shown).toContain('10:00');
  });

  it('leaves other text alone', () => {
    expect(readableDates('Order 2026-12 of 10:00')).toBe('Order 2026-12 of 10:00');
  });
});
