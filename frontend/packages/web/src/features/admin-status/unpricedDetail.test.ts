import { describe, expect, it } from 'vitest';
import { unpricedDetail } from './StatusOverview';

describe('the unpriced calls sentence', () => {
  it('is rebuilt from translatable parts, and other text is kept', () => {
    expect(unpricedDetail('In the last 30 days they count as zero in costs and money budgets. Models: a/b, c/d.'))
      .toBe('In the last 30 days they count as zero in costs and money budgets. Models: a/b, c/d.');
    expect(unpricedDetail('something else')).toBe('something else');
  });
});
