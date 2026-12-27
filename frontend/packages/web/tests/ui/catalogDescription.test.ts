import { afterEach, describe, expect, it } from 'vitest';
import { getLanguage, registerMessages, setDefaultLanguage } from '../../src/i18n';
import { catalogDescription } from '../../src/features/admin/catalogList';

describe('catalogDescription', () => {
  const before = getLanguage();
  afterEach(() => setDefaultLanguage(before));

  it('shows the translation a product registered for a server description', () => {
    registerMessages('pt-BR', { 'Writes the plan.': 'Escreve o plano.' });
    setDefaultLanguage('pt-BR');
    expect(catalogDescription('Writes the plan.')).toBe('Escreve o plano.');
    expect(catalogDescription('Kept as written.')).toBe('Kept as written.');
  });
});
