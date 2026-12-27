import React from 'react';
import { beforeEach, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { RunTraceView } from '../../../../dist/features/trace/RunTraceView.js';
import { createEmptyTrace, groupTraceSteps, reduceTraceEvent } from '../../../../dist/features/trace/traceProjection.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import type { RunTrace } from '../../../../dist/types/trace.js';

const mockState = vi.hoisted(() => ({
  trace: null as unknown,
  status: 'idle' as string,
  error: null as string | null,
  reconnect: vi.fn(),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ accessToken: 'test-token' }),
}));

vi.mock('../../../../dist/hooks/useRunTrace.js', () => ({
  useRunTrace: () => ({
    trace: mockState.trace,
    status: mockState.status,
    error: mockState.error,
    isTerminal: false,
    reconnect: mockState.reconnect,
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

beforeEach(() => {
  mockState.trace = createEmptyTrace('run-1');
  mockState.status = 'idle';
  mockState.error = null;
  vi.clearAllMocks();
});

test('shows a loading state while connecting with no steps yet', async () => {
  mockState.status = 'connecting';
  render(<RunTraceView runId="run-1" />);
  // The loader waits 150 ms before it shows, so a fast connection never flashes it.
  expect(await screen.findByText(/loading run trace/i)).toBeInTheDocument();
});

test('shows an empty state once settled with no events', () => {
  mockState.status = 'done';
  render(<RunTraceView runId="run-1" />);
  expect(screen.getByText(/no events recorded/i)).toBeInTheDocument();
});

test('shows a neutral finished state when the terminal event was not persisted', () => {
  mockState.trace = { ...createEmptyTrace('run-1'), state: 'finished' };
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);

  expect(screen.getByText('Finished')).toBeInTheDocument();
});

test('shows an error state with a retry action', () => {
  mockState.status = 'error';
  mockState.error = 'Could not load the run trace.';
  render(<RunTraceView runId="run-1" />);
  expect(screen.getByText('Could not load the run trace.')).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: /retry/i }));
  expect(mockState.reconnect).toHaveBeenCalled();
});

test('renders informative timeline rows for every AgentRunEventType', () => {
  let trace = createEmptyTrace('run-1');
  Object.values(AgentRunEventType).forEach((type, index) => {
    trace = withEvent(trace, { type, sequence: index + 1 });
  });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  expect(screen.getAllByTestId('trace-step').length
    + screen.queryAllByTestId('trace-step-group').length
    + screen.queryAllByTestId('trace-tool-call-group').length)
    .toBe(groupTraceSteps(trace.steps).length);
});

test('does not emit classes from the retired legacy trace stylesheet', () => {
  const { container, rerender } = render(<RunTraceView runId="run-1" />);
  const assertNoRetiredClasses = () => {
    const retiredClasses = Array.from(container.querySelectorAll<HTMLElement>('[class]'))
      .flatMap((element) => Array.from(element.classList))
      .filter((className) => /^(?:run-trace-view|trace-step)(?:$|[-_])/.test(className));
    expect(retiredClasses).toEqual([]);
  };

  // Loading, empty, and error states all use the shared Ant Design shell.
  mockState.status = 'connecting';
  rerender(<RunTraceView runId="run-1" />);
  assertNoRetiredClasses();

  mockState.status = 'error';
  mockState.error = 'Could not load the run trace.';
  rerender(<RunTraceView runId="run-1" />);
  assertNoRetiredClasses();

  mockState.trace = createEmptyTrace('run-1');
  mockState.status = 'done';
  rerender(<RunTraceView runId="run-1" />);
  assertNoRetiredClasses();

  // Render every event outcome plus a nested delegation and expandable tool detail.
  let trace = createEmptyTrace('run-1');
  Object.values(AgentRunEventType).forEach((type, index) => {
    const data = type === AgentRunEventType.DelegationStarted
      ? { childRunId: 'child-run-1', targetAgentName: 'Worker' }
      : type === AgentRunEventType.ToolCallCompleted
        ? { toolCallId: 'call-1', toolName: 'search', isError: false, result: { hits: 3 } }
        : undefined;
    trace = withEvent(trace, { type, sequence: index + 1, ...(data ? { data } : {}) });
  });
  mockState.trace = trace;
  rerender(<RunTraceView runId="run-1" />);
  expect(screen.getByTestId('trace-delegation-section')).toBeInTheDocument();
  assertNoRetiredClasses();

  const toolStep = screen.getAllByTestId('trace-step')
    .find((element) => element.textContent?.includes('search'));
  expect(toolStep).toBeDefined();
  if (toolStep) fireEvent.click(toolStep);
  assertNoRetiredClasses();
});

test('expands a tool step and renders it via ToolCallView', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.ToolCallCompleted,
    sequence: 1,
    data: { toolCallId: 'call-1', toolName: 'search', isError: false, result: { hits: 3 } },
  });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /tool completed: search/i }));
  expect(screen.getByText('search')).toBeInTheDocument();
  expect(screen.getByText('Completed')).toBeInTheDocument();
});

