import React from 'react';
import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { RunForkButton } from '../../../../dist/features/trace/RunForkButton.js';
import { forkPoints } from '../../../../dist/features/trace/runFork.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ accessToken: 'test-token' }),
}));

const step = (sequence: number, type: AgentRunEventType, data: unknown, runId = 'run-1') =>
  ({ sequence, type, event: { runId, data } }) as any;

test('offers a step only when every requested call finished, with the tools that ran after it', () => {
  const points = forkPoints([
    step(1, AgentRunEventType.ToolCallRequested, { tools: [{ callId: 'a' }, { callId: 'b' }] }),
    step(2, AgentRunEventType.ToolCallCompleted, { toolCallId: 'a', toolName: 'read' }),
    step(3, AgentRunEventType.ToolCallCompleted, { toolCallId: 'b', toolName: 'read' }),
    step(4, AgentRunEventType.ToolCallRequested, { tools: [{ callId: 'c' }] }),
    step(5, AgentRunEventType.ToolCallCompleted, { toolCallId: 'c', toolName: 'send_email' }),
    step(6, AgentRunEventType.ToolCallCompleted, { toolCallId: 'x', toolName: 'child' }, 'run-2'),
  ], 'run-1');

  expect([...points.keys()]).toEqual([3, 5]);
  expect(points.get(3)).toEqual(['send_email']);
  expect(points.get(5)).toEqual([]);
});

test('redoes the run with the correction and opens the new one', async () => {
  const fetchMock = vi.fn().mockResolvedValue({ ok: true, status: 200, json: async () => ({ runId: 'run-9' }) });
  vi.stubGlobal('fetch', fetchMock);
  const onForked = vi.fn();
  render(<RunForkButton runId="run-1" fromSequence={3} laterTools={[]} onForked={onForked} />);

  fireEvent.click(screen.getByRole('button', { name: /redo from here/i }));
  expect(screen.getByText(/asks for your approval again/i)).toBeInTheDocument();
  fireEvent.change(screen.getByRole('textbox'), { target: { value: ' use the other date ' } });
  fireEvent.click(screen.getByRole('button', { name: /^redo$/i }));

  await waitFor(() => expect(onForked).toHaveBeenCalledWith('run-9'));
  expect(fetchMock.mock.calls[0][0]).toContain('/api/lari/runs/run-1/fork');
  expect(JSON.parse(fetchMock.mock.calls[0][1].body)).toEqual({ fromSequence: 3, message: 'use the other date' });
  vi.unstubAllGlobals();
});
