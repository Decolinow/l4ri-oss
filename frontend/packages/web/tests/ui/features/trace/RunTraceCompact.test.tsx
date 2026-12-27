import React from 'react';
import { beforeEach, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { RunTraceView } from '../../../../dist/features/trace/RunTraceView.js';
import {
  createEmptyTrace,
  friendlyToolName,
  reduceTraceEvent,
  summarizeTrace,
  summarizeTraceUsage,
} from '../../../../dist/features/trace/traceProjection.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import type { RunTrace } from '../../../../dist/types/trace.js';

const mockState = vi.hoisted(() => ({ trace: null as unknown, status: 'done' as string }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({ useAuth: () => ({ accessToken: 'test-token' }) }));
vi.mock('../../../../dist/hooks/useRunTrace.js', () => ({
  useRunTrace: () => ({ trace: mockState.trace, status: mockState.status, error: null, isTerminal: false, reconnect: vi.fn() }),
}));

const GUID = '3f2a9c1d-7e0b-4a55-9c3e-5d1f0a7b8c90';

function withEvent(trace: RunTrace, overrides: Record<string, unknown>) {
  return reduceTraceEvent(trace, {
    message: '',
    timestamp: '2026-01-01T10:00:00Z',
    sequence: 1,
    runId: 'run-1',
    tenantId: 'default',
    ...overrides,
  } as never);
}

beforeEach(() => {
  mockState.trace = createEmptyTrace('run-1');
  mockState.status = 'done';
});

test('friendlyToolName keeps a real name and shortens an id', () => {
  expect(friendlyToolName('web.fetch')).toBe('web.fetch');
  expect(friendlyToolName(GUID)).toBe('Tool 3f2a9c1d');
});

test('summarizeTrace reads duration, cost, models and tool calls from the events', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.RunStarted, sequence: 1, timestamp: '2026-01-01T10:00:00Z' });
  trace = withEvent(trace, { type: AgentRunEventType.ModelRequestStarted, sequence: 2, timestamp: '2026-01-01T10:00:01Z', data: { model: 'gpt-x' } });
  trace = withEvent(trace, { type: AgentRunEventType.ToolCallStarted, sequence: 3, timestamp: '2026-01-01T10:00:02Z', data: { toolName: 'search', toolCallId: 'c1' } });
  trace = withEvent(trace, { type: AgentRunEventType.ToolCallCompleted, sequence: 4, timestamp: '2026-01-01T10:00:03Z', data: { toolName: 'search', toolCallId: 'c1' } });
  trace = withEvent(trace, { type: AgentRunEventType.UsageRecorded, sequence: 5, timestamp: '2026-01-01T10:00:05Z', data: { estimatedCost: 0.25, currency: 'USD' } });

  const summary = summarizeTrace(trace.steps, 'run-1');
  expect(summary.durationMs).toBe(5000);
  expect(summary.models).toEqual(['gpt-x']);
  expect(summary.toolCalls).toBe(1);
  expect(summary.costs).toEqual([{ currency: 'USD', amount: 0.25 }]);
});

test('shows the summary strip, one date and a time on each event', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.RunStarted, sequence: 1, timestamp: '2026-01-01T10:00:00Z' });
  trace = withEvent(trace, { type: AgentRunEventType.UsageRecorded, sequence: 2, timestamp: '2026-01-01T10:00:09Z', data: { estimatedCost: 0.25, currency: 'USD' } });
  mockState.trace = trace;
  render(<RunTraceView runId="run-1" />);

  const strip = screen.getByTestId('trace-summary');
  expect(within(strip).getByText('Duration')).toBeInTheDocument();
  expect(within(strip).getByText('9.0 s')).toBeInTheDocument();
  expect(within(strip).getByText('Cost')).toBeInTheDocument();
  expect(within(strip).getByText('Tool calls')).toBeInTheDocument();

  // One day: one separator above the trace, and the rows carry only a time.
  expect(screen.getAllByRole('separator')).toHaveLength(1);
  const rows = screen.getAllByTestId('trace-step');
  for (const row of rows) expect(row.querySelector('time')).not.toBeNull();
});

test('the Run started icon is not a spinner', () => {
  mockState.trace = withEvent(createEmptyTrace('run-1'), { type: AgentRunEventType.RunStarted, sequence: 1 });
  const { container } = render(<RunTraceView runId="run-1" />);
  expect(container.querySelector('.anticon-spin')).toBeNull();
  expect(screen.getByTestId('trace-step').querySelector('.trace-event__icon .anticon-play-circle')).not.toBeNull();
});

test('a failed hook is danger and a completed one is not', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.HookFailed, sequence: 1, data: { hookName: 'audit', error: 'timed out' } });
  trace = withEvent(trace, { type: AgentRunEventType.HookCompleted, sequence: 2, data: { hookName: 'audit' } });
  mockState.trace = trace;
  render(<RunTraceView runId="run-1" />);

  const failed = document.querySelector('[data-hook-outcome="failed"]') as HTMLElement;
  const completed = document.querySelector('[data-hook-outcome="completed"]') as HTMLElement;
  expect(failed).toHaveClass('trace-event--danger');
  expect(completed).not.toHaveClass('trace-event--danger');
});