test('groups tool arguments and results into one trace row', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.ToolCallStarted,
    sequence: 1,
    data: { toolCallId: 'call-1', toolName: 'search', arguments: { query: 'Ada' } },
  });
  trace = withEvent(trace, {
    type: AgentRunEventType.ToolCallCompleted,
    sequence: 2,
    data: { toolCallId: 'call-1', toolName: 'search', isError: false, result: '3 results' },
  });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  const toolCall = screen.getByTestId('trace-tool-call-group');
  expect(screen.getAllByTestId('trace-tool-call-group')).toHaveLength(1);
  fireEvent.click(screen.getByRole('button', { name: /expand tool completed: search/i }));

  expect(toolCall).toHaveTextContent(/"query"\s*:\s*"Ada"/);
  expect(toolCall).toHaveTextContent('3 results');
});

test.each([
  [true, 'Approve'],
  [false, 'Deny'],
])('offers %s approval control in the trace and dispatches the decision', async (approved, buttonLabel) => {
  mockState.trace = withEvent(createEmptyTrace('run-approval'), {
    type: AgentRunEventType.ApprovalRequested,
    sequence: 1,
    runId: 'run-approval',
    data: { toolCallId: 'call-approval', toolName: 'publish_draft', arguments: { title: 'Draft' } },
  });
  mockState.status = 'streaming';
  const onDecideApproval = vi.fn().mockResolvedValue(undefined);

  render(<RunTraceView runId="run-approval" onDecideApproval={onDecideApproval} />);

  expect(screen.getAllByText('Awaiting approval').length).toBeGreaterThan(0);
  fireEvent.click(screen.getByRole('button', { name: /expand approval requested: publish_draft/i }));
  fireEvent.click(screen.getByRole('button', { name: buttonLabel }));
  // Deny asks why before anything is sent; the reason goes with the decision.
  const reason = 'Not the right draft.';
  if (!approved) {
    fireEvent.change(screen.getByRole('textbox'), { target: { value: reason } });
    fireEvent.click(screen.getByRole('button', { name: buttonLabel }));
  }
  const sent = approved ? ['run-approval', 'call-approval', true] : ['run-approval', 'call-approval', false, reason];
  await waitFor(() => expect(onDecideApproval).toHaveBeenCalledWith(...sent));
});

test('shows the arguments for a tool call that is denied before execution', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.ToolAuthorizationDenied,
    sequence: 1,
    detail: 'tool_not_visible',
    data: {
      toolCallId: 'call-1', toolName: 'marketing_draft_site_article',
      arguments: { theme: 'Stanley launch' }, reason: 'tool_not_visible', isError: true,
    },
  });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /expand tool authorization denied: marketing_draft_site_article/i }));
  const traceStep = screen.getByTestId('trace-step');

  expect(traceStep).toHaveTextContent(/"theme"\s*:\s*"Stanley launch"/);
  expect(traceStep).toHaveTextContent('tool_not_visible');
});

