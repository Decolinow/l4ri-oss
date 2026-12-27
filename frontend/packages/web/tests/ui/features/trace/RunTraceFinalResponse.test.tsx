import React from 'react';
import { beforeEach, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { RunTraceView } from '../../../../dist/features/trace/RunTraceView.js';
import {
  assembleOutputText,
  createEmptyTrace,
  eventDataToShow,
  finalResponseOf,
  isEmptyEventData,
  reduceTraceEvent,
} from '../../../../dist/features/trace/traceProjection.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import { normalizeAgentRunEvent } from '../../../../dist/utils/normalizeRunEvent.js';
import type { RunTrace } from '../../../../dist/types/trace.js';

const mockState = vi.hoisted(() => ({
  trace: null as unknown,
  status: 'idle' as string,
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ accessToken: 'test-token' }),
}));

vi.mock('../../../../dist/hooks/useRunTrace.js', () => ({
  useRunTrace: () => ({
    trace: mockState.trace,
    status: mockState.status,
    error: null,
    isTerminal: false,
    reconnect: vi.fn(),
  }),
}));

function withEvent(trace: RunTrace, overrides: Partial<Parameters<typeof reduceTraceEvent>[1]>) {
  return reduceTraceEvent(trace, {
    message: '',
    timestamp: '2026-01-01T00:00:00Z',
    sequence: 1,
    runId: 'run-1',
    tenantId: 'default',
    ...overrides,
  } as any);
}

function completedTrace(data: unknown) {
  return withEvent(createEmptyTrace('run-1'), {
    type: AgentRunEventType.RunCompleted,
    sequence: 1,
    message: "Run completed for agent 'assistant'.",
    data,
  } as any);
}

function completedRunWithDeltas(deltaCount: number) {
  let trace = createEmptyTrace('run-1');
  let sequence = 1;
  trace = withEvent(trace, { type: AgentRunEventType.RunStarted, sequence: sequence++ });
  for (let i = 0; i < deltaCount; i += 1) {
    trace = withEvent(trace, {
      type: AgentRunEventType.OutputDeltaProduced,
      sequence: sequence++,
      message: `chunk ${i}`,
      data: `chunk ${i}`,
    } as any);
  }
  return withEvent(trace, { type: AgentRunEventType.RunCompleted, sequence: sequence++, data: null } as any);
}

beforeEach(() => {
  mockState.trace = createEmptyTrace('run-1');
  mockState.status = 'done';
  vi.clearAllMocks();
});

test('empty event data is recognised', () => {
  for (const empty of [undefined, null, {}, [], '', '  ']) expect(isEmptyEventData(empty)).toBe(true);
  for (const real of [{ a: 1 }, [0], 'text', 0, false]) expect(isEmptyEventData(real)).toBe(false);
});

test('a text delta that only repeats its message is not event data', () => {
  const step = withEvent(createEmptyTrace('run-1'), {
    type: AgentRunEventType.OutputDeltaProduced, sequence: 1, message: 'Hi.', data: 'Hi.',
  } as any).steps[0];
  expect(eventDataToShow(step)).toBeUndefined();
});

test('the projection reads the final response from the completion event', () => {
  const step = completedTrace({ output: 'Answer.', outputCharacters: 9000, outputTruncated: true }).steps[0];
  expect(finalResponseOf(step)).toEqual({ text: 'Answer.', characters: 9000, truncated: true, assembled: false });
});

test('the projection falls back to the assembled output only when the event carries none', () => {
  const trace = completedRunWithDeltas(2);
  const completed = trace.steps[trace.steps.length - 1];
  const assembled = assembleOutputText(trace.steps);
  expect(assembled).toBe('chunk 0chunk 1');
  expect(finalResponseOf(completed, assembled)).toMatchObject({ text: 'chunk 0chunk 1', assembled: true, truncated: false });
  expect(finalResponseOf(completed, '')).toBeUndefined();
  expect(finalResponseOf(trace.steps[0], assembled)).toBeUndefined();
});

test('a completed run shows its final response as markdown in place of the event data', () => {
  mockState.trace = completedTrace({ output: 'Use **entity extraction** in the settings.', outputCharacters: 41, outputTruncated: false });

  render(<RunTraceView runId="run-1" />);

  const block = screen.getByTestId('trace-final-response');
  expect(within(block).getByText('Answer')).toBeInTheDocument();
  expect(screen.getByTestId('trace-final-response-text').querySelector('strong')).toHaveTextContent('entity extraction');
  expect(screen.queryByTestId('trace-event-data')).not.toBeInTheDocument();
  expect(screen.queryByTestId('trace-final-response-clipped')).not.toBeInTheDocument();
});

