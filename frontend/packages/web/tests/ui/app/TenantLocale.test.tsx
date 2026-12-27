import React from 'react';
import { render, screen } from '@testing-library/react';
import { beforeEach, describe, expect, test, vi } from 'vitest';

const auth = vi.hoisted(() => ({
  value: { profile: null, authStatus: {} } as Record<string, unknown>,
}));

vi.mock('../../../dist/app/AuthContext.js', () => ({
  useAuth: () => auth.value,
}));

import { updatePreferences } from '../../../dist/app/preferences/userPreferences.js';
import { TenantLocale } from '../../../dist/app/TenantLocale.js';
import { useLariLocale } from '../../../dist/design-system/theme/LariLocaleProvider.js';

function Probe() {
  const { locale, currency, timeZone } = useLariLocale();
  return <span data-testid="probe">{`${locale}|${currency ?? 'none'}|${timeZone}`}</span>;
}

beforeEach(() => {
  auth.value = { profile: null, authStatus: {} };
  updatePreferences({ language: 'en-US' });
});

describe('TenantLocale', () => {
  test('uses the signed-in profile', () => {
    updatePreferences({ language: 'pt-BR' });
    auth.value = { profile: { locale: 'pt-BR', currency: 'BRL', timeZone: 'America/Sao_Paulo' }, authStatus: {} };
    render(<TenantLocale><Probe /></TenantLocale>);
    expect(screen.getByTestId('probe')).toHaveTextContent('pt-BR|BRL|America/Sao_Paulo');
  });

  test('uses the tenant authentication status before sign-in', () => {
    auth.value = { profile: null, authStatus: { locale: 'en-GB', currency: 'EUR', timeZone: 'Europe/Berlin' } };
    render(<TenantLocale><Probe /></TenantLocale>);
    expect(screen.getByTestId('probe')).toHaveTextContent('en-GB|EUR|Europe/Berlin');
  });

  test('writes values in the language of the user when the tenant locale is in another one', () => {
    updatePreferences({ language: 'pt-BR' });
    auth.value = { profile: { locale: 'en-US', currency: 'BRL', timeZone: 'America/Sao_Paulo' }, authStatus: {} };
    render(<TenantLocale><Probe /></TenantLocale>);
    expect(screen.getByTestId('probe')).toHaveTextContent('pt-BR|BRL|America/Sao_Paulo');
  });

  test('defaults for an older server that sends no presentation fields', () => {
    auth.value = { profile: { locale: null }, authStatus: undefined };
    render(<TenantLocale><Probe /></TenantLocale>);
    expect(screen.getByTestId('probe')).toHaveTextContent('en-US|none|UTC');
  });

  test('lets the host override the tenant locale only', () => {
    auth.value = { profile: { locale: 'pt-BR', currency: 'BRL', timeZone: 'America/Sao_Paulo' }, authStatus: {} };
    render(<TenantLocale locale="fr-FR"><Probe /></TenantLocale>);
    expect(screen.getByTestId('probe')).toHaveTextContent('fr-FR|BRL|America/Sao_Paulo');
  });
});