test('expands a SkillActivated step and lists the tools it granted', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.SkillActivated,
    sequence: 1,
    data: { skillKey: 'finance.reconcile', grantedToolNames: ['search_invoices', 'read_bank_statement'] },
  });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /skill activated: finance\.reconcile/i }));
  expect(screen.getByText('finance.reconcile')).toBeInTheDocument();
  expect(screen.getByText('search_invoices')).toBeInTheDocument();
  expect(screen.getByText('read_bank_statement')).toBeInTheDocument();
});

test('nests a delegation inline as its own section instead of navigating away', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.DelegationStarted,
    sequence: 1,
    runId: 'run-1',
    data: { childRunId: 'child-run-1', targetAgentName: 'Researcher' },
  });
  mockState.trace = trace;
  mockState.status = 'done';

  const onOpenRun = vi.fn();
  render(<RunTraceView runId="run-1" onOpenRun={onOpenRun} />);

  // The parent's own DelegationStarted step still renders as an ordinary row...
  expect(screen.getByRole('button', { name: /delegation started/i })).toBeInTheDocument();
  // ...and the delegated agent gets its own nested section, collapsed until asked for
  // (no navigate-away link on the step itself anymore).
  expect(screen.getByTestId('trace-delegation-section')).toBeInTheDocument();
  expect(screen.queryByText(/no events recorded for this delegation yet/i)).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: /expand delegation to/i }));
  expect(screen.getByText(/no events recorded for this delegation yet/i)).toBeInTheDocument();

  fireEvent.click(screen.getByRole('button', { name: /open standalone trace/i }));
  expect(onOpenRun).toHaveBeenCalledWith('child-run-1');
});

test('offers root/parent run navigation for a delegated run', () => {
  let trace = createEmptyTrace('run-2');
  trace = { ...trace, rootRunId: 'root-1', parentRunId: 'parent-1' };
  mockState.trace = trace;
  mockState.status = 'done';

  const onOpenRun = vi.fn();
  render(<RunTraceView runId="run-2" onOpenRun={onOpenRun} />);
  fireEvent.click(screen.getByRole('button', { name: /open root run/i }));
  expect(onOpenRun).toHaveBeenCalledWith('root-1');
  fireEvent.click(screen.getByRole('button', { name: /open parent run/i }));
  expect(onOpenRun).toHaveBeenCalledWith('parent-1');
});

test('FE-1.5: copy trace as JSON writes a deterministic payload with no secrets', async () => {
  const writeText = vi.fn().mockResolvedValue(undefined);
  Object.assign(navigator, { clipboard: { writeText } });

  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.ToolCallCompleted,
    sequence: 1,
    data: { toolCallId: 'call-1', toolName: 'search', isError: false, result: { hits: 3 } },
  });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /copy trace as json/i }));

  expect(writeText).toHaveBeenCalledTimes(1);
  const payload = writeText.mock.calls[0][0] as string;
  expect(JSON.parse(payload)).toEqual(trace);
  expect(payload).not.toMatch(/accessToken|password|secret|bearer/i);
  expect(await screen.findByText('Copied!')).toBeInTheDocument();
});

test('the Run history breadcrumb returns to run history', () => {
  mockState.status = 'done';
  const onBack = vi.fn();
  render(<RunTraceView runId="run-1" onBack={onBack} />);
  expect(screen.queryByRole('button', { name: /^back$/i })).not.toBeInTheDocument();
  const nav = screen.getByRole('navigation', { name: 'Breadcrumb' });
  fireEvent.click(within(nav).getByRole('link', { name: 'Run history' }));
  expect(onBack).toHaveBeenCalled();
  expect(nav.querySelector('[aria-current="page"]')).toHaveTextContent('Run trace');
});

