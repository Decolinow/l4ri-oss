import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { PreferencesPage } from '../../../../dist/features/preferences/PreferencesPage.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/LariThemeProvider.js';
import { resetPreferences } from '../../../../dist/app/preferences/userPreferences.js';
import { setPreferencesSyncStatus } from '../../../../dist/app/preferences/serverPreferences.js';

const mocks = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  refreshProfile: vi.fn(async () => undefined),
  adoptSession: vi.fn(),
  logoutAll: vi.fn(async () => undefined),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: { displayName: 'Ana', userName: 'ana', email: 'ana@example.com' },
    apiFetch: mocks.apiFetch,
    refreshProfile: mocks.refreshProfile,
    adoptSession: mocks.adoptSession,
    logoutAll: mocks.logoutAll,
  }),
}));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body ?? {} }) as Response;

const renderPage = () => render(<LariThemeProvider><PreferencesPage /></LariThemeProvider>);

beforeEach(() => {
  window.localStorage.clear();
  resetPreferences();
  mocks.apiFetch.mockReset();
  mocks.adoptSession.mockReset();
  setPreferencesSyncStatus('local');
});

afterEach(cleanup);

const openPassword = () => fireEvent.click(screen.getByRole('button', { name: 'Change password' }));

const fillPasswords = (current: string, next: string, confirm: string) => {
  if (!screen.queryByLabelText(/Current password/)) openPassword();
  fireEvent.change(screen.getByLabelText(/Current password/), { target: { value: current } });
  fireEvent.change(screen.getByLabelText(/^\*?\s*New password/), { target: { value: next } });
  fireEvent.change(screen.getByLabelText(/Confirm new password/), { target: { value: confirm } });
};

