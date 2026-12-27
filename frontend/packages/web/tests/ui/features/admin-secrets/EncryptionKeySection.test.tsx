import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import { EncryptionKeySection } from '../../../../dist/features/admin-secrets/EncryptionKeySection.js';
import SecretsAdminPanel from '../../../../dist/features/admin-secrets/SecretsAdminPanel.js';

vi.setConfig({ testTimeout: 60000 });

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn(), permissions: [] as string[] }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, profile: { roles: [], permissions: mocks.permissions } }),
}));

const response = (body: unknown, status = 200) => ({ ok: status < 400, status, headers: new Headers(), json: async () => body });
const run = (over: object) => ({ state: 'Completed', dryRun: true, remainingUnderOldKeys: 0, canRemovePreviousKeys: false, sources: [], ...over });
const posted = () => mocks.apiFetch.mock.calls.filter((call) => call[1]?.method === 'POST').map((call) => JSON.parse(call[1].body));

function serve(found: object, written: object = run({ dryRun: false, canRemovePreviousKeys: true })) {
  let latest: object | null = null;
  mocks.apiFetch.mockImplementation(async (_url: string, init?: RequestInit) => {
    if (init?.method === 'POST') {
      const dryRun = JSON.parse(String(init.body)).dryRun;
      latest = dryRun ? found : written;
      return response({ ...latest, state: 'Running' }, 202);
    }
    return response({ supported: true, latest });
  });
}

beforeEach(() => {
  mocks.apiFetch.mockReset();
  mocks.permissions = [];
});

test('checks first, then writes again only after confirming, until nothing is left', async () => {
  serve(run({ remainingUnderOldKeys: 3 }));
  render(<EncryptionKeySection pollMs={5} />);
  expect(screen.queryByRole('button', { name: 'Write again with the current key' })).toBeNull();
  fireEvent.click(await screen.findByRole('button', { name: 'Check' }));
  expect(await screen.findByText('3 values depend on an old key.')).toBeTruthy();
  expect(posted()).toEqual([{ dryRun: true }]);
  fireEvent.click(screen.getByRole('button', { name: 'Write again with the current key' }));
  expect(posted()).toHaveLength(1);
  fireEvent.click(await screen.findByRole('button', { name: 'Write again' }));
  expect(await screen.findByText(/No stored value depends on an old key/)).toBeTruthy();
  expect(posted()).toEqual([{ dryRun: true }, { dryRun: false }]);
});

test('is hidden without the route', async () => {
  mocks.apiFetch.mockImplementation(async () => response({}, 404));
  const { container } = render(<EncryptionKeySection />);
  await waitFor(() => expect(mocks.apiFetch).toHaveBeenCalled());
  expect(container.textContent).toBe('');
});

test('the secrets screen does not ask about the key without the permission', async () => {
  mocks.permissions = ['lari.secrets.manage'];
  mocks.apiFetch.mockImplementation(async () => response([]));
  render(<SecretsAdminPanel onNotice={() => undefined} onError={() => undefined} />);
  expect(await screen.findByText('No secrets registered')).toBeTruthy();
  expect(mocks.apiFetch.mock.calls.some((call) => String(call[0]).includes('recryption'))).toBe(false);
});
