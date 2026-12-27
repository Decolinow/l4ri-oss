import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import { UsageTopRunsCard } from '../../../../dist/features/admin-usage-analytics/UsageTopRunsCard.js';
import { testsVisibility } from '../../../../dist/utils/showTests.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, profile: { roles: [], permissions: ['lari.usage.read'] } }),
}));

const answer = (body: unknown, status = 200) => mocks.apiFetch.mockImplementation(async () => ({
  ok: status < 400, status, headers: new Headers(), json: async () => body,
}));

const card = (onOpenRun?: (id: string) => void) => render(
  <UsageTopRunsCard since="2026-12-01" until="2026-12-26" agentName={() => 'Support'} onOpenRun={onOpenRun} />,
);

beforeEach(() => mocks.apiFetch.mockReset());

test('lists the runs of the period and opens one', async () => {
  answer({ currency: 'USD', runs: [{ runId: 'r1', agentId: 'a', modelCost: 1, mediaCost: 2, cost: 3, unpricedRecords: 0 }] });
  const open = vi.fn();
  card(open);
  expect(await screen.findByText('Support')).toBeTruthy();
  expect(String(mocks.apiFetch.mock.calls[0][0])).toContain('since=2026-12-01T00%3A00%3A00Z');
  fireEvent.click(screen.getByRole('button', { name: 'Open' }));
  expect(open).toHaveBeenCalledWith('r1');
});

test('says that the period had no cost', async () => {
  answer({ currency: 'USD', runs: [] });
  card();
  expect(await screen.findByText('No run cost anything in this period.')).toBeTruthy();
});

test('shows the refusal of the server', async () => {
  answer({ message: 'The window must be at most 92 days.' }, 400);
  card();
  expect(await screen.findByText(/at most 92 days/)).toBeTruthy();
});

test('shows no section on a server without the route', async () => {
  answer({}, 404);
  const { container } = card();
  await waitFor(() => expect(mocks.apiFetch).toHaveBeenCalled());
  expect(container.textContent).toBe('');
});

test('keeps test runs out of the list until asked, without losing their cost', async () => {
  answer({ currency: 'USD', otherRuns: { cost: 1, modelCost: 1, mediaCost: 0 }, runs: [
    { runId: 'r1', agentId: 'real', modelCost: 3, mediaCost: 0, cost: 3, unpricedRecords: 0 },
    { runId: 'r2', agentId: 'probe', modelCost: 5, mediaCost: 0, cost: 5, unpricedRecords: 0 },
  ] });
  render(<UsageTopRunsCard since="2026-12-01" until="2026-12-26" agentName={(id) => (id === 'probe' ? 'livetest-eval judge' : 'Support')} />);
  expect(await screen.findByText('Support')).toBeTruthy();
  expect(screen.queryByText('livetest-eval judge')).toBeNull();
  expect(screen.getByText('All other runs:').parentElement!.textContent).toContain('6');
  act(() => testsVisibility.set(true));
  expect(screen.getByText('livetest-eval judge')).toBeTruthy();
  act(() => testsVisibility.set(false));
});

test('shows runs of one assistant as one line with their number', async () => {
  answer({ currency: 'USD', runs: [
    { runId: 'r1', agentId: 'a', modelCost: 3, mediaCost: 0, cost: 3, unpricedRecords: 0 },
    { runId: 'r2', agentId: 'a', modelCost: 2, mediaCost: 0, cost: 2, unpricedRecords: 0 },
  ] });
  card();
  expect(await screen.findByText('Support')).toBeTruthy();
  expect(screen.getAllByText('Support')).toHaveLength(1);
  expect(screen.getByText('Support').parentElement!.textContent).toContain('×2');
});