describe('PreferencesPage', () => {
  test('applies and stores a density choice, and never stores a secret', () => {
    renderPage();

    fireEvent.click(screen.getByText('Compact'));

    const stored = window.localStorage.getItem('lari.preferences-v1') ?? '';
    expect(stored).toContain('"density":"compact"');
    expect(JSON.stringify({ ...window.localStorage }).toLowerCase()).not.toMatch(/password|secret/);
  });

  test('is organised in named groups that the index lists', () => {
    renderPage();

    const titles = screen.getAllByRole('heading', { level: 2 }).map((heading) => heading.textContent);
    expect(titles).toEqual(expect.arrayContaining(['Display', 'Language and region', 'Chat and voice', 'Notices', 'Memory', 'Account and security']));
    fireEvent.click(screen.getByRole('button', { name: 'Account and security' }));
    expect(document.activeElement?.id).toBe('preferences-account');
  });

  test('on a phone lists the sections and opens one at a time', () => {
    // The index test leaves a section in the address, which a phone would open at once.
    window.history.replaceState(null, '', window.location.pathname);
    const original = window.matchMedia;
    window.matchMedia = ((query: string) => ({
      matches: query.includes('768px'),
      media: query,
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
      addListener: () => undefined,
      removeListener: () => undefined,
    })) as unknown as typeof window.matchMedia;
    try {
      renderPage();
      expect(screen.queryByRole('button', { name: 'Sign out of all devices' })).toBeNull();

      fireEvent.click(screen.getByRole('button', { name: /Account and security/ }));
      expect(screen.getByRole('button', { name: 'Sign out of all devices' })).toBeInTheDocument();
      expect(window.location.hash).toBe('#preferences-account');

      fireEvent.click(screen.getByRole('button', { name: /Preferences/ }));
      expect(screen.queryByRole('button', { name: 'Sign out of all devices' })).toBeNull();
    } finally {
      window.matchMedia = original;
      window.history.replaceState(null, '', window.location.pathname);
    }
  });

  test('restores the display settings from within the Appearance card', () => {
    renderPage();

    const reset = screen.getByRole('button', { name: 'Reset display settings' });
    expect(reset.closest('#preferences-display')).not.toBeNull();
  });

  test('signs out of every device after a confirmation', async () => {
    renderPage();

    fireEvent.click(screen.getByRole('button', { name: 'Sign out of all devices' }));
    expect(mocks.logoutAll).not.toHaveBeenCalled();
    fireEvent.click(await screen.findByRole('button', { name: 'Sign out' }));

    await waitFor(() => expect(mocks.logoutAll).toHaveBeenCalled());
  });

  test('the password button stays disabled until the form is valid', () => {
    renderPage();
    expect(screen.queryByLabelText(/Current password/)).toBeNull();
    openPassword();
    const button = screen.getByRole('button', { name: 'Change password' });
    expect(button).toBeDisabled();

    fillPasswords('OldPass!12345', 'short', 'short');
    expect(button).toBeDisabled();
    expect(screen.getByText('Use at least 10 characters.')).toBeInTheDocument();

    fillPasswords('OldPass!12345', 'NewPass!67890', 'different');
    expect(button).toBeDisabled();
    expect(screen.getByText('The passwords do not match.')).toBeInTheDocument();

    fillPasswords('OldPass!12345', 'NewPass!67890', 'NewPass!67890');
    expect(button).toBeEnabled();
  });

  test('a successful change adopts the new session, clears the fields and never touches storage', async () => {
    const session = { accessToken: 'new-token', expiresAt: 'x', profile: {} };
    mocks.apiFetch.mockResolvedValue(reply(200, session));
    renderPage();

    fillPasswords('OldPass!12345', 'NewPass!67890', 'NewPass!67890');
    fireEvent.click(screen.getByRole('button', { name: 'Change password' }));

    await waitFor(() => expect(mocks.adoptSession).toHaveBeenCalledWith(session));
    // The page also reads the personal MCP connections and channel links; this is the call the form made.
    const [url, init] = mocks.apiFetch.mock.calls.find(([, options]) => options?.method)!;
    expect(url).toBe('/api/auth/me/password');
    expect(JSON.parse(init.body)).toEqual({ currentPassword: 'OldPass!12345', newPassword: 'NewPass!67890' });
    expect((screen.getByLabelText(/Current password/) as HTMLInputElement).value).toBe('');
    expect(JSON.stringify({ ...window.localStorage })).not.toContain('NewPass');
  });

  test('a wrong current password is shown on that field', async () => {
    mocks.apiFetch.mockResolvedValue(reply(403, { code: 'invalid_current_password', message: 'The current password is not correct.' }));
    renderPage();

    fillPasswords('wrong-pass', 'NewPass!67890', 'NewPass!67890');
    fireEvent.click(screen.getByRole('button', { name: 'Change password' }));

    expect(await screen.findByText('The current password is not correct.')).toBeInTheDocument();
    expect(mocks.adoptSession).not.toHaveBeenCalled();
  });

  test('a host without the route shows "Not available on this server"', async () => {
    mocks.apiFetch.mockResolvedValue(reply(404));
    renderPage();

    fillPasswords('OldPass!12345', 'NewPass!67890', 'NewPass!67890');
    fireEvent.click(screen.getByRole('button', { name: 'Change password' }));

    expect(await screen.findByText('Not available on this server')).toBeInTheDocument();
  });

  test('saves the display name with PATCH and refreshes the profile', async () => {
    mocks.apiFetch.mockResolvedValue(reply(200, {}));
    renderPage();

    fireEvent.change(screen.getByLabelText(/Display name/), { target: { value: 'Ana Souza' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save name' }));

    await waitFor(() => expect(mocks.refreshProfile).toHaveBeenCalled());
    // The page also reads the personal MCP connections and channel links; this is the call the form made.
    const [url, init] = mocks.apiFetch.mock.calls.find(([, options]) => options?.method)!;
    expect(url).toBe('/api/auth/me');
    expect(init.method).toBe('PATCH');
    expect(JSON.parse(init.body)).toEqual({ displayName: 'Ana Souza' });
  });

  test.each([
    ['local', /saved in this browser and apply to every account/],
    ['synced', /saved to your account and follow you to other browsers/],
    ['unavailable', /Not available on this server: display settings are saved in this browser only/],
    ['error', /Could not reach the server: display settings are saved in this browser for now/],
  ] as const)('says where the display settings are kept when the sync status is %s', (status, text) => {
    setPreferencesSyncStatus(status);
    renderPage();

    expect(screen.getByText(text)).toBeInTheDocument();
  });

  test('names what is missing beside a disabled Change password', () => {
    renderPage();
    openPassword();
    expect(screen.getByText('Required: Current password, New password')).toBeInTheDocument();

    fillPasswords('OldPass!12345', 'NewPass!67890', '');
    expect(screen.getByText('Required: Confirm new password')).toBeInTheDocument();

    fillPasswords('OldPass!12345', 'NewPass!67890', 'NewPass!67890');
    expect(screen.queryByText(/^Required:/)).toBeNull();
  });
});
