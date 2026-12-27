import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import {
  buildTraceTree,
  createEmptyTrace,
  groupTraceSteps,
  isTerminalTraceState,
  projectEventToStep,
  reduceTraceEvent,
} from '../../../dist/features/trace/traceProjection.js';
import { AgentRunEventType } from '../../../dist/types/chat.js';
import { EVENT_TYPE_OUTCOME } from '../../../dist/types/trace.js';

function baseEvent(overrides = {}) {
  return {
    type: AgentRunEventType.RunCreated,
    message: '',
    timestamp: '2026-01-01T00:00:00Z',
    sequence: 1,
    runId: 'run-1',
    tenantId: 'default',
    ...overrides,
  };
}

describe('projectEventToStep', () => {
  it('maps every AgentRunEventType to a step with a timestamp and an outcome', () => {
    for (const type of Object.values(AgentRunEventType)) {
      const event = baseEvent({ type, sequence: 3, timestamp: '2026-02-01T00:00:00Z' });
      const step = projectEventToStep(event);
      assert.equal(step.type, type);
      assert.equal(step.timestamp, '2026-02-01T00:00:00Z');
      assert.equal(step.outcome, EVENT_TYPE_OUTCOME[type]);
      assert.equal(step.event, event);
    }
  });

  it('titles a domain stage with the domainEventType field', () => {
    const named = projectEventToStep(baseEvent({
      type: AgentRunEventType.DomainStageCompleted,
      data: { domainEventType: 'review_done' },
    }));
    assert.equal(named.title, 'Stage completed: review_done');
    const unnamed = projectEventToStep(baseEvent({ type: AgentRunEventType.DomainStageCompleted }));
    assert.equal(unnamed.title, 'Stage completed: domain stage');
  });

  it('keeps the raw event verbatim on the step (no lossy mapping)', () => {
    const event = baseEvent({ type: AgentRunEventType.ToolCallCompleted,
      data: { toolCallId: 'call-1', toolName: 'search', result: { hits: 3 } } });
    const step = projectEventToStep(event);
    assert.deepEqual(step.event.data, { toolCallId: 'call-1', toolName: 'search', result: { hits: 3 } });
    assert.equal(step.toolCallId, 'call-1');
  });

  it('titles a ReasoningDeltaProduced step distinctly from OutputDeltaProduced', () => {
    const reasoningStep = projectEventToStep(baseEvent({ type: AgentRunEventType.ReasoningDeltaProduced }));
    const outputStep = projectEventToStep(baseEvent({ type: AgentRunEventType.OutputDeltaProduced }));
    assert.equal(reasoningStep.title, 'Reasoning');
    assert.notEqual(reasoningStep.title, outputStep.title);
  });

  it('titles an AttachmentsStaged step and keeps the staged files on the event', () => {
    const files = [{ fileId: 'f1', name: 'notes.txt', path: 'attachments/01-notes.txt', bytes: 12, sha256: 'A'.repeat(64) }];
    const step = projectEventToStep(baseEvent({ type: AgentRunEventType.AttachmentsStaged, data: { files } }));
    assert.equal(step.title, 'Attachments staged');
    assert.deepEqual(step.event.data.files, files);
  });

  it('extracts a delegated run id from DelegationStarted', () => {
    const event = baseEvent({ type: AgentRunEventType.DelegationStarted, data: { childRunId: 'child-run-1' } });
    assert.equal(projectEventToStep(event).delegatedRunId, 'child-run-1');
  });
});

