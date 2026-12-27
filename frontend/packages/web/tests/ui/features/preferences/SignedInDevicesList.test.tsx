import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import { SignedInDevicesList, deviceName } from '../../../../dist/features/preferences/SignedInDevicesList.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({ useAuth: () => ({ apiFetch: mocks.apiFetch }) }));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body ?? {} }) as Response;

const session = (id: string, current: boolean, userAgent: string) =>
  ({ id, current, userAgent, createdAt: '2026-12-24T10:00:00Z' });

afterEach(cleanup);

describe('SignedInDevicesList', () => {
  test('names the browser and the system', () => {
    expect(deviceName('Mozilla/5.0 (Windows NT 10.0) AppleWebKit Chrome/140 Safari/537 Edg/140')).toBe('Edge · Windows');
    expect(deviceName('Mozilla/5.0 (iPhone; CPU iPhone OS 19 like Mac OS X) Version/19 Safari/604')).toBe('Safari · iPhone');
  });

  test('calls a client that is not a browser an app or script and shows no internal address', async () => {
    mocks.apiFetch.mockResolvedValue(reply(200, [{ ...session('n', false, 'node'), network: '10.42.x.x' }]));
    render(<SignedInDevicesList />);

    expect(await screen.findByText('App or script')).toBeInTheDocument();
    expect(screen.queryByText(/10\.42/)).toBeNull();
  });

  test('signs out one other device and never offers the one in use', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => init?.method === 'DELETE'
      ? reply(204)
      : reply(200, [session('a', true, 'Firefox Linux'), session('b', false, 'Chrome Android')]));
    render(<SignedInDevicesList />);

    fireEvent.click(await screen.findByRole('button', { name: 'Sign out: Chrome · Android' }));
    expect(screen.queryByRole('button', { name: 'Sign out: Firefox · Linux' })).toBeNull();
    fireEvent.click(await screen.findByRole('button', { name: 'Sign out' }));

    await waitFor(() => expect(screen.queryByText('Chrome · Android')).toBeNull());
    expect(mocks.apiFetch).toHaveBeenCalledWith('/api/auth/sessions/b', { method: 'DELETE' });
  });
});
