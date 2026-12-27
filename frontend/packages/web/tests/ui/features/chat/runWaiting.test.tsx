import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { AgentActionGroupView, groupTimelineActions } from '../../../../dist/features/chat/AgentActionGroupView.js';
import { AgentActivityView } from '../../../../dist/features/chat/AgentActivityView.js';
import { DelegationView } from '../../../../dist/features/chat/DelegationView.js';
import { reconstructHistory, type RawHistoryMessage } from '../../../../dist/features/chat/reconstructHistory.js';
import { mergeAdjacentTimelineText, reduceRunEvent } from '../../../../dist/features/chat/runEventReducer.js';
import {
  findAskingRunIds,
  findDelegationWait,
  findGroupsAwaitingAnswer,
  findRunWait,
} from '../../../../dist/features/chat/runWaiting.js';
import { normalizeAgentRunEvent } from '../../../../dist/utils/normalizeRunEvent.js';
import { AgentRunEventType, type AgentRunEvent, type ChatMessage, type ChatTimelineItem } from '../../../../dist/types/index.js';
import { answered, asked, runEvent, started } from './userQuestionFixtures';
import delegated from './userQuestionWire/delegated.json';

const empty = (): ChatMessage => ({ id: 'reply', role: 'assistant', content: '', runId: 'run-1', toolCalls: [], timeline: [] });
const replay = (events: AgentRunEvent[], from: ChatMessage = empty()) => events.reduce(reduceRunEvent, from);
const runStarted = runEvent(1, AgentRunEventType.RunStarted);

/** What the chat screen hands to each group of a message. */
function Groups({ message, isLive = false }: { message: ChatMessage; isLive?: boolean }) {
  const timeline = mergeAdjacentTimelineText(message.timeline ?? []);
  const entries = groupTimelineActions(timeline);
  const toolCalls = message.toolCalls ?? [];
  const askingRunIds = findAskingRunIds(timeline);
  const runWait = findRunWait(toolCalls, askingRunIds);
  const waiting = findGroupsAwaitingAnswer(entries);
  return (
    <>
      {entries.map((entry, index) => (entry.kind === 'action-group' ? (
        <AgentActionGroupView
          key={entry.id}
          items={entry.items}
          isActive={isLive && index === entries.length - 1}
          isLive={isLive}
          awaitingAnswer={waiting.has(entry.id)}
          askingRunIds={askingRunIds}
          runWait={runWait}
          toolCalls={toolCalls}
          onApproveTool={vi.fn()}
        />
      ) : null))}
    </>
  );
}

const groupTags = (container: HTMLElement) => Array.from(container.querySelectorAll('.action-group')).map(
  (group) => group.querySelector('.ant-collapse-header .lari-status-tag')?.textContent,
);
const specialistTags = (container: HTMLElement) => Array.from(container.querySelectorAll('.delegation-card')).map(
  (card) => card.querySelector('.ant-collapse-header .lari-status-tag')?.textContent,
);

describe('a run that waits for an answer', () => {
  it('says so on the steps before the question, and no longer once answered', () => {
    const pending = replay([runStarted, started(2), asked(3)]);
    const view = render(<Groups message={pending} isLive />);

    expect(groupTags(view.container)).toEqual(['Waiting for your answer']);
    const group = view.container.querySelector('.action-group')!;
    expect(group).toHaveClass('action-group--awaiting_input');
    expect(group.querySelector('.lari-status-tag')).toHaveAttribute('data-tone', 'warning');

    view.rerender(<Groups message={replay([answered(4)], pending)} isLive />);
    expect(groupTags(view.container)).toEqual(['Complete']);
  });

  it('marks only the latest group before the question', () => {
    const message = replay([
      runStarted,
      runEvent(2, AgentRunEventType.OutputDeltaProduced, 'Let me check.'),
      runEvent(3, AgentRunEventType.ToolCallStarted, { toolCallId: 'read-1', toolName: 'read_file', arguments: {} }),
      runEvent(4, AgentRunEventType.ToolCallCompleted, { toolCallId: 'read-1', toolName: 'read_file', result: 'ok' }),
      runEvent(5, AgentRunEventType.OutputDeltaProduced, 'One thing first.'),
      started(6),
      asked(7),
    ]);
    const { container } = render(<Groups message={message} />);

    expect(groupTags(container)).toEqual(['Complete', 'Waiting for your answer']);
  });

  it('does not wait for a question that expired', () => {
    const message = replay([runStarted, started(2), asked(3, undefined, '2000-01-01T00:00:00Z')]);
    const { container } = render(<Groups message={message} />);

    expect(groupTags(container)).toEqual(['Complete']);
  });

  it('replaces the running text of the lifecycle card', () => {
    const item: ChatTimelineItem = { id: 'agent-activity', kind: 'activity', sequence: 1, content: 'Run started.', status: 'running' };
    const view = render(<AgentActivityView item={item} isStreaming runWait="awaiting_input" />);

    expect(screen.getByText('Waiting for your answer')).toBeInTheDocument();
    expect(screen.getByText('The run is paused until you answer or skip.')).toBeInTheDocument();
    expect(view.container.querySelector('.agent-activity--waiting')).not.toBeNull();
    expect(view.container.querySelector('.spin')).toBeNull();

    view.rerender(<AgentActivityView item={item} isStreaming={false} runWait="pending_approval" />);
    expect(screen.getByText('Needs approval')).toBeInTheDocument();

    view.rerender(<AgentActivityView item={{ ...item, status: 'completed' }} isStreaming={false} runWait="awaiting_input" />);
    expect(screen.getByText('Agent finished')).toBeInTheDocument();
  });

  it('says so on the specialist that asked, live and after a reload, until it finishes', () => {
    const load = (events: unknown[]) => reconstructHistory(
      delegated.pendingHistory as unknown as RawHistoryMessage[],
      events as AgentRunEvent[],
    ).find((message) => message.role === 'assistant')!;
    const waiting = load(delegated.pendingHistoryEvents);
    const view = render(<Groups message={waiting} />);

    expect(groupTags(view.container)).toEqual(['Waiting for your answer']);
    view.unmount();

    const answeredAt = delegated.liveEvents.findIndex((event) => event.type === 'UserQuestionAnswered') + 1;
    const events = delegated.liveEvents.map((payload) => normalizeAgentRunEvent(payload)!);
    const resumed = replay(events.slice(0, answeredAt), load([]));
    const live = render(<Groups message={resumed} isLive />);

    // The question card closes the group, but the specialist inside it is still at work.
    expect(groupTags(live.container)).toEqual(['Working']);
    live.unmount();

    const done = replay(events.slice(answeredAt), resumed);
    const finished = render(<Groups message={done} />);
    expect(groupTags(finished.container)).toEqual(['Complete']);
  });
});

