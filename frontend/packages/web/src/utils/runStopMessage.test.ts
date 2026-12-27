import { describe, expect, it } from 'vitest';
import { setDefaultLanguage } from '../i18n';
import { localizeRunStop } from './runStopMessage';

describe('a brand ceiling refusal', () => {
  it('writes the amounts in the reader language', () => {
    setDefaultLanguage('pt-BR');
    try {
      const said = localizeRunStop('brand_budget_exceeded: The brand-day cost cap 0.01 would be exceeded (0.06).');
      expect(said).toMatch(/R\$\s0,01/);
      expect(said).toMatch(/R\$\s0,06/);
    } finally {
      setDefaultLanguage('en');
    }
  });
});