test('uses the shared page header with one level-one heading and only secondary actions', () => {
  mockState.status = 'done';
  const { container } = render(<RunTraceView runId="run-1" />);
  expect(screen.getAllByRole('heading', { level: 1 })).toHaveLength(1);
  expect(screen.getByRole('heading', { level: 1, name: 'Run trace' })).toBeInTheDocument();
  const header = container.querySelector('.lari-page-header') as HTMLElement;
  expect(header).not.toBeNull();
  expect(within(header).getByText('run-1')).toBeInTheDocument();
  // Copy is a secondary action: no primary-styled button competes in the header.
  expect(within(header).getByRole('button', { name: /copy trace as json/i })).toBeInTheDocument();
  expect(header.querySelector('.ant-btn-primary')).toBeNull();
});

function completedRunWithDeltas(deltaCount: number) {
  let trace = createEmptyTrace('run-1');
  let sequence = 1;
  trace = withEvent(trace, { type: AgentRunEventType.RunStarted, sequence: sequence++ });
  for (let i = 0; i < deltaCount; i += 1) {
    trace = withEvent(trace, {
      type: AgentRunEventType.OutputDeltaProduced,
      sequence: sequence++,
      message: `chunk ${i}`,
      data: { delta: `chunk ${i}` },
    });
  }
  return withEvent(trace, { type: AgentRunEventType.RunCompleted, sequence: sequence++ });
}

test('collapses streaming deltas into joined text and keeps the complete stream reachable', () => {
  mockState.trace = completedRunWithDeltas(16);
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);

  expect(screen.getAllByTestId('trace-step')).toHaveLength(2);
  const group = screen.getByTestId('trace-step-group');
  expect(group).toHaveTextContent('Output produced');
  expect(group).toHaveTextContent('x16');

  fireEvent.click(screen.getByRole('button', { name: 'Expand Output produced (16)' }));
  expect(screen.getAllByTestId('trace-step')).toHaveLength(2);
  expect(screen.getByTestId('trace-stream-content')).toBeInTheDocument();
});

test('renders interleaved reasoning deltas as one reasoning text block', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.ReasoningDeltaProduced, sequence: 1, message: 'Ada ' });
  trace = withEvent(trace, { type: AgentRunEventType.OutputDeltaProduced, sequence: 2, message: 'Resposta.' });
  trace = withEvent(trace, { type: AgentRunEventType.ReasoningDeltaProduced, sequence: 3, message: 'e o produto.' });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: 'Expand Reasoning (3)' }));

  const blocks = screen.getAllByTestId('trace-stream-content');
  expect(blocks).toHaveLength(2);
  expect(blocks[0]).toHaveTextContent('Ada e o produto.');
  expect(blocks[1]).toHaveTextContent('Resposta.');
});

test('shows structured artifact metadata in the trace details', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.ArtifactProduced,
    sequence: 1,
    data: { assetId: 'asset-1', title: 'Ada product image', contentType: 'image/png' },
  });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /expand artifact produced/i }));

  expect(screen.getByTestId('trace-event-data')).toHaveTextContent('asset-1');
  expect(screen.getByTestId('trace-event-data')).toHaveTextContent('image/png');
});