const delegation = (sequence: number, childRunId: string, extra?: Partial<AgentRunEvent>) => runEvent(
  sequence,
  AgentRunEventType.DelegationStarted,
  { toolCallId: `delegate-${childRunId}`, childRunId, targetAgentName: childRunId },
  extra,
);
const approvalIn = (sequence: number, childRunId: string) => runEvent(
  sequence,
  AgentRunEventType.ApprovalRequested,
  { toolCallId: 'write-1', toolName: 'write_file', arguments: {} },
  { sourceRunId: childRunId, agentName: childRunId },
);

describe('a delegated specialist that waits', () => {
  it('asks for approval on its card and on the group, however deep it is', () => {
    const message = replay([
      runStarted,
      delegation(2, 'editor'),
      delegation(3, 'painter', { sourceRunId: 'editor' }),
      approvalIn(4, 'painter'),
    ]);
    const { container } = render(<Groups message={message} />);

    expect(groupTags(container)).toEqual(['Needs approval']);
    // The group opens so that the decision is on screen.
    expect(specialistTags(container)).toEqual(['Needs approval', 'Needs approval']);
    expect(container.querySelectorAll('.delegation-card--waiting')).toHaveLength(2);
  });

  it('asks for an answer on the card of the one who asked, not on its sibling', () => {
    const message = replay([
      runStarted,
      delegation(2, 'editor'),
      delegation(3, 'painter'),
      started(4, { sourceRunId: 'editor' }),
      asked(5, { sourceRunId: 'editor' }),
    ]);
    const timeline = message.timeline ?? [];
    const askingRunIds = findAskingRunIds(timeline);
    const [editor, painter] = timeline.filter((item) => item.kind === 'delegation');

    const view = render(
      <DelegationView item={editor} isStreaming toolCalls={[]} onApproveTool={vi.fn()} askingRunIds={askingRunIds} />,
    );
    expect(specialistTags(view.container)).toEqual(['Waiting for your answer']);
    view.unmount();

    const sibling = render(
      <DelegationView item={painter} isStreaming toolCalls={[]} onApproveTool={vi.fn()} askingRunIds={askingRunIds} />,
    );
    expect(specialistTags(sibling.container)).toEqual(['Working']);
  });

  it.each([
    ['approved', 'executing'],
    ['rejected', 'rejected'],
  ])('stops asking as soon as the call is %s, while the specialist goes on', (decision, callStatus) => {
    const message = replay([
      runStarted,
      delegation(2, 'editor'),
      approvalIn(3, 'editor'),
      runEvent(4, AgentRunEventType.ApprovalDecided, { toolCallId: 'write-1', decision }, { sourceRunId: 'editor' }),
    ]);
    const { container } = render(<Groups message={message} isLive />);

    expect(findRunWait(message.toolCalls ?? [], new Set())).toBeUndefined();
    expect(message.toolCalls?.find((tool) => tool.toolName === 'write_file')?.status).toBe(callStatus);
    expect(groupTags(container)).toEqual(['Working']);
    expect(screen.queryByText('Needs approval')).not.toBeInTheDocument();
  });

  it('stops asking once the delegation has ended', () => {
    const message = replay([
      runStarted,
      delegation(2, 'editor'),
      approvalIn(3, 'editor'),
      runEvent(4, AgentRunEventType.RunCancelled),
    ]);
    const item = (message.timeline ?? []).find((entry) => entry.kind === 'delegation')!;

    expect(findDelegationWait(item, message.toolCalls ?? [], new Set())).toBeUndefined();
    const { container } = render(<Groups message={message} />);
    // The cancelled run closed the delegation, so nothing is left to approve.
    expect(groupTags(container)).toEqual(['Failed']);
  });
});
