import React from 'react';
import { act, cleanup, render } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import {
  PREFERENCES_SYNC_DEBOUNCE_MS,
  ServerPreferencesSync,
} from '../../../dist/app/preferences/ServerPreferencesSync.js';
import {
  documentSignature,
  fromServerDocument,
  getPreferencesSyncStatus,
  toServerDocument,
} from '../../../dist/app/preferences/serverPreferences.js';
import {
  DEFAULT_PREFERENCES,
  resetPreferences,
  updatePreferences,
} from '../../../dist/app/preferences/userPreferences.js';
import { LariThemeProvider } from '../../../dist/design-system/theme/LariThemeProvider.js';

const mocks = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  profile: { userId: 'user-1', tenantId: 'tenant-1' } as { userId: string; tenantId: string } | null,
}));

vi.mock('../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ profile: mocks.profile, apiFetch: mocks.apiFetch }),
}));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body ?? {} }) as Response;

const PATH = '/api/auth/me/preferences';

const mount = () => render(<LariThemeProvider><ServerPreferencesSync /></LariThemeProvider>);

/** Lets the initial GET and the state updates it causes settle. */
const settle = async () => {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(0);
  });
};

const puts = () => mocks.apiFetch.mock.calls.filter(([, init]) => init?.method === 'PUT');

