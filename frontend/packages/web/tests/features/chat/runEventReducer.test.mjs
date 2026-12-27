import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { isDeepStrictEqual } from 'node:util';
import { messageContainsRunEvent, reduceRunEvent } from '../../../dist/features/chat/runEventReducer.js';
import { AgentRunEventType } from '../../../dist/types/chat.js';

const matcherType = Symbol('matcher-type');
const objectContaining = (sample) => ({ [matcherType]: 'object-containing', sample });
const arrayContaining = (sample) => ({ [matcherType]: 'array-containing', sample });

// Minimal Node-assert adapter for the five matchers used by the original CRA suite.
function matchesObject(actual, expected, partial) {
  if (actual === null || typeof actual !== 'object' || Array.isArray(actual)) return false;
  const expectedKeys = Object.keys(expected).filter((key) => expected[key] !== undefined);
  const actualKeys = Object.keys(actual).filter((key) => actual[key] !== undefined);
  if (!partial && (actualKeys.length !== expectedKeys.length
    || actualKeys.some((key) => !expectedKeys.includes(key)))) return false;
  return expectedKeys.every((key) => matches(actual[key], expected[key]));
}

function matches(actual, expected) {
  if (expected?.[matcherType] === 'object-containing') {
    return matchesObject(actual, expected.sample, true);
  }
  if (expected?.[matcherType] === 'array-containing') {
    return Array.isArray(actual)
      && expected.sample.every((item) => actual.some((candidate) => matches(candidate, item)));
  }
  if (Array.isArray(expected)) {
    return Array.isArray(actual)
      && actual.length === expected.length
      && expected.every((item, index) => matches(actual[index], item));
  }
  if (expected !== null && typeof expected === 'object') {
    return matchesObject(actual, expected, false);
  }
  return isDeepStrictEqual(actual, expected);
}

function expect(actual) {
  return {
    toBe(expected) {
      assert.strictEqual(actual, expected);
    },
    toEqual(expected) {
      assert.ok(matches(actual, expected), 'actual value did not match expected value');
    },
    toMatchObject(expected) {
      assert.ok(matchesObject(actual, expected, true), 'actual object did not contain the expected properties');
    },
    toHaveLength(expected) {
      assert.strictEqual(actual?.length, expected);
    },
    toBeDefined() {
      assert.notStrictEqual(actual, undefined);
    },
  };
}

expect.objectContaining = objectContaining;
expect.arrayContaining = arrayContaining;

function baseMessage(overrides = {}) {
  return {
    id: 'assistant-1',
    role: 'assistant',
    content: '',
    toolCalls: [],
    timeline: [],
    ...overrides,
  };
}

function baseEvent(overrides = {}) {
  return {
    type: AgentRunEventType.OutputDeltaProduced,
    message: '',
    timestamp: '2026-01-01T00:00:00Z',
    sequence: 1,
    runId: 'run-1',
    tenantId: 'default',
    ...overrides,
  };
}

