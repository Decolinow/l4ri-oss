import { describe, expect, it } from 'vitest';
import { periodText } from './BudgetProgressPanel';

describe('periodText', () => {
  it('rewrites the server window and keeps an unknown label', () => {
    expect(periodText('Monthly · December 2026')).toContain('2026');
    expect(periodText('Lifetime')).toBe('Lifetime');
    expect(periodText('Something else')).toBe('Something else');
  });
});