beforeEach(() => {
  vi.useFakeTimers();
  window.localStorage.clear();
  resetPreferences();
  mocks.apiFetch.mockReset();
  mocks.profile = { userId: 'user-1', tenantId: 'tenant-1' };
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe('server preference documents', () => {
  test('the document carries every whitelisted key and nothing else', () => {
    const document = toServerDocument({ ...DEFAULT_PREFERENCES, density: 'compact' }, 'dark');

    expect(Object.keys(document).sort()).toEqual(
      ['chatDisplayMode', 'consoleNoticeApprovals', 'consoleNoticeFailures', 'consoleNoticeVideoReady', 'density', 'language', 'locale', 'messageTextSize', 'motion', 'sendMode', 'theme', 'timeZone'],
    );
    expect(document.theme).toBe('dark');
    expect(document.density).toBe('compact');
    expect(JSON.stringify(document).toLowerCase()).not.toMatch(/password|token|secret/);
  });

  test('a received document ignores unknown keys and invalid values', () => {
    expect(fromServerDocument({ theme: 'dark', density: 'huge', locale: 'xx-XX', extra: 'x', sendMode: 3 })).toEqual({ theme: 'dark' });
    expect(fromServerDocument(null)).toEqual({});
    expect(fromServerDocument('text')).toEqual({});
  });

  test('the signature does not depend on key order', () => {
    expect(documentSignature({ a: '1', b: '2' })).toBe(documentSignature({ b: '2', a: '1' }));
  });
});

describe('ServerPreferencesSync', () => {
  test('the server document wins over the local values after sign-in', async () => {
    updatePreferences({ density: 'comfortable', sendMode: 'modifier' });
    mocks.apiFetch.mockResolvedValue(reply(200, { preferences: { density: 'compact', theme: 'dark', locale: 'pt-BR' }, updatedAt: 'x' }));

    mount();
    await settle();

    expect(mocks.apiFetch).toHaveBeenCalledWith(PATH);
    expect(window.localStorage.getItem('lari.preferences-v1')).toContain('"density":"compact"');
    expect(window.localStorage.getItem('lari.preferences-v1')).toContain('"locale":"pt-BR"');
    // A key the server does not have keeps its local value.
    expect(window.localStorage.getItem('lari.preferences-v1')).toContain('"sendMode":"modifier"');
    expect(window.localStorage.getItem('lari.theme-mode')).toBe('dark');
    expect(getPreferencesSyncStatus()).toBe('synced');
  });

  test('applying the server document does not write it back', async () => {
    mocks.apiFetch.mockResolvedValue(reply(200, { preferences: { density: 'compact' } }));

    mount();
    await settle();
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS * 3); });

    expect(puts()).toHaveLength(0);
  });

  test('an empty server document with default local values sends nothing', async () => {
    mocks.apiFetch.mockResolvedValue(reply(200, { preferences: {}, updatedAt: null }));

    mount();
    await settle();
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS * 3); });

    expect(puts()).toHaveLength(0);
    expect(getPreferencesSyncStatus()).toBe('synced');
  });

  test('an empty server document is seeded from local choices that differ from the defaults', async () => {
    updatePreferences({ messageTextSize: 'large' });
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) =>
      init?.method === 'PUT' ? reply(200, {}) : reply(200, { preferences: {}, updatedAt: null }));

    mount();
    await settle();
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS + 10); });

    expect(puts()).toHaveLength(1);
    expect(JSON.parse(puts()[0][1].body).preferences.messageTextSize).toBe('large');
  });

  test('a burst of changes is saved once, after the debounce, as the whole document', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) =>
      init?.method === 'PUT' ? reply(200, {}) : reply(200, { preferences: {}, updatedAt: null }));
    mount();
    await settle();

    act(() => updatePreferences({ density: 'compact' }));
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS - 100); });
    act(() => updatePreferences({ motion: 'on' }));
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS - 100); });
    expect(puts()).toHaveLength(0);
    await act(async () => { await vi.advanceTimersByTimeAsync(200); });

    expect(puts()).toHaveLength(1);
    const [path, init] = puts()[0];
    expect(path).toBe(PATH);
    const sent = JSON.parse(init.body);
    expect(sent.preferences).toMatchObject({ density: 'compact', motion: 'on', theme: 'system', sendMode: 'enter' });
    expect(Object.keys(sent)).toEqual(['preferences']);
    expect(getPreferencesSyncStatus()).toBe('synced');
  });

  test('a host without the route keeps the preferences in this browser', async () => {
    mocks.apiFetch.mockResolvedValue(reply(404));
    mount();
    await settle();

    expect(getPreferencesSyncStatus()).toBe('unavailable');
    act(() => updatePreferences({ density: 'compact' }));
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS * 3); });

    expect(puts()).toHaveLength(0);
    expect(window.localStorage.getItem('lari.preferences-v1')).toContain('"density":"compact"');
  });

  test('501 is treated like a missing route', async () => {
    mocks.apiFetch.mockResolvedValue(reply(501));
    mount();
    await settle();

    expect(getPreferencesSyncStatus()).toBe('unavailable');
  });

  test('a route that disappears on save falls back to this browser', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) =>
      init?.method === 'PUT' ? reply(501) : reply(200, { preferences: {} }));
    mount();
    await settle();

    act(() => updatePreferences({ density: 'compact' }));
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS + 10); });

    expect(getPreferencesSyncStatus()).toBe('unavailable');
    expect(window.localStorage.getItem('lari.preferences-v1')).toContain('"density":"compact"');
  });

  test('a failing read reports an error and sends nothing', async () => {
    mocks.apiFetch.mockResolvedValue(reply(500));
    mount();
    await settle();
    act(() => updatePreferences({ density: 'compact' }));
    await act(async () => { await vi.advanceTimersByTimeAsync(PREFERENCES_SYNC_DEBOUNCE_MS * 3); });

    expect(getPreferencesSyncStatus()).toBe('error');
    expect(puts()).toHaveLength(0);
  });

  test('a network failure reports an error', async () => {
    mocks.apiFetch.mockRejectedValue(new Error('offline'));
    mount();
    await settle();

    expect(getPreferencesSyncStatus()).toBe('error');
  });

  test('nothing is requested while nobody is signed in', async () => {
    mocks.profile = null;
    mount();
    await settle();

    expect(mocks.apiFetch).not.toHaveBeenCalled();
    expect(getPreferencesSyncStatus()).toBe('local');
  });
});