describe('reduceTraceEvent', () => {
  it('appends steps in sequence order regardless of arrival order', () => {
    let trace = createEmptyTrace('run-1');
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunStarted, sequence: 2 }));
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunCreated, sequence: 1 }));
    assert.deepEqual(trace.steps.map((step) => step.sequence), [1, 2]);
  });

  it('de-dupes a replayed event with the same sequence and type', () => {
    let trace = createEmptyTrace('run-1');
    const event = baseEvent({ type: AgentRunEventType.RunStarted, sequence: 2 });
    trace = reduceTraceEvent(trace, event);
    trace = reduceTraceEvent(trace, event);
    assert.equal(trace.steps.length, 1);
  });

  it('keeps distinct events when sequence and type are reused', () => {
    let trace = createEmptyTrace('run-1');
    trace = reduceTraceEvent(trace, baseEvent({ eventId: 'event-1', type: AgentRunEventType.OutputDeltaProduced,
      sequence: 2, data: 'first' }));
    trace = reduceTraceEvent(trace, baseEvent({ eventId: 'event-2', type: AgentRunEventType.OutputDeltaProduced,
      sequence: 2, data: 'second' }));
    assert.equal(trace.steps.length, 2);
  });

  it('captures rootRunId/parentRunId from delegated events', () => {
    let trace = createEmptyTrace('run-1');
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunCreated,
      rootRunId: 'root-1', parentRunId: 'parent-1' }));
    assert.equal(trace.rootRunId, 'root-1');
    assert.equal(trace.parentRunId, 'parent-1');
  });

  it('moves state to completed on RunCompleted', () => {
    let trace = createEmptyTrace('run-1');
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunStarted, sequence: 1 }));
    assert.equal(trace.state, 'streaming');
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunCompleted, sequence: 2 }));
    assert.equal(trace.state, 'completed');
    assert.equal(isTerminalTraceState(trace.state), true);
  });

  it('shows an approval wait in the trace and returns to running when the tool starts', () => {
    let trace = reduceTraceEvent(createEmptyTrace('run-approval'), baseEvent({
      type: AgentRunEventType.ApprovalRequested,
      sequence: 1,
      runId: 'run-approval',
      data: { toolCallId: 'call-1' },
    }));
    assert.equal(trace.state, 'awaiting-approval');
    assert.equal(isTerminalTraceState(trace.state), false);

    trace = reduceTraceEvent(trace, baseEvent({
      type: AgentRunEventType.ToolCallStarted,
      sequence: 2,
      runId: 'run-approval',
      data: { toolCallId: 'call-1' },
    }));
    assert.equal(trace.state, 'streaming');
  });

  it('moves state to failed on terminal failure events', () => {
    let trace = reduceTraceEvent(createEmptyTrace('run-1'), baseEvent({ type: AgentRunEventType.RunFailed, sequence: 1 }));
    assert.equal(trace.state, 'failed');
    const budgetTrace = reduceTraceEvent(createEmptyTrace('run-2'), baseEvent({ type: AgentRunEventType.BudgetExceeded, sequence: 1 }));
    assert.equal(budgetTrace.state, 'failed');
    const contextTrace = reduceTraceEvent(createEmptyTrace('run-3'), baseEvent({ type: AgentRunEventType.ContextLimitExceeded, sequence: 1 }));
    assert.equal(contextTrace.state, 'failed');
    assert.equal(isTerminalTraceState(contextTrace.state), true);
  });

  // The run trace of a run that failed before the model started shows the failure and its reason.
  it('keeps the failure reason on the RunFailed step', () => {
    let trace = reduceTraceEvent(createEmptyTrace('run-1'), baseEvent({ type: AgentRunEventType.RunStarted, sequence: 1 }));
    trace = reduceTraceEvent(trace, baseEvent({
      type: AgentRunEventType.RunFailed,
      sequence: 2,
      message: "Module 'openrouter' is not enabled for the current tenant.",
    }));
    const failed = trace.steps.find((step) => step.type === AgentRunEventType.RunFailed);
    assert.equal(trace.state, 'failed');
    assert.equal(failed.outcome, 'failure');
    assert.equal(failed.title, 'Run failed');
    assert.equal(failed.detail, "Module 'openrouter' is not enabled for the current tenant.");
  });

  it('moves state to cancelled on RunCancelled', () => {
    const trace = reduceTraceEvent(createEmptyTrace('run-1'), baseEvent({ type: AgentRunEventType.RunCancelled, sequence: 1 }));
    assert.equal(trace.state, 'cancelled');
  });

  it('tracks the highest sequence seen', () => {
    let trace = createEmptyTrace('run-1');
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunStarted, sequence: 5 }));
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunCreated, sequence: 1 }));
    assert.equal(trace.lastSequence, 5);
  });
});

