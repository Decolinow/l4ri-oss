import { describe, expect, it } from 'vitest';
import { groupTimelineActions } from '../../../../dist/features/chat/AgentActionGroupView.js';
import { reconstructHistory } from '../../../../dist/features/chat/reconstructHistory.js';
import { reduceRunEvent } from '../../../../dist/features/chat/runEventReducer.js';
import { followedRunState } from '../../../../dist/features/approvals/approvalsApi.js';
import { createEmptyTrace, reduceTraceEvent } from '../../../../dist/features/trace/traceProjection.js';
import { AgentRunEventType, type AgentRunEvent, type ChatMessage } from '../../../../dist/types/index.js';
import { answered, answerResult, asked, completedCall, runEvent, started } from './userQuestionFixtures';

const replay = (events: AgentRunEvent[]) => reconstructHistory(
  [{ id: 'a1', role: 'assistant', content: '', createdAt: '2026-12-13T10:00:00Z', runId: 'run-1' }],
  events,
)[0];

const card = (message: ChatMessage) => message.timeline!.find((item) => item.kind === 'question')!;

describe('user question events', () => {
  it('replaces the ask call with a pending card that stays out of the activity groups', () => {
    const message = replay([started(1), asked(2)]);

    expect(message.toolCalls).toEqual([]);
    expect(message.timeline!.filter((item) => item.kind === 'tool')).toEqual([]);
    expect(card(message).question).toMatchObject({ toolCallId: 'ask-1', runId: 'run-1', status: 'pending', askedSequence: 2 });
    expect(card(message).question!.questions).toHaveLength(2);
    expect(groupTimelineActions(message.timeline!).some((entry) => entry.kind === 'timeline-item' && entry.item.kind === 'question')).toBe(true);
  });

  it.each([
    ['as an object', answerResult],
    ['as JSON text', JSON.stringify(answerResult)],
  ])('reads the chosen answers from the tool result %s', (_name, result) => {
    const message = replay([started(1), asked(2), answered(3), completedCall(4, result)]);

    expect(card(message).question).toMatchObject({
      status: 'answered',
      answers: [{ selected: ['16:9'], other: null }, { selected: ['Music'], other: '<b>a logo</b>' }],
    });
    expect(message.toolCalls).toEqual([]);
  });

  it('keeps one closed card when the events are delivered again', () => {
    const events = [started(1), asked(2), answered(3, 'dismissed')];
    const message = events.reduce(reduceRunEvent, replay(events));

    expect(message.timeline!.filter((item) => item.kind === 'question')).toHaveLength(1);
    expect(message.toolCalls).toEqual([]);
    expect(card(message).question!.status).toBe('dismissed');
  });

  it('shows the question of a delegated agent at the top level, answered on the run that asked', () => {
    const child = { sourceRunId: 'child-1', agentName: 'Editor' };
    const message = replay([
      runEvent(1, AgentRunEventType.DelegationStarted, { childRunId: 'child-1', toolCallId: 'd-1', targetAgentName: 'Editor' }),
      started(2, child),
      asked(3, child),
    ]);

    expect(card(message).question).toMatchObject({ runId: 'child-1', agentName: 'Editor', askedSequence: 3 });
    expect(message.timeline!.find((item) => item.kind === 'delegation')!.children ?? []).toEqual([]);
    const settled = reduceRunEvent(message, completedCall(4, { status: 'expired' }, child));
    expect(card(settled).question!.status).toBe('expired');
  });

  it('closes a waiting question when the run ends', () => {
    const message = replay([asked(2), runEvent(3, AgentRunEventType.RunCancelled)]);

    expect(card(message).question!.status).toBe('closed');
  });

  it('leaves a refused ask call as an ordinary failed tool card', () => {
    const message = replay([
      started(1),
      runEvent(2, AgentRunEventType.ToolCallCompleted, { toolCallId: 'ask-1', result: 'invalid_arguments', isError: true }),
    ]);

    expect(message.toolCalls![0].status).toBe('failed');
    expect(message.timeline!.some((item) => item.kind === 'question')).toBe(false);
  });

  it('shows the wait in the trace and in the followed state of an approval', () => {
    const waiting = [started(1), asked(2)].reduce(reduceTraceEvent, createEmptyTrace('run-1'));

    expect(waiting.state).toBe('awaiting-input');
    expect(waiting.steps[1]).toMatchObject({ title: 'Question asked', outcome: 'awaiting-input' });
    expect(reduceTraceEvent(waiting, answered(3)).state).toBe('streaming');
    expect(followedRunState([asked(2)], 'call-1')).toBe('asking');
    expect(followedRunState([asked(2), answered(3)], 'call-1')).toBe('continuing');
  });
});