describe('reduceRunEvent', () => {
  it('matches native child events to the root assistant message', () => {
    const message = baseMessage({ runId: 'root-1' });
    expect(messageContainsRunEvent(message, baseEvent({
      runId: 'child-1',
      rootRunId: 'root-1',
    }))).toBe(true);
    expect(messageContainsRunEvent(message, baseEvent({ runId: 'other-run' }))).toBe(false);
  });

  it('nests a native child output under its existing delegation card', () => {
    const started = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        runId: 'root-1',
        rootRunId: 'root-1',
        sequence: 1,
        data: { toolCallId: 'delegate-1', childRunId: 'child-1', targetAgentName: 'Researcher' },
      })
    );
    const next = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        runId: 'child-1',
        rootRunId: 'root-1',
        agentName: 'Researcher',
        sequence: 2,
        data: 'Child answer.',
      })
    );

    expect(next.timeline?.find((item) => item.kind === 'delegation')).toMatchObject({
      runId: 'child-1',
      content: 'Child answer.',
    });
  });
  it('assigns the runId from every event', () => {
    const next = reduceRunEvent(baseMessage(), baseEvent({ runId: 'run-42' }));
    expect(next.runId).toBe('run-42');
  });

  it('appends streamed content and sets createdAt on first delta', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: 'Hello',
        sequence: 1,
        timestamp: '2026-01-01T00:00:01Z',
      })
    );
    expect(next.content).toBe('Hello');
    expect(next.createdAt).toBe('2026-01-01T00:00:01Z');
  });

  it('does not overwrite an existing createdAt on later deltas', () => {
    const message = baseMessage({ createdAt: '2026-01-01T00:00:01Z' });
    const next = reduceRunEvent(
      message,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: ' world',
        sequence: 2,
        timestamp: '2026-01-01T00:00:02Z',
      })
    );
    expect(next.createdAt).toBe('2026-01-01T00:00:01Z');
  });

  it('streams reasoning deltas into a separate thinking timeline item, not into content', () => {
    const first = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ReasoningDeltaProduced,
        data: 'Weighing the ',
        sequence: 1,
        timestamp: '2026-01-01T00:00:01Z',
      })
    );
    const next = reduceRunEvent(
      first,
      baseEvent({
        type: AgentRunEventType.ReasoningDeltaProduced,
        data: 'options.',
        sequence: 2,
      })
    );

    expect(next.content).toBe('');
    expect(next.timeline).toEqual([
      expect.objectContaining({ kind: 'thinking', content: 'Weighing the options.' }),
    ]);
    expect(next.createdAt).toBe('2026-01-01T00:00:01Z');
  });

  it('keeps reasoning and answer text in separate timeline items and excludes reasoning from content', () => {
    const reasoning = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ReasoningDeltaProduced,
        data: 'Thinking...',
        sequence: 1,
      })
    );
    const next = reduceRunEvent(
      reasoning,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: 'The answer.',
        sequence: 2,
      })
    );

    expect(next.content).toBe('The answer.');
    expect(next.timeline).toEqual([
      expect.objectContaining({ kind: 'thinking', content: 'Thinking...' }),
      expect.objectContaining({ kind: 'content', content: 'The answer.' }),
    ]);
  });

  it('does not create a second response card when a delta is replayed after another event', () => {
    const first = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: 'The complete answer.',
        sequence: 1,
      })
    );
    const afterInterveningEvent = reduceRunEvent(
      first,
      baseEvent({
        type: AgentRunEventType.ReasoningDeltaProduced,
        data: 'A replayed reasoning update.',
        sequence: 2,
      })
    );
    const next = reduceRunEvent(
      afterInterveningEvent,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: 'The complete answer.',
        sequence: 1,
      })
    );

    expect(next.content).toBe('The complete answer.');
    expect(next.timeline?.filter((item) => item.kind === 'content')).toHaveLength(1);
  });

  it('does not drop short deltas that repeat text found earlier in the answer', () => {
    const first = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: 'metadata',
        sequence: 1,
      })
    );
    const next = reduceRunEvent(
      first,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: ' data',
        sequence: 2,
      })
    );

    expect(next.content).toBe('metadata data');
  });

  it('reassembles output by sequence when deltas arrive out of order', () => {
    const later = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: 'world',
        sequence: 3,
      })
    );
    const earlier = reduceRunEvent(
      later,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        data: 'Hello ',
        sequence: 2,
      })
    );

    expect(earlier.content).toBe('Hello world');
    expect(earlier.timeline?.filter((item) => item.kind === 'content').map((item) => item.sequence))
      .toEqual([2, 3]);
  });

  it('does not append a duplicate child delta with the same sequence to a delegation card', () => {
    const started = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        sequence: 1,
        runId: 'root-1',
        data: { toolCallId: 'delegate-1', childRunId: 'child-1', targetAgentName: 'Finance Assistant' },
      })
    );
    const first = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        sequence: 2,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: 'First answer. ',
      })
    );
    const second = reduceRunEvent(
      first,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        sequence: 3,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: 'Second answer.',
      })
    );
    const next = reduceRunEvent(
      second,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        sequence: 2,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: 'First answer. ',
      })
    );

    expect(next.timeline?.find((item) => item.kind === 'delegation')?.content)
      .toBe('First answer. Second answer.');
  });

  it('adds a new tool call as executing on ToolCallStarted', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        data: { toolCallId: 'call-1', toolName: 'search', arguments: { q: 'lari' } },
      })
    );
    expect(next.toolCalls).toEqual([
      expect.objectContaining({ id: 'call-1', toolName: 'search', status: 'executing' }),
    ]);
    expect(next.timeline).toEqual([
      expect.objectContaining({ kind: 'tool', toolCallId: 'call-1' }),
    ]);
  });

  it('marks a tool call completed and preserves its name/arguments on ToolCallCompleted', () => {
    const started = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        data: { toolCallId: 'call-1', toolName: 'search', arguments: { q: 'lari' } },
      })
    );
    const completed = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.ToolCallCompleted,
        sequence: 3,
        data: { toolCallId: 'call-1', isError: false, result: { hits: 3 } },
      })
    );
    expect(completed.toolCalls?.[0]).toMatchObject({
      id: 'call-1',
      toolName: 'search',
      status: 'completed',
      result: JSON.stringify({ hits: 3 }, null, 2),
    });
  });

  it('shows a background tool call as requested with its action id instead of the raw reply', () => {
    const completed = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolCallCompleted,
        sequence: 3,
        data: {
          toolCallId: 'call-bg',
          toolName: 'send_email',
          isError: false,
          result: '{"actionId":"bga_AAAAAAAAAAAAAAAAAAAAAA","status":"PendingApproval"}',
          backgroundActionId: 'bga_AAAAAAAAAAAAAAAAAAAAAA',
          backgroundStatus: 'PendingApproval',
        },
      })
    );
    expect(completed.toolCalls?.[0]).toMatchObject({
      id: 'call-bg',
      status: 'completed',
      result: 'Requested as background action bga_AAAAAAAAAAAAAAAAAAAAAA (PendingApproval)',
    });
  });

  it('marks a tool call failed when ToolCallCompleted reports an error', () => {
    const started = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        data: { toolCallId: 'call-1', toolName: 'search', arguments: {} },
      })
    );
    const completed = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.ToolCallCompleted,
        sequence: 3,
        data: { toolCallId: 'call-1', isError: true, result: 'boom' },
      })
    );
    expect(completed.toolCalls?.[0].status).toBe('failed');
  });

  it('carries the label the runtime rendered, and none for a call that failed validation (no half-filled template)', () => {
    // A call that fails schema validation has no ToolCallStarted: the completion carries the template and the raw arguments.
    const failed = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolCallCompleted,
        sequence: 3,
        data: {
          toolCallId: 'call-1',
          toolName: 'search',
          annotation: 'Searching the knowledge base for ${query}',
          annotationText: null,
          arguments: {},
          isError: true,
        },
      })
    );
    expect(failed.toolCalls?.[0]).toMatchObject({
      status: 'failed',
      annotation: 'Searching the knowledge base for ${query}',
      arguments: '{}',
    });
    expect(failed.toolCalls?.[0].annotationText === undefined).toBe(true);

    const started = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        data: {
          toolCallId: 'call-2',
          toolName: 'search',
          annotation: 'Searching the knowledge base for ${query}',
          annotationText: 'Searching the knowledge base for budgets',
          arguments: { query: 'budgets' },
        },
      })
    );
    const completed = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.ToolCallCompleted,
        sequence: 3,
        data: { toolCallId: 'call-2', isError: true, error: 'boom' },
      })
    );
    expect(completed.toolCalls?.[0].annotationText).toBe('Searching the knowledge base for budgets');
  });

  it('keeps a terminal tool status if a stale ToolCallStarted replays afterward', () => {
    const started = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        data: { toolCallId: 'call-1', toolName: 'search', arguments: {} },
      })
    );
    const completed = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.ToolCallCompleted,
        sequence: 3,
        data: { toolCallId: 'call-1', isError: false, result: 'ok' },
      })
    );
    const replayed = reduceRunEvent(
      completed,
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        data: { toolCallId: 'call-1', toolName: 'search', arguments: {} },
      })
    );
    expect(replayed.toolCalls?.[0].status).toBe('completed');
  });

  it('marks a tool call pending_approval on ApprovalRequested', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ApprovalRequested,
        sequence: 2,
        data: { toolCallId: 'call-1', toolName: 'delete_file', arguments: {} },
      })
    );
    expect(next.toolCalls?.[0].status).toBe('pending_approval');
  });

  it('shows the arguments carried by ApprovalRequested to the approver', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ApprovalRequested,
        sequence: 2,
        data: {
          toolCallId: 'call-1',
          toolName: 'block_card',
          arguments: { target: 'card-1' },
          risk: 'Privileged',
          requiresApproval: true,
        },
      })
    );
    expect(next.toolCalls?.[0].status).toBe('pending_approval');
    expect(JSON.parse(next.toolCalls?.[0].arguments ?? '')).toEqual({ target: 'card-1' });
  });

  it('keeps the summary line and the cut markers of an ApprovalRequested event on the tool call', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ApprovalRequested,
        sequence: 2,
        data: {
          toolCallId: 'call-1',
          toolName: 'send_email',
          arguments: null,
          argumentsSummary: 'to=ada',
          argumentsTruncated: true,
          argumentsTruncatedFields: ['body', 3],
        },
      })
    );
    expect(next.toolCalls?.[0]).toMatchObject({ argumentsSummary: 'to=ada', argumentsTruncated: true, argumentsTruncatedFields: ['body'] });
  });

  it('marks a tool call failed with the denial reason on ToolAuthorizationDenied', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolAuthorizationDenied,
        sequence: 2,
        message: 'Denied by policy',
        data: { toolCallId: 'call-1', toolName: 'delete_file', reason: 'Not allowed' },
      })
    );
    expect(next.toolCalls?.[0]).toMatchObject({ status: 'failed', result: 'Not allowed' });
  });

  it('shows delegation as a tool and an agent activity timeline item', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        sequence: 2,
        data: {
          toolCallId: 'delegate-1',
          toolName: 'delegate_to_Insights_Hub_Assistant',
          targetAgentName: 'Insights Hub Assistant',
          childRunId: 'child-1',
          task: 'Research Fontaine Brasil',
        },
        agentName: 'Default Agent',
      })
    );

    expect(next.toolCalls?.[0]).toMatchObject({
      id: 'delegate-1',
      toolName: 'delegate_to_Insights_Hub_Assistant',
      status: 'executing',
      agentName: 'Insights Hub Assistant',
    });
    expect(next.timeline).toEqual([
      expect.objectContaining({
        kind: 'tool',
        toolCallId: 'delegate-1',
      }),
      expect.objectContaining({
        kind: 'delegation',
        runId: 'child-1',
        agentName: 'Insights Hub Assistant',
        status: 'running',
      }),
    ]);
  });

  it('streams projected child output into the delegation card without changing the parent answer', () => {
    const started = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        sequence: 2,
        runId: 'root-1',
        data: {
          toolCallId: 'delegate-1',
          targetAgentName: 'Insights Hub Assistant',
          childRunId: 'child-1',
          task: 'Research Fontaine Brasil',
        },
      })
    );
    const next = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        sequence: 3,
        runId: 'root-1',
        rootRunId: 'root-1',
        sourceRunId: 'child-1',
        agentName: 'Insights Hub Assistant',
        data: 'Found company records. ',
      })
    );

    expect(next.runId).toBe('root-1');
    expect(next.content).toBe('');
    expect(next.timeline).toEqual([
      expect.objectContaining({ kind: 'tool', toolCallId: 'delegate-1' }),
      expect.objectContaining({
        kind: 'delegation',
        runId: 'child-1',
        content: 'Found company records. ',
      }),
    ]);
  });

  it('keeps delegated output after a child tool when delivery arrives out of sequence', () => {
    const started = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        sequence: 1,
        runId: 'root-1',
        data: {
          toolCallId: 'delegate-1',
          targetAgentName: 'Finance Assistant',
          childRunId: 'child-1',
        },
      })
    );
    const outputArrivedFirst = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        sequence: 4,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: 'The final position is $10,000.',
      })
    );
    const toolStartedLater = reduceRunEvent(
      outputArrivedFirst,
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: { toolCallId: 'lookup-1', toolName: 'lookup_balance', arguments: {} },
      })
    );

    const child = toolStartedLater.timeline?.find((item) => item.kind === 'delegation');
    expect(child?.children)
      .toEqual(expect.arrayContaining([
        expect.objectContaining({ kind: 'content', sequence: 4 }),
        expect.objectContaining({ kind: 'tool', sequence: 2 }),
      ]));
    expect([...child.children].sort((left, right) => left.sequence - right.sequence)
      .map((item) => item.kind)).toEqual(['tool', 'content']);
  });

  it('reparents the delegated output timeline when output beats DelegationStarted', () => {
    const outputFirst = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.OutputDeltaProduced,
        sequence: 4,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: 'Result after lookup.',
      })
    );
    const startedLater = reduceRunEvent(
      outputFirst,
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        sequence: 1,
        runId: 'root-1',
        data: { toolCallId: 'delegate-1', childRunId: 'child-1', targetAgentName: 'Finance Assistant' },
      })
    );
    const toolLater = reduceRunEvent(
      startedLater,
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: { toolCallId: 'lookup-1', toolName: 'lookup_balance', arguments: {} },
      })
    );

    const child = toolLater.timeline?.find((item) => item.kind === 'delegation');
    expect([...child.children].sort((left, right) => left.sequence - right.sequence)
      .map((item) => item.kind)).toEqual(['tool', 'content']);
  });

  it('scopes a child tool to a placeholder delegation until its start event arrives', () => {
    const toolFirst = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        runId: 'root-1',
        sourceRunId: 'child-1',
        data: { toolCallId: 'lookup-1', toolName: 'lookup_balance', arguments: {} },
      })
    );
    const startedLater = reduceRunEvent(
      toolFirst,
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        sequence: 1,
        runId: 'root-1',
        data: { toolCallId: 'delegate-1', childRunId: 'child-1', targetAgentName: 'Finance Assistant' },
      })
    );

    const topLevel = startedLater.timeline?.filter((item) => item.kind === 'delegation') ?? [];
    expect(topLevel).toHaveLength(1);
    expect(topLevel[0].children).toEqual([
      expect.objectContaining({ kind: 'tool', toolCallId: 'child-1:lookup-1' }),
    ]);
  });

  it('renders child tools with a namespaced UI id and keeps the child run for approval', () => {
    const next = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.ApprovalRequested,
        sequence: 4,
        runId: 'root-1',
        sourceRunId: 'child-1',
        agentName: 'Insights Hub Assistant',
        data: { toolCallId: 'call-1', toolName: 'search_company', arguments: { name: 'Fontaine Brasil' } },
      })
    );

    expect(next.toolCalls?.[0]).toMatchObject({
      id: 'child-1:call-1',
      toolCallId: 'call-1',
      runId: 'child-1',
      agentName: 'Insights Hub Assistant',
      status: 'pending_approval',
    });
  });

  it('marks the delegation and synthetic delegate tool completed', () => {
    const started = reduceRunEvent(
      baseMessage({ runId: 'root-1' }),
      baseEvent({
        type: AgentRunEventType.DelegationStarted,
        sequence: 2,
        runId: 'root-1',
        data: {
          toolCallId: 'delegate-1',
          targetAgentName: 'Insights Hub Assistant',
          childRunId: 'child-1',
          task: 'Research Fontaine Brasil',
        },
      })
    );
    const next = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.DelegationCompleted,
        sequence: 5,
        runId: 'root-1',
        message: 'Delegation completed.',
        data: {
          toolCallId: 'delegate-1',
          targetAgentName: 'Insights Hub Assistant',
          childRunId: 'child-1',
          status: 'Completed',
          isError: false,
        },
      })
    );

    expect(next.toolCalls?.[0]).toMatchObject({ id: 'delegate-1', status: 'completed' });
    expect(next.timeline?.find((item) => item.kind === 'delegation')).toMatchObject({
      runId: 'child-1',
      status: 'completed',
    });
  });

  it('falls back to the event message when ToolAuthorizationDenied has no reason', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ToolAuthorizationDenied,
        sequence: 2,
        message: 'Denied by policy',
        data: { toolCallId: 'call-1', toolName: 'delete_file' },
      })
    );
    expect(next.toolCalls?.[0].result).toBe('Denied by policy');
  });

  it('falls back to the event message as content on RunFailed when no content was streamed', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.RunFailed,
        sequence: 5,
        message: 'The run failed.',
        timestamp: '2026-01-01T00:00:05Z',
      })
    );
    expect(next.content).toBe('The run failed.');
    expect(next.createdAt).toBe('2026-01-01T00:00:05Z');
  });

  // A run that fails before the model starts leaves "Run started" as the
  // last activity text. The terminal event must replace it and mark the message failed.
  it('marks the message failed with the reason and replaces the stale activity text', () => {
    const started = reduceRunEvent(
      baseMessage(),
      baseEvent({ type: AgentRunEventType.RunStarted, sequence: 1, message: 'Run started' })
    );
    const next = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.RunFailed,
        sequence: 2,
        message: 'The module is not enabled for this tenant.',
      })
    );
    const activity = next.timeline?.find((item) => item.kind === 'activity');
    expect(next.status).toBe('failed');
    expect(next.failureReason).toBe('The module is not enabled for this tenant.');
    expect(activity?.status).toBe('failed');
    expect(activity?.content).toBe('The module is not enabled for this tenant.');
  });

  it('gives a failed run without a message a readable reason', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({ type: AgentRunEventType.RunFailed, sequence: 2, message: '' })
    );
    expect(next.status).toBe('failed');
    expect(next.failureReason).toBe('The run failed without a reason. Try again.');
    expect(next.content).toBe(next.failureReason);
  });

  it('shows a provider failure in plain words, not the provider text', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.RunFailed,
        sequence: 2,
        message: 'Anthropic API returned HTTP 400 (request req_123).',
        error: { kind: 'ProviderError', retryable: false },
      })
    );
    expect(next.failureReason).toBe('The AI provider could not answer. Try again in a moment; if it keeps happening, tell the technical team.');
  });

  it('does not mark a cancelled run as failed', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({ type: AgentRunEventType.RunCancelled, sequence: 2, message: 'Run cancelled.' })
    );
    expect(next.status).toBe(undefined);
    // The activity card of a run the person stopped is cancelled, never failed.
    const activity = next.timeline?.find((item) => item.kind === 'activity');
    expect(activity?.status).toBe('cancelled');
    expect(activity?.content).toBe('The run was cancelled.');
  });

  it('does not overwrite already-streamed content on RunFailed', () => {
    const message = baseMessage({ content: 'Partial answer' });
    const next = reduceRunEvent(
      message,
      baseEvent({
        type: AgentRunEventType.RunFailed,
        sequence: 5,
        message: 'The run failed.',
      })
    );
    expect(next.content).toBe('Partial answer');
  });

  it('sets createdAt on RunCompleted without altering content', () => {
    const message = baseMessage({ content: 'Final answer' });
    const next = reduceRunEvent(
      message,
      baseEvent({
        type: AgentRunEventType.RunCompleted,
        sequence: 6,
        timestamp: '2026-01-01T00:00:06Z',
      })
    );
    expect(next.content).toBe('Final answer');
    expect(next.createdAt).toBe('2026-01-01T00:00:06Z');
  });

  it('keeps the latest operational status visible while a run is in progress', () => {
    const assembling = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ContextAssemblyStarted,
        message: 'Assembling the conversation context.',
        sequence: 1,
      })
    );
    const requesting = reduceRunEvent(
      assembling,
      baseEvent({
        type: AgentRunEventType.ModelRequestStarted,
        message: 'Requesting a response from the model.',
        sequence: 2,
      })
    );

    expect(requesting.content).toBe('');
    expect(requesting.timeline).toEqual([
      expect.objectContaining({
        kind: 'activity',
        content: 'Requesting a response from the model.',
        sequence: 1,
        status: 'running',
      }),
    ]);
  });

  it('settles the operational status when the run completes', () => {
    const running = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.AgentStarted,
        message: 'Starting the agent.',
        sequence: 1,
      })
    );
    const completed = reduceRunEvent(
      running,
      baseEvent({
        type: AgentRunEventType.RunCompleted,
        message: 'Run completed.',
        sequence: 2,
      })
    );

    expect(completed.timeline).toEqual([
      expect.objectContaining({ kind: 'activity', status: 'completed', sequence: 1 }),
    ]);
  });

  it('shows context compaction as the current agent activity', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.ContextCompacted,
        message: 'Compacted the conversation context.',
        sequence: 1,
      })
    );

    expect(next.timeline).toEqual([
      expect.objectContaining({
        kind: 'activity',
        content: 'Compacted the conversation context.',
        status: 'running',
      }),
    ]);
  });

  it('settles the activity and exposes the error when the context limit is exceeded', () => {
    const running = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.AgentStarted,
        message: 'Starting the agent.',
        sequence: 1,
      })
    );
    const failed = reduceRunEvent(
      running,
      baseEvent({
        type: AgentRunEventType.ContextLimitExceeded,
        message: 'The model context limit was exceeded.',
        sequence: 2,
      })
    );

    expect(failed.content).toBe('The model context limit was exceeded.');
    expect(failed.timeline).toEqual([
      expect.objectContaining({ kind: 'activity', status: 'failed', sequence: 1 }),
      expect.objectContaining({ kind: 'content', content: 'The model context limit was exceeded.' }),
    ]);
  });

  it('leaves the message otherwise untouched on RunCreated (session-id side effect stays with the caller)', () => {
    const message = baseMessage();
    const next = reduceRunEvent(
      message,
      baseEvent({ type: AgentRunEventType.RunCreated, data: { sessionId: 'session-1' } })
    );
    expect(next.content).toBe('');
    expect(next.toolCalls).toEqual([]);
  });

  it('shows a budget warning as a notice without altering the answer (run continues)', () => {
    const alert = baseEvent({
      type: AgentRunEventType.BudgetAlert,
      sequence: 7,
      timestamp: '2026-01-01T00:00:07Z',
      message: 'Budget alert: usage at 85% of limit.',
    });
    const next = reduceRunEvent(reduceRunEvent(baseMessage({ content: 'Final answer' }), alert), alert);

    expect(next.content).toBe('Final answer');
    expect(next.createdAt).toBe('2026-01-01T00:00:07Z');
    expect(next.timeline.filter((item) => item.kind === 'notice')).toEqual([
      expect.objectContaining({ content: 'Budget alert: usage at 85% of limit.' }),
    ]);
  });

  it('surfaces the message content when BudgetExceeded arrives with no prior content', () => {
    const next = reduceRunEvent(
      baseMessage(),
      baseEvent({
        type: AgentRunEventType.BudgetExceeded,
        sequence: 8,
        message: 'Budget exceeded for Tokens.',
      })
    );
    expect(next.content).toBe('Budget exceeded for Tokens.');
  });

  it('does not throw on ToolCallRequested and ToolCallProgressed (previously unhandled, see B5)', () => {
    const afterRequested = reduceRunEvent(
      baseMessage(),
      baseEvent({ type: AgentRunEventType.ToolCallRequested, sequence: 1, message: 'Executing parallel tool turns.' })
    );
    expect(afterRequested.createdAt).toBeDefined();

    const started = reduceRunEvent(
      afterRequested,
      baseEvent({
        type: AgentRunEventType.ToolCallStarted,
        sequence: 2,
        data: { toolCallId: 'call-1', toolName: 'crawl', arguments: {} },
      })
    );
    const progressed = reduceRunEvent(
      started,
      baseEvent({
        type: AgentRunEventType.ToolCallProgressed,
        sequence: 3,
        message: '40 pages crawled',
        data: { toolCallId: 'call-1' },
      })
    );
    expect(progressed.toolCalls?.[0]).toMatchObject({ id: 'call-1', status: 'executing', result: '40 pages crawled' });
  });

  describe('a grandchild-level (three-agent) delegation chain', () => {
    // Root delegates to "Insights Assistant" (child-1), which delegates to
    // "Researcher" (child-2). Every event arrives with runId === root
    // (InMemoryAgentRuntime projects every nested event onto the root run's
    // stream); sourceRunId/parentRunId (not exercised by this reducer, but
    // present on the real event shape) distinguish which agent produced it.
    const rootMessage = () => baseMessage({ runId: 'root-1' });

    const rootDelegatesToChild = baseEvent({
      type: AgentRunEventType.DelegationStarted,
      sequence: 2,
      runId: 'root-1',
      data: { toolCallId: 'delegate-1', targetAgentName: 'Insights Assistant', childRunId: 'child-1', task: 'Research the company' },
    });

    const childDelegatesToGrandchild = baseEvent({
      type: AgentRunEventType.DelegationStarted,
      sequence: 4,
      runId: 'root-1',
      sourceRunId: 'child-1',
      agentName: 'Insights Assistant',
      data: { toolCallId: 'delegate-2', targetAgentName: 'Researcher', childRunId: 'child-2', task: 'Find corporate details' },
    });

    it('nests the grandchild delegation card inside the child delegation card, not at the top level', () => {
      const afterRoot = reduceRunEvent(rootMessage(), rootDelegatesToChild);
      const afterChild = reduceRunEvent(afterRoot, childDelegatesToGrandchild);

      // Only one top-level delegation card (the direct child) -- the
      // grandchild must not appear as a top-level sibling.
      const topLevelDelegations = afterChild.timeline?.filter((item) => item.kind === 'delegation') ?? [];
      expect(topLevelDelegations).toHaveLength(1);
      expect(topLevelDelegations[0].runId).toBe('child-1');

      const grandchildCard = topLevelDelegations[0].children?.find((item) => item.kind === 'delegation');
      expect(grandchildCard).toMatchObject({ runId: 'child-2', agentName: 'Researcher', status: 'running' });
    });

    it("nests the grandchild's own tool calls under the grandchild's card, not the child's", () => {
      const afterChild = reduceRunEvent(
        reduceRunEvent(rootMessage(), rootDelegatesToChild),
        childDelegatesToGrandchild
      );
      const afterTool = reduceRunEvent(
        afterChild,
        baseEvent({
          type: AgentRunEventType.ToolCallStarted,
          sequence: 5,
          runId: 'root-1',
          sourceRunId: 'child-2',
          agentName: 'Researcher',
          data: { toolCallId: 'call-1', toolName: 'search_registry', arguments: {} },
        })
      );

      const childCard = afterTool.timeline?.find((item) => item.kind === 'delegation' && item.runId === 'child-1');
      const grandchildCard = childCard?.children?.find((item) => item.kind === 'delegation' && item.runId === 'child-2');
      expect(grandchildCard?.children).toEqual([
        expect.objectContaining({ kind: 'tool', toolCallId: 'child-2:call-1' }),
      ]);
      // The child's own children, and the top-level timeline, may
      // legitimately include *their own* synthetic "delegate_to_X" tool
      // cards (same pattern as the root's own delegation getting a sibling
      // tool card) -- but never the grandchild's own "search_registry"
      // tool call specifically.
      expect(childCard?.children?.some((item) => item.toolCallId === 'child-2:call-1')).toBe(false);
      expect(afterTool.timeline?.some((item) => item.toolCallId === 'child-2:call-1')).toBe(false);
    });

    it("streams the grandchild's own output into the grandchild's card wherever it lives", () => {
      const afterChild = reduceRunEvent(
        reduceRunEvent(rootMessage(), rootDelegatesToChild),
        childDelegatesToGrandchild
      );
      const afterOutput = reduceRunEvent(
        afterChild,
        baseEvent({
          type: AgentRunEventType.OutputDeltaProduced,
          sequence: 6,
          runId: 'root-1',
          sourceRunId: 'child-2',
          agentName: 'Researcher',
          data: 'Corporate data found.',
        })
      );

      const childCard = afterOutput.timeline?.find((item) => item.kind === 'delegation' && item.runId === 'child-1');
      const grandchildCard = childCard?.children?.find((item) => item.kind === 'delegation' && item.runId === 'child-2');
      expect(grandchildCard?.content).toBe('Corporate data found.');
      expect(afterOutput.content).toBe('');
    });
  });
});

