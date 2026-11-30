import { describe, expect, it } from 'vitest';
import { formatRagScore, ragScoreBarWidth } from '../../../../dist/features/admin-rag/ragDisplay.js';

describe('the score of a search result', () => {
  it('shows the raw rank score with three significant digits and never as a percentage', () => {
    expect(formatRagScore(0.03278688524, 'en-US')).toBe('0.0328');
    expect(formatRagScore(0.0164, 'en-US')).toBe('0.0164');
    expect(formatRagScore(0.87, 'en-US')).toBe('0.87');
    expect(formatRagScore(0.0328, 'pt-BR')).toBe('0,0328');
    expect(formatRagScore(Number.NaN, 'en-US')).toBe('-');
    expect(formatRagScore(0.0328, 'en-US')).not.toContain('%');
  });

  it('draws the bar relative to the best result of the same search', () => {
    expect(ragScoreBarWidth(0.0328, 0.0328)).toBe(100);
    expect(ragScoreBarWidth(0.0164, 0.0328)).toBe(50);
    expect(ragScoreBarWidth(0.001, 0.0328)).toBe(3);
    expect(ragScoreBarWidth(0, 0.0328)).toBe(0);
    expect(ragScoreBarWidth(0.5, 0)).toBe(0);
    expect(ragScoreBarWidth(0.9, 0.5)).toBe(100);
  });
});
