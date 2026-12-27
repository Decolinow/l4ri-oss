import React from 'react';
import { render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import { SpendNotice } from '../../../../dist/features/chat/SpendNotice.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, profile: { roles: [], permissions: [] } }),
}));

const answer = (body: unknown, status = 200) => mocks.apiFetch.mockImplementation(async () => ({
  ok: status < 400, status, headers: new Headers(), json: async () => body,
}));

beforeEach(() => mocks.apiFetch.mockReset());

const settled = () => waitFor(() => expect(mocks.apiFetch).toHaveBeenCalled());

test('without a limit nothing is shown', async () => {
  answer({ budget: { isUnlimited: true }, usagePercentage: 0, isAlert: false, isExceeded: false });
  render(<SpendNotice agentId="automatic" isRunning={false} />);
  await settled();
  expect(screen.queryByText(/limit/)).toBeNull();
  expect(String(mocks.apiFetch.mock.calls[0][0])).toBe('/api/lari/budgets/status');
});

test('warns at 80% of the shared limit without any amount', async () => {
  answer({ budget: { userId: null, isUnlimited: false, limit: null }, usagePercentage: 0.85, isAlert: false, isExceeded: false });
  render(<SpendNotice isRunning={false} />);
  expect(await screen.findByText('85% of the spending limit of the organization is used.')).toBeTruthy();
});

test('says that the own limit was reached', async () => {
  answer({ budget: { userId: 'u' }, usagePercentage: 1.2, isExceeded: true });
  render(<SpendNotice isRunning={false} />);
  expect(await screen.findByText(/Your spending limit was reached/)).toBeTruthy();
});

test('an error or a missing route shows nothing', async () => {
  answer({}, 404);
  render(<SpendNotice isRunning={false} />);
  await settled();
  expect(screen.queryByText(/limit/)).toBeNull();
});