describe('background job events', () => {
  const message = () => ({ id: 'm1', role: 'assistant', content: '', runId: 'run-1', timeline: [] });
  const jobEvent = (type, sequence, data = {}) => ({
    type,
    message: type,
    timestamp: '2026-12-09T10:00:00Z',
    sequence,
    runId: 'run-1',
    tenantId: 't',
    data: { actionId: 'bga_1', toolName: 'render_video', ...data },
  });
  const jobs = (m) => m.timeline.filter((item) => item.kind === 'job');

  it('follows one action as a single card from request to the end, with its progress', () => {
    let m = message();
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionRequested, 4, { status: 'Approved', requiresApproval: false }));
    assert.equal(jobs(m)[0].job.state, 'queued');
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionStarted, 6, { attempt: 1 }));
    assert.equal(jobs(m)[0].job.state, 'running');
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionProgress, 7, { percent: 35.4, message: 'Rendering' }));
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionStarted, 8, {}));
    assert.deepEqual(
      { state: jobs(m)[0].job.state, percent: jobs(m)[0].job.percent, message: jobs(m)[0].job.message },
      { state: 'running', percent: 35, message: 'Rendering' },
    );
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionSucceeded, 9));

    assert.equal(jobs(m).length, 1);
    assert.equal(jobs(m)[0].sequence, 4);
    assert.equal(jobs(m)[0].job.state, 'succeeded');
    assert.equal(jobs(m)[0].job.percent, 100);
  });

  it('waits for approval when the action was recorded pending', () => {
    const m = reduceRunEvent(message(), jobEvent(AgentRunEventType.BackgroundActionRequested, 2, { status: 'PendingApproval', requiresApproval: true }));

    assert.equal(jobs(m)[0].job.state, 'waiting_approval');
  });

  it('never moves a finished job back, whatever order the events arrive in', () => {
    let m = reduceRunEvent(message(), jobEvent(AgentRunEventType.BackgroundActionFailed, 9, { error: 'Timed out', errorCode: 'timeout' }));
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionProgress, 8, { percent: 90, message: 'late' }));
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionStarted, 5));

    assert.equal(jobs(m).length, 1);
    assert.equal(jobs(m)[0].job.state, 'failed');
    assert.equal(jobs(m)[0].job.reason, 'Timed out');
    assert.equal(jobs(m)[0].sequence, 5);
  });

  it('keeps one card per action and ignores an event without an action id', () => {
    let m = reduceRunEvent(message(), jobEvent(AgentRunEventType.BackgroundActionStarted, 3));
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionStarted, 4, { actionId: 'bga_2' }));
    m = reduceRunEvent(m, jobEvent(AgentRunEventType.BackgroundActionProgress, 5, { actionId: '' }));

    assert.deepEqual(jobs(m).map((item) => item.job.actionId), ['bga_1', 'bga_2']);
  });

  it('maps the ends where the tool never ran', () => {
    const state = (type, data) => jobs(reduceRunEvent(message(), jobEvent(type, 3, data)))[0].job;

    assert.equal(state(AgentRunEventType.BackgroundActionRejected, { reason: 'No' }).state, 'rejected');
    assert.equal(state(AgentRunEventType.BackgroundActionRejected, { reason: 'No' }).reason, 'No');
    assert.equal(state(AgentRunEventType.BackgroundActionCancelled, {}).state, 'cancelled');
    assert.equal(state(AgentRunEventType.BackgroundActionExpired, {}).state, 'expired');
  });
});