describe('buildTraceTree', () => {
  const rootRunId = 'root-1';
  const childRunId = 'child-1';
  const grandchildRunId = 'grandchild-1';
  const steps = [
    baseEvent({ type: AgentRunEventType.RunStarted, sequence: 1, runId: rootRunId, agentName: 'DefaultAgent' }),
    baseEvent({ type: AgentRunEventType.DelegationStarted, sequence: 2, runId: rootRunId, agentName: 'DefaultAgent',
      message: "Delegating to agent 'Insights Assistant'.", data: { childRunId, targetAgentName: 'Insights Assistant' } }),
    baseEvent({ type: AgentRunEventType.RunStarted, sequence: 3, runId: rootRunId,
      sourceRunId: childRunId, agentName: 'Insights Assistant' }),
    baseEvent({ type: AgentRunEventType.DelegationStarted, sequence: 4, runId: rootRunId,
      sourceRunId: childRunId, agentName: 'Insights Assistant', message: "Delegating to agent 'Researcher'.",
      data: { childRunId: grandchildRunId, targetAgentName: 'Researcher' } }),
    baseEvent({ type: AgentRunEventType.OutputDeltaProduced, sequence: 5, runId: rootRunId,
      sourceRunId: grandchildRunId, agentName: 'Researcher', data: 'Corporate data found.' }),
    baseEvent({ type: AgentRunEventType.OutputDeltaProduced, sequence: 6, runId: rootRunId,
      sourceRunId: grandchildRunId, agentName: 'Researcher', data: 'Corporate data found.' }),
    baseEvent({ type: AgentRunEventType.DelegationCompleted, sequence: 7, runId: rootRunId,
      sourceRunId: childRunId, agentName: 'Insights Assistant', data: { childRunId: grandchildRunId, status: 'Completed' } }),
    baseEvent({ type: AgentRunEventType.OutputDeltaProduced, sequence: 8, runId: rootRunId,
      sourceRunId: childRunId, agentName: 'Insights Assistant', data: 'Research completed.' }),
    baseEvent({ type: AgentRunEventType.DelegationCompleted, sequence: 9, runId: rootRunId,
      agentName: 'DefaultAgent', data: { childRunId, status: 'Completed' } }),
    baseEvent({ type: AgentRunEventType.RunCompleted, sequence: 10, runId: rootRunId, agentName: 'DefaultAgent' }),
  ].map(projectEventToStep);

  it('nests the delegation chain by sourceRunId/data.childRunId, three levels deep', () => {
    const tree = buildTraceTree(steps, rootRunId);
    assert.equal(tree.runId, rootRunId);
    assert.equal(tree.children.length, 1);
    const insightsAssistant = tree.children[0];
    assert.equal(insightsAssistant.runId, childRunId);
    assert.equal(insightsAssistant.agentName, 'Insights Assistant');
    assert.equal(insightsAssistant.children.length, 1);
    const researcher = insightsAssistant.children[0];
    assert.equal(researcher.runId, grandchildRunId);
    assert.equal(researcher.agentName, 'Researcher');
    assert.equal(researcher.children.length, 0);
  });

  it("keeps each level's own steps out of its children's nodes", () => {
    const tree = buildTraceTree(steps, rootRunId);
    assert.deepEqual(tree.steps.map((step) => step.sequence), [1, 2, 9, 10]);
    assert.deepEqual(tree.children[0].steps.map((step) => step.sequence), [3, 4, 7, 8]);
  });

  it('de-dupes repeated content from the same nested run (B12 workaround)', () => {
    const tree = buildTraceTree(steps, rootRunId);
    const researcher = tree.children[0].children[0];
    assert.equal(researcher.steps.length, 1);
    assert.equal(researcher.steps[0].sequence, 5);
  });

  it('returns a childless root node when there are no delegations', () => {
    const flatSteps = [
      baseEvent({ type: AgentRunEventType.RunStarted, sequence: 1, runId: rootRunId }),
      baseEvent({ type: AgentRunEventType.RunCompleted, sequence: 2, runId: rootRunId }),
    ].map(projectEventToStep);
    const tree = buildTraceTree(flatSteps, rootRunId);
    assert.equal(tree.children.length, 0);
    assert.equal(tree.steps.length, 2);
  });
});

