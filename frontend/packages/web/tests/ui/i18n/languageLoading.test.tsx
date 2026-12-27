import React from 'react';
import { render, screen } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import { ensureLanguage, isLanguageReady, registerLanguageLoader, registerMessages, setDefaultLanguage, t } from '../../../dist/i18n/index.js';
import { LanguageGate } from '../../../dist/app/LanguageGate.js';

test('a registered loader is downloaded once, and registered texts win over downloaded ones', async () => {
  const loader = vi.fn(async () => [{ 'Loaded word': 'primeira' }, { 'Loaded word': 'segunda', 'Other word': 'outra' }]);
  registerLanguageLoader('pt-BR', loader);
  registerMessages('pt-BR', { 'Other word': 'registrada' });
  expect(isLanguageReady('pt-BR')).toBe(false);

  await Promise.all([ensureLanguage('pt-BR'), ensureLanguage('pt-BR')]);
  await ensureLanguage('pt-BR');

  expect(loader).toHaveBeenCalledTimes(1);
  setDefaultLanguage('pt-BR');
  expect(t('Loaded word')).toBe('segunda');
  expect(t('Other word')).toBe('registrada');
  setDefaultLanguage('en-US');
});

test('a failed download leaves the language to be tried again', async () => {
  const error = vi.spyOn(console, 'error').mockImplementation(() => undefined);
  const loader = vi.fn().mockRejectedValueOnce(new Error('offline')).mockResolvedValue({ 'Retried word': 'de novo' });
  registerLanguageLoader('pt-BR', loader);

  await ensureLanguage('pt-BR');
  expect(isLanguageReady('pt-BR')).toBe(false);
  await ensureLanguage('pt-BR');
  expect(isLanguageReady('pt-BR')).toBe(true);
  expect(error).toHaveBeenCalled();
});

test('the application draws nothing until the texts of the language are there', async () => {
  let finish: () => void = () => undefined;
  registerLanguageLoader('pt-BR', () => new Promise((resolve) => { finish = () => resolve({ 'Gate word': 'porta' }); }));
  setDefaultLanguage('pt-BR');

  render(<LanguageGate language="pt-BR">{() => <p>{t('Gate word')}</p>}</LanguageGate>);
  expect(screen.queryByText('Gate word')).not.toBeInTheDocument();
  finish();

  expect(await screen.findByText('porta')).toBeInTheDocument();
  setDefaultLanguage('en-US');
});