describe('an answer cut off by the model', () => {
  const completed = (extra) => ({
    type: AgentRunEventType.RunCompleted, message: 'Run completed', sequence: 2, runId: 'run-1', tenantId: 'default',
    timestamp: '2026-01-01T00:00:00Z', ...extra,
  });
  const start = () => ({ id: 'a1', role: 'assistant', content: 'Half an ans', runId: 'run-1', toolCalls: [], timeline: [] });

  it('marks the message only when the finish reason is length', () => {
    assert.equal(reduceRunEvent(start(), completed({ finishReason: 'length' })).cutOff, true);
    assert.equal(reduceRunEvent(start(), completed({ finishReason: 'stop' })).cutOff, undefined);
    assert.equal(reduceRunEvent(start(), completed({})).cutOff, undefined);
  });

  it('marks the message when a delegated agent was cut off', () => {
    const delegation = (data, extra) => ({
      ...completed(extra), type: AgentRunEventType.DelegationCompleted,
      data: { toolCallId: 'call-1', toolName: 'delegate_to_x', childRunId: 'run-2', status: 'Completed', ...data },
    });
    assert.equal(reduceRunEvent(start(), delegation({ cutOff: true })).delegateCutOff, true);
    assert.equal(reduceRunEvent(start(), delegation({ cutOff: true }, { sourceRunId: 'run-2' })).delegateCutOff, true);
    assert.equal(reduceRunEvent(start(), delegation({ cutOff: false })).delegateCutOff, undefined);
  });
});