describe('tool step titles', () => {
  it('names the tool when the event carries a tool name', () => {
    const step = projectEventToStep(baseEvent({ type: AgentRunEventType.ToolCallRequested, data: { toolName: 'search' } }));
    assert.equal(step.title, 'Tool requested: search');
  });

  it('does not print the literal word "tool" as a name when the tool name is missing', () => {
    for (const type of [
      AgentRunEventType.ToolCallRequested,
      AgentRunEventType.ToolCallStarted,
      AgentRunEventType.ToolCallProgressed,
      AgentRunEventType.ToolCallCompleted,
      AgentRunEventType.ApprovalRequested,
      AgentRunEventType.ToolAuthorizationDenied,
    ]) {
      const step = projectEventToStep(baseEvent({ type }));
      assert.ok(!/: tool$/.test(step.title), step.title);
    }
    assert.equal(
      projectEventToStep(baseEvent({ type: AgentRunEventType.ToolCallRequested })).title,
      'Tool requested');
  });

  it('falls back to data.name when toolName is absent', () => {
    const step = projectEventToStep(baseEvent({ type: AgentRunEventType.ToolCallRequested, data: { name: 'lookup' } }));
    assert.equal(step.title, 'Tool requested: lookup');
  });
});

describe('groupTraceSteps', () => {
  const stepsFor = (types) => types.map((type, index) =>
    projectEventToStep(baseEvent({ type, sequence: index + 1, timestamp: `2026-01-01T00:00:${String(index).padStart(2, '0')}Z` })));

  it('collapses a run of consecutive identical output steps into one group and keeps every step', () => {
    const steps = stepsFor([
      AgentRunEventType.RunStarted,
      ...Array(16).fill(AgentRunEventType.OutputDeltaProduced),
      AgentRunEventType.RunCompleted,
    ]);
    const grouped = groupTraceSteps(steps);
    assert.equal(grouped.length, 3);
    assert.equal(grouped[0].kind, 'single');
    assert.equal(grouped[1].kind, 'group');
    assert.equal(grouped[1].steps.length, 16);
    assert.equal(grouped[2].kind, 'single');
    assert.equal(grouped.flatMap((item) => item.steps).length, steps.length);
  });

  it('does not merge runs separated by another event type', () => {
    const grouped = groupTraceSteps(stepsFor([
      AgentRunEventType.OutputDeltaProduced,
      AgentRunEventType.OutputDeltaProduced,
      AgentRunEventType.AgentStarted,
      AgentRunEventType.OutputDeltaProduced,
      AgentRunEventType.OutputDeltaProduced,
    ]));
    assert.deepEqual(grouped.map((item) => item.kind), ['group', 'single', 'group']);
  });

  it('groups interleaved reasoning and output deltas into one streaming segment', () => {
    const grouped = groupTraceSteps(stepsFor([
      AgentRunEventType.ReasoningDeltaProduced,
      AgentRunEventType.OutputDeltaProduced,
      AgentRunEventType.ReasoningDeltaProduced,
    ]));
    assert.equal(grouped.length, 1);
    assert.equal(grouped[0].kind, 'group');
    assert.deepEqual(grouped[0].steps.map((step) => step.type), [
      AgentRunEventType.ReasoningDeltaProduced,
      AgentRunEventType.OutputDeltaProduced,
      AgentRunEventType.ReasoningDeltaProduced,
    ]);
  });

  it('hides generic tool request markers even when they have an informational message', () => {
    const marker = projectEventToStep(baseEvent({
      type: AgentRunEventType.ToolCallRequested,
      message: 'Model requested 3 tool calls.',
    }));
    const named = projectEventToStep(baseEvent({
      type: AgentRunEventType.ToolCallRequested,
      sequence: 2,
      data: { toolName: 'search' },
    }));
    const grouped = groupTraceSteps([marker, named]);
    assert.deepEqual(grouped.flatMap((item) => item.steps), [named]);
  });

  it('leaves a lone output step and non-collapsible repeats untouched', () => {
    const grouped = groupTraceSteps(stepsFor([
      AgentRunEventType.OutputDeltaProduced,
      AgentRunEventType.ToolCallCompleted,
      AgentRunEventType.ToolCallCompleted,
    ]));
    assert.deepEqual(grouped.map((item) => item.kind), ['single', 'single', 'single']);
  });

  it('combines a tool start and completion into one row while preserving both payloads', () => {
    const started = projectEventToStep(baseEvent({
      type: AgentRunEventType.ToolCallStarted,
      sequence: 4,
      data: { toolCallId: 'call-1', toolName: 'search', arguments: { query: 'Ada' } },
    }));
    const completed = projectEventToStep(baseEvent({
      type: AgentRunEventType.ToolCallCompleted,
      sequence: 9,
      data: { toolCallId: 'call-1', toolName: 'search', isError: false, result: '3 results' },
    }));
    const grouped = groupTraceSteps([started, completed]);

    assert.equal(grouped.length, 1);
    assert.equal(grouped[0].kind, 'tool');
    assert.deepEqual(grouped[0].steps, [started, completed]);
    assert.deepEqual(grouped[0].steps[0].event.data.arguments, { query: 'Ada' });
    assert.equal(grouped[0].steps[1].event.data.result, '3 results');
  });

  it('returns an empty list for no steps', () => {
    assert.deepEqual(groupTraceSteps([]), []);
  });
});