test('a clipped final response says how much of it is shown', () => {
  mockState.trace = completedTrace({ output: 'a'.repeat(4000), outputCharacters: 9500, outputTruncated: true });

  render(<RunTraceView runId="run-1" />);

  expect(screen.getByTestId('trace-final-response-clipped')).toHaveTextContent('first 4,000 of 9,500 characters');
});

test('an answer the model did not finish is marked incomplete, not clipped', () => {
  mockState.trace = withEvent(createEmptyTrace('run-1'), {
    type: AgentRunEventType.RunCompleted,
    data: { output: 'Half an ans', outputCharacters: 11, outputTruncated: true },
    finishReason: 'length',
  } as any);

  render(<RunTraceView runId="run-1" />);

  expect(screen.getByTestId('trace-final-response-cut-off')).toHaveTextContent('reached its length limit');
  expect(screen.queryByTestId('trace-final-response-clipped')).not.toBeInTheDocument();
});

test('the final response can be copied', async () => {
  const writeText = vi.fn().mockResolvedValue(undefined);
  Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
  mockState.trace = completedTrace({ output: 'The answer.', outputCharacters: 11, outputTruncated: false });

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: 'Copy final response' }));

  await waitFor(() => expect(writeText).toHaveBeenCalledWith('The answer.'));
});

test.each([[null], [{}], [[]], ['  ']])('a completed run whose event data is %j shows no event data block', (data) => {
  mockState.trace = completedTrace(data);

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /expand run completed/i }));

  expect(screen.getByText('Run completed for agent assistant.')).toBeInTheDocument();
  expect(screen.queryByTestId('trace-event-data')).not.toBeInTheDocument();
  expect(screen.queryByTestId('trace-final-response')).not.toBeInTheDocument();
});

test('real event data is still shown', () => {
  mockState.trace = withEvent(createEmptyTrace('run-1'), {
    type: AgentRunEventType.RunFailed, sequence: 1, data: { reason: 'iteration_limit' },
  } as any);

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /expand run failed/i }));

  expect(screen.getByTestId('trace-event-data')).toHaveTextContent('iteration_limit');
});

test('a run completed before the event carried the response shows the text assembled from its output events', () => {
  mockState.trace = completedRunWithDeltas(3);

  render(<RunTraceView runId="run-1" />);

  expect(screen.getByTestId('trace-final-response-text')).toHaveTextContent('chunk 0chunk 1chunk 2');
  expect(screen.getByTestId('trace-final-response-assembled')).toBeInTheDocument();
});

test('a lone output delta does not repeat its text as event data', () => {
  mockState.trace = withEvent(createEmptyTrace('run-1'), {
    type: AgentRunEventType.OutputDeltaProduced, sequence: 1, message: 'Hello.', data: 'Hello.',
  } as any);

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /expand output produced/i }));

  expect(screen.queryByTestId('trace-event-data')).not.toBeInTheDocument();
});

test('the expanded output group shows the assembled output text', () => {
  mockState.trace = completedRunWithDeltas(4);

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: 'Expand Output produced (4)' }));

  expect(screen.getByTestId('trace-stream-content')).toHaveTextContent('chunk 0chunk 1chunk 2chunk 3');
});

test('stored history that writes the data keys with a capital first letter reads like the live stream', () => {
  const stored = normalizeAgentRunEvent({
    type: 'RunCompleted', message: '', timestamp: '2026-01-01T00:00:00Z', sequence: 1, runId: 'run-1',
    data: { Output: 'Stored answer.', OutputCharacters: 14, OutputTruncated: false },
  })!;
  expect(stored.data).toEqual({ output: 'Stored answer.', outputCharacters: 14, outputTruncated: false });
  const live = normalizeAgentRunEvent({ type: 'RunCompleted', sequence: 1, data: { output: 'x', toolName: 'a' } })!;
  expect(live.data).toEqual({ output: 'x', toolName: 'a' });
  expect(normalizeAgentRunEvent({ type: 'OutputDeltaProduced', sequence: 1, data: 'text' })!.data).toBe('text');
  expect(normalizeAgentRunEvent({ type: 'RunCompleted', sequence: 1, data: null })!.data).toBeNull();
});