test('lists the files a CLI run kept with a download button and the files it did not keep with the reason', async () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.ArtifactProduced,
    sequence: 1,
    data: {
      files: [{ fileId: 'f1', name: 'report.md', workspacePath: 'artifacts/report.md', bytes: 8, sha256: 'AB' }],
      skipped: [{ name: 'page.html', reason: 'extension not allowed' }],
    },
  });
  mockState.trace = trace;
  mockState.status = 'done';
  const fetchMock = vi.fn().mockResolvedValue({ ok: true, blob: async () => new Blob(['# Report']) });
  vi.stubGlobal('fetch', fetchMock);
  URL.createObjectURL = vi.fn(() => 'blob:test');
  URL.revokeObjectURL = vi.fn();

  render(<RunTraceView runId="run-1" />);
  fireEvent.click(screen.getByRole('button', { name: /expand artifact produced/i }));

  expect(screen.getByLabelText('Files not kept')).toHaveTextContent('page.html');
  expect(screen.getByLabelText('Files not kept')).toHaveTextContent('extension not allowed');
  fireEvent.click(screen.getByRole('button', { name: 'Download report.md' }));
  await waitFor(() => expect(fetchMock).toHaveBeenCalled());
  expect(String(fetchMock.mock.calls[0][0])).toContain('/api/lari/runs/run-1/artifacts/f1');
  expect(fetchMock.mock.calls[0][1].headers.Authorization).toBe('Bearer test-token');
  vi.unstubAllGlobals();
});

test('shows the run state and event count in the header and no error banner for a completed run', () => {
  mockState.trace = completedRunWithDeltas(3);
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);

  expect(screen.getByText('Completed')).toBeInTheDocument();
  expect(screen.getByText('5 events')).toBeInTheDocument();
  expect(screen.queryByRole('alert')).not.toBeInTheDocument();
});

test('names the tool in tool rows and never prints a placeholder name', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.ToolCallRequested, sequence: 1, data: { toolName: 'search' } });
  trace = withEvent(trace, { type: AgentRunEventType.ToolCallRequested, sequence: 2 });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);

  expect(screen.getByText('Tool requested: search')).toBeInTheDocument();
  expect(screen.queryByText(/^Tool requested$/)).not.toBeInTheDocument();
  expect(screen.queryByText('Tool requested: tool')).not.toBeInTheDocument();
});

test('the start of a run shows the message the user sent', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.RunStarted,
    sequence: 1,
    message: "Run started for agent 'docs-qa'.",
    data: { input: 'How do I enable entity extraction?', inputCharacters: 34, inputTruncated: false },
  });
  const step = trace.steps[0];
  expect(step.detail).toBe('User message: How do I enable entity extraction?');
});

test('a clipped message is marked as clipped', () => {
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, {
    type: AgentRunEventType.RunStarted,
    sequence: 1,
    data: { input: 'Long text', inputCharacters: 9000, inputTruncated: true },
  });
  expect(trace.steps[0].detail).toBe('User message (clipped): Long text');
});

test('renders hook runs as compact rows with their outcome, trigger, duration and safe error', () => {
  const data = {
    hookName: 'notify', scope: 'agent', triggerEventType: 'RunCompleted', actionType: 'ExecuteTool', target: 'send_slack', durationMs: 42,
  };
  let trace = createEmptyTrace('run-1');
  trace = withEvent(trace, { type: AgentRunEventType.HookStarted, sequence: 1, data });
  trace = withEvent(trace, { type: AgentRunEventType.HookCompleted, sequence: 2, data: { ...data, outcome: 'completed' } });
  trace = withEvent(trace, { type: AgentRunEventType.HookFailed, sequence: 3, data: { ...data, hookName: 'cleanup', outcome: 'failed', error: 'Tool refused' } });
  mockState.trace = trace;
  mockState.status = 'done';

  render(<RunTraceView runId="run-1" />);

  const rows = screen.getAllByTestId('trace-step');
  expect(rows).toHaveLength(3);
  expect(rows.map((row) => row.getAttribute('data-hook-outcome'))).toEqual(['started', 'completed', 'failed']);
  expect(within(rows[2]).getByText('Hook failed: cleanup')).toBeInTheDocument();
  expect(within(rows[2]).getByText(/ExecuteTool send_slack · on RunCompleted · 42 ms · Tool refused/)).toBeInTheDocument();
  // Compact rows have no expand control.
  expect(screen.queryByRole('button', { name: /expand hook/i })).toBeNull();
});
