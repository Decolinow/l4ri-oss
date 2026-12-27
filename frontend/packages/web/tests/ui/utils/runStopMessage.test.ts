import { describe, expect, it } from 'vitest';
import { localizeRunStop } from '../../../src/utils/runStopMessage';

describe('a run refused by the spending ceiling of a brand', () => {
  it('says the reason with the ceiling as money, without the code', () => {
    const text = localizeRunStop('brand_budget_exceeded: The brand-month cost cap 0 would be exceeded (0.0217). (BRL)');
    expect(text).toContain('monthly spending ceiling');
    expect(text).toContain('R$');
    expect(text).not.toContain('brand_budget_exceeded');
  });
});