test('a tool known only by its id gets a friendly title and the id in a copy chip', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.ToolCallRequested, sequence: 1, data: { toolName: GUID, toolCallId: 'c1' } });
  mockState.trace = trace;
  render(<RunTraceView runId="run-1" />);

  expect(screen.getByText('Tool requested: Tool 3f2a9c1d')).toBeInTheDocument();
  expect(document.body.textContent).not.toContain(GUID);
  fireEvent.click(screen.getByRole('button', { name: /expand tool requested/i }));
  expect(screen.getAllByText(GUID).length).toBeGreaterThan(0);
  expect(screen.getAllByRole('button', { name: /copy/i }).length).toBeGreaterThan(0);
});

const usageEvent = (sequence: number, data: Record<string, unknown>) => ({
  type: AgentRunEventType.UsageRecorded,
  sequence,
  timestamp: '2026-01-01T10:00:05Z',
  data,
});

test('summarizeTraceUsage adds the usage events and keeps the cache-read weights', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, usageEvent(1, {
    tokens: { inputTokens: 50, outputTokens: 40, cacheReadTokens: 1000, cacheWriteTokens: 20, reasoningTokens: 5 },
    estimatedCost: 0.25, currency: 'USD', cacheReadWeight: 0.1, budgetTokens: 210,
  }));
  trace = withEvent(trace, usageEvent(2, { tokens: { inputTokens: 10, outputTokens: 5 }, budgetTokens: 15 }));

  const usage = summarizeTraceUsage(trace.steps, 'run-1');
  expect(usage).toMatchObject({
    calls: 2, inputTokens: 60, outputTokens: 45, cacheReadTokens: 1000, cacheWriteTokens: 20, reasoningTokens: 5,
    budgetTokens: 225, cacheReadWeights: [0.1], costs: [{ currency: 'USD', amount: 0.25 }], unpricedCalls: 1,
  });
  expect(summarizeTraceUsage(createEmptyTrace('run-1').steps, 'run-1')).toBeNull();
});

test('shows the usage panel with the tokens, the cache read weight and the cost', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, usageEvent(1, {
    tokens: { inputTokens: 50, outputTokens: 40, cacheReadTokens: 1000 },
    estimatedCost: 0.25, currency: 'USD', cacheReadWeight: 0.1, budgetTokens: 190,
  }));
  mockState.trace = trace;
  render(<RunTraceView runId="run-1" />);

  const panel = screen.getByTestId('trace-usage');
  expect(within(panel).getByText('Cache read weight')).toBeInTheDocument();
  expect(within(panel).getByText('10%')).toBeInTheDocument();
  expect(within(panel).getByText('Budget tokens')).toBeInTheDocument();
  expect(within(panel).queryByText('Estimated cost')).toBeNull();
  expect(within(screen.getByTestId('trace-summary')).getByText('US$ 0.25')).toBeInTheDocument();
});

test('shows no usage panel when no event carries tokens', () => {
  mockState.trace = withEvent(createEmptyTrace('run-1'), { type: AgentRunEventType.RunStarted, sequence: 1 });
  render(<RunTraceView runId="run-1" />);
  expect(screen.queryByTestId('trace-usage')).toBeNull();
});

test('reads the token counts of a stored history whose nested keys keep the capital letter', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, usageEvent(1, { tokens: { InputTokens: 120, OutputTokens: 30, CacheReadTokens: 400 }, estimatedCost: 0.02, currency: 'USD' }));

  const usage = summarizeTraceUsage(trace.steps, 'run-1');
  expect(usage).toMatchObject({ inputTokens: 120, outputTokens: 30, cacheReadTokens: 400, unreportedCalls: 0 });
});

test('a usage event without any token says "Not reported" and not zero', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, usageEvent(1, { tokens: { inputTokens: 0, outputTokens: 0 }, estimatedCost: 0.02, currency: 'USD' }));
  expect(summarizeTraceUsage(trace.steps, 'run-1')).toMatchObject({ calls: 1, unreportedCalls: 1 });
  mockState.trace = trace;
  render(<RunTraceView runId="run-1" />);
  expect(screen.getAllByText('Not reported').length).toBe(2);
});

test('the cost is printed once: in the summary strip, not again in the usage panel', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, usageEvent(1, { tokens: { inputTokens: 50, outputTokens: 40 }, estimatedCost: 0.25, currency: 'USD' }));
  mockState.trace = trace;
  render(<RunTraceView runId="run-1" />);
  expect(screen.getAllByText('US$ 0.25')).toHaveLength(1);
});

test('shows the final response above the timeline, once, and names the run by its agent', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.RunStarted, sequence: 1, message: "Run started for agent 'Support Bot'." });
  trace = withEvent(trace, { type: AgentRunEventType.RunCompleted, sequence: 2, data: { output: 'The refund was issued.' } });
  mockState.trace = trace;
  render(<RunTraceView runId="run-1" />);

  expect(screen.getByTestId('trace-run-name')).toHaveTextContent(/^Support Bot run/);
  expect(screen.getAllByText('The refund was issued.')).toHaveLength(1);
  const page = screen.getByTestId('trace-final-response');
  const firstStep = screen.getAllByTestId('trace-step')[0];
  expect(page.compareDocumentPosition(firstStep) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
});