describe('history summary notice', () => {
  const compacted = (data, sequence = 2) => ({
    type: AgentRunEventType.ContextCompacted,
    message: 'Older messages were handled.',
    timestamp: '2026-12-14T10:00:00Z',
    sequence,
    runId: 'run-1',
    tenantId: 't',
    data,
  });
  const notices = (m) => (m.timeline ?? []).filter((item) => item.kind === 'notice');
  const message = () => ({ id: 'm1', role: 'assistant', content: '', runId: 'run-1', timeline: [] });

  it('says once that older messages were summarized', () => {
    let m = reduceRunEvent(message(), compacted({ historySummarized: true }));
    m = reduceRunEvent(m, compacted({ historySummarized: true }, 3));

    assert.equal(notices(m).length, 1);
    assert.match(notices(m)[0].content, /summarized/);
    assert.equal(m.content, '');
  });

  it('shows no notice for a compaction that did not summarize the history', () => {
    assert.equal(notices(reduceRunEvent(message(), compacted({ historySummarized: false }))).length, 0);
  });
});

describe('cited sources', () => {
  const cited = (citations, sequence, extra = {}) => ({
    type: AgentRunEventType.CitationsRecorded,
    message: 'Recorded citations.',
    timestamp: '2026-12-14T10:00:00Z',
    sequence,
    runId: 'run-1',
    tenantId: 't',
    data: { toolName: 'search_knowledge_base', citations },
    ...extra,
  });
  const message = () => ({ id: 'm1', role: 'assistant', content: '', runId: 'run-1', timeline: [] });

  it('lists each cited document once, with its title', () => {
    let m = reduceRunEvent(message(), cited([
      { documentId: 'd1', chunkIndex: '0', title: 'Refund Policy' },
      { documentId: 'd1', chunkIndex: '1', title: 'Refund Policy' },
    ], 1));
    m = reduceRunEvent(m, cited([{ documentId: 'd2', title: 'Shipping' }, { documentId: 'd1', title: 'Refund Policy' }], 2));

    assert.deepEqual(m.ragSources, [{ documentId: 'd1', title: 'Refund Policy' }, { documentId: 'd2', title: 'Shipping' }]);
  });

  it('counts the sources a delegated specialist retrieved as sources of the answer', () => {
    const m = reduceRunEvent(message(), cited([{ documentId: 'd3', title: 'Manual' }], 1, { runId: 'child-1', rootRunId: 'run-1' }));

    assert.deepEqual(m.ragSources, [{ documentId: 'd3', title: 'Manual' }]);
    assert.equal(m.runId, 'run-1');
  });
});

describe('the activity card of the runtime lifecycle', () => {
  it('words the start and the completion itself instead of naming the agent by its internal name', () => {
    const activityOf = (message) => message.timeline?.find((item) => item.kind === 'activity');
    const empty = { id: 'm1', role: 'assistant', content: '' };
    const event = (type, sequence, message) => ({ runId: 'r1', type, sequence, message, timestamp: '2026-12-23T12:00:00Z' });

    const started = reduceRunEvent(empty, event(AgentRunEventType.RunStarted, 1, "Run started for agent 'DefaultAgent'."));
    const done = reduceRunEvent(started, event(AgentRunEventType.RunCompleted, 2, "Run completed for agent 'DefaultAgent'."));

    assert.ok(!activityOf(started)?.content.includes('DefaultAgent'));
    assert.equal(activityOf(done)?.content, 'Run completed');
  });
});
