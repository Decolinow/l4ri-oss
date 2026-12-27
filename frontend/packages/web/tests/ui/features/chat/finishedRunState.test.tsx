import React from 'react';
import { render } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { AgentActionGroupView, groupTimelineActions } from '../../../../dist/features/chat/AgentActionGroupView.js';
import { reconstructHistory, type RawHistoryMessage } from '../../../../dist/features/chat/reconstructHistory.js';
import { reduceRunEvent } from '../../../../dist/features/chat/runEventReducer.js';
import { findRunWait } from '../../../../dist/features/chat/runWaiting.js';
import { AgentRunEventType, type AgentRunEvent, type ChatMessage, type ChatTimelineItem, type ToolCall } from '../../../../dist/types/index.js';
import { runEvent } from './userQuestionFixtures';

const empty = (): ChatMessage => ({ id: 'reply', role: 'assistant', content: '', runId: 'run-1', toolCalls: [], timeline: [] });
const replay = (events: AgentRunEvent[]) => events.reduce(reduceRunEvent, empty());

const child = { sourceRunId: 'child-1', parentRunId: 'run-1' };
const delegatedCall = [
  runEvent(1, AgentRunEventType.RunStarted),
  runEvent(2, AgentRunEventType.DelegationStarted, { childRunId: 'child-1', agentName: 'Editor', task: 'Save it' }),
  runEvent(3, AgentRunEventType.ToolCallStarted, { toolCallId: 'write-1', toolName: 'write_file' }, child),
  runEvent(4, AgentRunEventType.ApprovalRequested, { toolCallId: 'write-1', toolName: 'write_file', arguments: '{}' }, child),
];
const statusOf = (message: ChatMessage) => message.toolCalls?.find((call) => call.id === 'write-1' || call.toolName === 'write_file')?.status;

describe('a rejected call of a delegated specialist', () => {
  it('reads rejected once its delegation ends cancelled, even when no event resolved the call itself', () => {
    const message = replay([
      ...delegatedCall,
      runEvent(5, AgentRunEventType.DelegationCompleted, { childRunId: 'child-1', status: 'Cancelled' }),
      runEvent(6, AgentRunEventType.RunCompleted),
    ]);

    expect(findRunWait(message.toolCalls ?? [], new Set())).toBeUndefined();
    expect(['rejected', 'cancelled']).toContain(statusOf(message));
  });

  it('reads rejected from the decision and the projected result', () => {
    const message = replay([
      ...delegatedCall,
      runEvent(5, AgentRunEventType.ApprovalDecided, { toolCallId: 'write-1', decision: 'rejected' }, child),
      runEvent(6, AgentRunEventType.ToolCallCompleted, { toolCallId: 'write-1', rejected: true, reason: 'Not now' }, child),
      runEvent(7, AgentRunEventType.DelegationCompleted, { childRunId: 'child-1', status: 'Cancelled' }),
    ]);

    expect(statusOf(message)).toBe('rejected');
    expect(message.timeline?.find((item) => item.kind === 'delegation')?.status).toBe('rejected');
  });

  it('leaves no call waiting in the history of a run that finished without a resolution', () => {
    const history: RawHistoryMessage[] = [{ role: 'assistant', content: 'Nothing was saved.', runId: 'run-1' } as RawHistoryMessage];
    const restored = reconstructHistory(history, [...delegatedCall, runEvent(5, AgentRunEventType.RunCompleted)]);
    const calls = restored.flatMap((message) => message.toolCalls ?? []);

    expect(calls.some((call) => call.status === 'pending_approval')).toBe(false);
  });
});

const groups = (items: ChatTimelineItem[], toolCalls: ToolCall[], isLive: boolean) => {
  const { container } = render(<>{groupTimelineActions(items).map((entry) => (entry.kind === 'action-group' ? (
    <AgentActionGroupView key={entry.id} items={entry.items} toolCalls={toolCalls} isActive={false} isLive={isLive} onApproveTool={vi.fn()} />
  ) : null))}</>);
  return container.querySelector('.action-group .ant-collapse-header')?.textContent ?? '';
};

const toolItem = { id: 't1', kind: 'tool', toolCallId: 'call-1', sequence: 2 } as ChatTimelineItem;
const searched: ToolCall = {
  id: 'call-1', toolName: 'search_memory', annotation: 'Searching memories', arguments: '{}', sequence: 2, status: 'completed',
};

describe('the header of a group of steps', () => {
  it('does not keep wording a finished step as work going on', () => {
    const header = groups([toolItem], [searched], false);

    expect(header).not.toContain('Searching memories');
    expect(header).toContain('Searched memories');
  });

  it('names an attached file, not the folder it was uploaded to', () => {
    const header = groups([toolItem], [{ ...searched, toolName: 'read_file', annotation: 'Read {{path}}', arguments: '{"path":"uploads/notes.txt"}' }], false);

    expect(header).toContain('Read notes.txt');
    expect(header).not.toContain('uploads/');
  });

  it('names a file tool in a sentence, not by its technical name', () => {
    const header = groups([toolItem], [{ ...searched, toolName: 'read_file', annotation: undefined }], false);

    expect(header).toContain('Read a file');
    expect(header).not.toContain('read file');
  });

  it('is not complete while the answer that follows it still streams', () => {
    const { container } = render(
      <AgentActionGroupView items={[toolItem]} toolCalls={[searched]} isActive={false} isLive answering onApproveTool={vi.fn()} />,
    );

    expect(container.querySelector('.action-group .ant-collapse-header')?.textContent).toContain('Working');
  });
});

describe('a run that ended on a refusal', () => {
  it('says the person stopped it, not that the agent finished', () => {
    const message = replay([
      ...delegatedCall,
      runEvent(5, AgentRunEventType.DelegationCompleted, { childRunId: 'child-1', status: 'Cancelled' }),
      runEvent(6, AgentRunEventType.RunCompleted),
    ]);
    const activity = message.timeline?.find((item) => item.kind === 'activity');
    expect(activity?.status).toBe('rejected');
    expect(activity?.content).toBe('Nothing was run for the refused action.');
  });
});
