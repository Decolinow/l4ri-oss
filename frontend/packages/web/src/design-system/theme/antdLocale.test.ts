import { describe, expect, it } from 'vitest';
import { antdLocaleFor } from './antdLocale';

describe('antdLocaleFor', () => {
  it('names the clear button of inputs and selects in the interface language', () => {
    expect(antdLocaleFor('pt-BR').global?.clear).toBe('Limpar');
    expect(antdLocaleFor('en').global?.clear).toBe('Clear');
  });
});
