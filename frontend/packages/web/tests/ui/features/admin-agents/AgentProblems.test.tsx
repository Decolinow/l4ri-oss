import React from 'react';
import { render, renderHook, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import { AgentProblemsList, useAgentProblems } from '../../../../dist/features/admin-agents/AgentProblems.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, profile: { roles: [], permissions: ['lari.agents.manage'] } }),
}));

const answer = (body: unknown, status = 200) => mocks.apiFetch.mockImplementation(async () => ({
  ok: status < 400, status, headers: new Headers(), json: async () => body,
}));

const report = (summary: string, lastSeenAt: string) => ({
  agentId: 'a1', category: 'data', toolName: null, summary, count: 2, firstSeenAt: lastSeenAt, lastSeenAt,
});

beforeEach(() => mocks.apiFetch.mockReset());

test('the newest group comes first', async () => {
  answer([report('old', '2026-12-01T00:00:00Z'), report('new', '2026-12-20T00:00:00Z')]);
  const { result } = renderHook(() => useAgentProblems(true));
  await waitFor(() => expect(result.current.reports?.map((row) => row.summary)).toEqual(['new', 'old']));
});

test('is absent without the permission or the route, and asks nothing without the permission', async () => {
  const none = renderHook(() => useAgentProblems(false));
  expect(none.result.current.absent).toBe(true);
  expect(mocks.apiFetch).not.toHaveBeenCalled();
  answer({}, 404);
  const missing = renderHook(() => useAgentProblems(true));
  await waitFor(() => expect(missing.result.current.absent).toBe(true));
});

test('names the assistant and says when there is none', () => {
  const { rerender } = render(<AgentProblemsList reports={[report('The price table is empty', '2026-12-20T00:00:00Z')]} problem={null} agentName={() => 'Support'} />);
  expect(screen.getByText('Support')).toBeTruthy();
  expect(screen.getByText('The price table is empty')).toBeTruthy();
  rerender(<AgentProblemsList reports={[]} problem={null} agentName={() => 'Support'} />);
  expect(screen.getByText('No assistant has reported a problem.')).toBeTruthy();
});

test('shows a failure', () => {
  render(<AgentProblemsList reports={null} problem="down" agentName={() => ''} />);
  expect(screen.getByText('down')).toBeTruthy();
});