describe('background action events', () => {
  const cases = [
    ['BackgroundActionRequested', 'Background action requested: send_email', 'info'],
    ['BackgroundActionApproved', 'Background action approved: send_email', 'info'],
    ['BackgroundActionRejected', 'Background action denied: send_email', 'denied'],
    ['BackgroundActionStarted', 'Background action started: send_email', 'progress'],
    ['BackgroundActionSucceeded', 'Background action succeeded: send_email', 'success'],
    ['BackgroundActionFailed', 'Background action failed: send_email', 'failure'],
    ['BackgroundActionCancelled', 'Background action cancelled: send_email', 'cancelled'],
    ['BackgroundActionExpired', 'Background action expired: send_email', 'info'],
    ['BackgroundActionProgress', 'Background action progress: send_email', 'progress'],
  ];

  for (const [type, title, outcome] of cases) {
    it(`projects ${type} with a readable title and the ${outcome} outcome`, () => {
      assert.equal(AgentRunEventType[type], type);
      const step = projectEventToStep(baseEvent({ type, data: { actionId: 'bga_x', toolName: 'send_email' } }));
      assert.equal(step.title, title);
      assert.equal(step.outcome, outcome);
    });
  }

  it('titles an event without a tool name generically', () => {
    assert.equal(
      projectEventToStep(baseEvent({ type: AgentRunEventType.BackgroundActionStarted })).title,
      'Background action started',
    );
  });

  it('keeps a run completed when background events arrive after its end', () => {
    let trace = createEmptyTrace('run-1');
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunCompleted, sequence: 5 }));
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.BackgroundActionApproved, sequence: 6, data: { toolName: 'send_email' } }));
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.BackgroundActionSucceeded, sequence: 7, data: { toolName: 'send_email' } }));
    assert.equal(trace.state, 'completed');
    assert.equal(trace.steps.length, 3);
    assert.equal(trace.lastSequence, 7);
  });
});

