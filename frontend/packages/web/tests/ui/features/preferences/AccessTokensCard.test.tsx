import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { AccessTokensCard } from '../../../../dist/features/preferences/AccessTokensCard.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn(), permissions: [] as string[] }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, profile: { userId: 'u', roles: [], permissions: mocks.permissions } }),
}));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, headers: new Headers(), json: async () => body ?? {} }) as Response;

const token = {
  id: 'a', name: 'Backup script', tokenPrefix: 'lpt_abcd', permissions: ['lari.runs.execute'],
  expiresAt: '2027-01-01T00:00:00Z', lastUsedAt: null, revokedAt: null, active: true,
};

beforeEach(() => {
  mocks.apiFetch.mockReset();
  mocks.permissions = ['lari.runs.execute'];
});

afterEach(cleanup);

describe('AccessTokensCard', () => {
  test('creates a token and shows its value only until dismissed', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => init?.method === 'POST'
      ? reply(201, { token, value: 'lpt_the-value' })
      : reply(200, []));
    render(<AccessTokensCard />);

    fireEvent.change(await screen.findByLabelText(/Token name/), { target: { value: 'Backup script' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Permissions' }));
    const options = await waitFor(() => {
      const found = document.querySelectorAll('.ant-select-item-option');
      expect(found.length).toBe(1);
      return found;
    });
    fireEvent.click(options[0]);
    fireEvent.click(screen.getByRole('button', { name: 'Create token' }));

    expect(await screen.findByDisplayValue('lpt_the-value')).toBeTruthy();
    const post = mocks.apiFetch.mock.calls.find(([, init]) => init?.method === 'POST');
    expect(JSON.parse(post![1].body)).toEqual({ name: 'Backup script', permissions: ['lari.runs.execute'], expiresInDays: 30 });
    fireEvent.click(screen.getByRole('button', { name: 'I have copied it' }));
    expect(screen.queryByDisplayValue('lpt_the-value')).toBeNull();
    expect(JSON.stringify({ ...window.localStorage })).not.toContain('lpt_the-value');
  });

  test('revokes a token after the confirmation', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => init?.method === 'DELETE' ? reply(204) : reply(200, [token]));
    render(<AccessTokensCard />);

    fireEvent.click(await screen.findByRole('button', { name: 'Revoke: Backup script' }));
    expect(mocks.apiFetch.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false);
    fireEvent.click(await screen.findByRole('button', { name: 'Revoke token' }));

    await waitFor(() => expect(mocks.apiFetch).toHaveBeenCalledWith('/api/me/tokens/a', { method: 'DELETE' }));
  });

  test('offers nothing to create to a person with no permissions', async () => {
    mocks.permissions = [];
    mocks.apiFetch.mockResolvedValue(reply(200, []));
    render(<AccessTokensCard />);

    expect(await screen.findByText('You have no access tokens.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Create token' })).toBeNull();
  });

  test('says when the list could not be loaded, and hides without the route', async () => {
    mocks.apiFetch.mockResolvedValue(reply(500));
    render(<AccessTokensCard />);
    expect(await screen.findByRole('alert')).toBeTruthy();
    cleanup();

    mocks.apiFetch.mockResolvedValue(reply(404));
    const { container } = render(<AccessTokensCard />);
    await waitFor(() => expect(container.textContent).toBe(''));
  });
});
