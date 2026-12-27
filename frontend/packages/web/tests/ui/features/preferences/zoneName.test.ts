import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { getLanguage, setDefaultLanguage } from '../../../../src/i18n';
import { zoneName, zoneNameInSentence } from '../../../../src/features/preferences/zoneName';

describe('zoneName', () => {
  let before: ReturnType<typeof getLanguage>;
  beforeAll(() => { before = getLanguage(); setDefaultLanguage('pt-BR'); });
  afterAll(() => setDefaultLanguage(before));

  it('names the zone as people do, not by its identifier', () => {
    expect(zoneName('America/Sao_Paulo')).toBe('Horário de Brasília');
    expect(zoneNameInSentence('America/Sao_Paulo')).toBe('horário de Brasília');
  });

  it('keeps an unknown zone as it is', () => {
    expect(zoneNameInSentence('Nowhere/Land')).toBe('Nowhere/Land');
  });
});
