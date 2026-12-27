import { expect, test } from 'vitest';
import { ptBrProviderParameters } from '../../../dist/i18n/pt-BR/providerParameters.js';

test('the cache lifetime hints write the durations out in Portuguese', () => {
  const texts = Object.values(ptBrProviderParameters as Record<string, string>);
  expect(texts.filter((text) => /\b\d+[mh]\b/.test(text))).toEqual([]);
});