describe('hook events', () => {
  const data = {
    hookName: 'notify', scope: 'agent', triggerEventType: 'RunCompleted', actionType: 'ExecuteTool', target: 'send_slack', durationMs: 42,
  };

  it('titles each hook event with the hook name and maps the outcome', () => {
    const started = projectEventToStep(baseEvent({ type: 'HookStarted', data }));
    const completed = projectEventToStep(baseEvent({ type: 'HookCompleted', data: { ...data, outcome: 'completed' } }));
    const failed = projectEventToStep(baseEvent({ type: 'HookFailed', data: { ...data, outcome: 'failed', error: 'Tool refused' } }));
    assert.equal(started.title, 'Hook started: notify');
    assert.equal(completed.title, 'Hook completed: notify');
    assert.equal(failed.title, 'Hook failed: notify');
    assert.equal(started.outcome, 'info');
    assert.equal(completed.outcome, 'success');
    // A failing hook only skips, so it is a warning and not a failure.
    assert.equal(failed.outcome, 'warning');
  });

  it('shows what ran, what triggered it, how long it took and the safe error', () => {
    const failed = projectEventToStep(baseEvent({ type: 'HookFailed', data: { ...data, outcome: 'failed', error: 'Tool refused' } }));
    assert.equal(failed.detail, 'ExecuteTool send_slack · on RunCompleted · 42 ms · Tool refused');
  });

  it('falls back to the runtime message and a generic title without data', () => {
    const step = projectEventToStep(baseEvent({ type: 'HookCompleted', message: 'Hook completed.' }));
    assert.equal(step.title, 'Hook completed');
    assert.equal(step.detail, 'Hook completed.');
  });

  it('keeps a run completed when hook events arrive after its end', () => {
    let trace = createEmptyTrace('run-1');
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.RunCompleted, sequence: 5 }));
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.HookStarted, sequence: 6, data }));
    trace = reduceTraceEvent(trace, baseEvent({ type: AgentRunEventType.HookFailed, sequence: 7, data: { ...data, error: 'x' } }));
    assert.equal(trace.state, 'completed');
    assert.equal(trace.steps.length, 3);
  });
});

describe('ApprovalDecided steps', () => {
  const decided = (data, extra = {}) => projectEventToStep(baseEvent({
    type: AgentRunEventType.ApprovalDecided,
    message: 'Tool call call-1 approved.',
    data,
    ...extra,
  }));

  it('titles an approval as granted, with who decided it and no raw type name', () => {
    const step = decided({ toolCallId: 'call-1', decision: 'approved', decidedBy: 'ada', reason: null });
    assert.equal(step.title, 'Approval granted');
    assert.equal(step.detail, 'Approved by ada');
    assert.equal(step.outcome, 'success');
    assert.equal(step.toolCallId, 'call-1');
    assert.notEqual(step.title, AgentRunEventType.ApprovalDecided);
  });

  it('titles a rejection with its reason and shows it as a denial', () => {
    const step = decided({ toolCallId: 'call-1', decision: 'rejected', decidedBy: 'ada', reason: 'Too risky' });
    assert.equal(step.title, 'Approval rejected');
    assert.equal(step.detail, 'Rejected by ada. Reason: Too risky');
    assert.equal(step.outcome, 'denied');
  });

  it('never prints a raw user id as the person who decided', () => {
    const step = decided({ decision: 'approved', decidedBy: '01a2191d-7f0e-4c11-9d7e-2f4d9a1b3c55' });
    assert.equal(step.detail, 'Approved');
  });

  it('survives an event with no data', () => {
    const step = decided(undefined);
    assert.equal(step.title, 'Approval decided');
    assert.equal(step.detail, 'Decided');
    assert.equal(step.outcome, 'info');
  });
});
