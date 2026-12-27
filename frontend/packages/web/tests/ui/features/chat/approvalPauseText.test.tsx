import React from 'react';
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ChatMessageItem } from '../../../../dist/features/chat/ChatMessageItem.js';
import { reconstructHistory } from '../../../../dist/features/chat/reconstructHistory.js';
import { AgentRunEventType, type AgentRunEvent, type ChatMessage, type ToolCall } from '../../../../dist/types/index.js';

const note = 'I am waiting for your approval before I continue.';
const call = (status: ToolCall['status']): ToolCall => ({ id: 'write-1', toolName: 'write_file', arguments: '{}', sequence: 1, status });
const answer = (over: Partial<ChatMessage>): ChatMessage => ({ id: 'reply', role: 'assistant', content: '', runId: 'run-1', ...over });

const show = (message: ChatMessage) => render(
  <ChatMessageItem
    message={message}
    isRunning={false}
    runningMessageId={undefined}
    isLastMessage
    canAct
    chatDisplayMode="default"
    userName="Ada"
    chatAgents={[]}
    selectedAgentId="automatic"
    sessionId="session-1"
    inlineThreshold={1000}
    apiFetch={vi.fn()}
    loadFullText={vi.fn()}
    onRate={vi.fn()}
    onApproveTool={vi.fn()}
    onAnswerQuestion={vi.fn()}
    onContinue={vi.fn()}
    onRetry={vi.fn()}
    onAskAgain={vi.fn()}
    onEdit={vi.fn()}
  />,
);

afterEach(cleanup);

describe('an answer paused for approval', () => {
  it('adds no note beside the card, which already says nothing runs until the decision', () => {
    show(answer({ toolCalls: [call('pending_approval')] }));
    expect(screen.queryByText(note)).toBeNull();
  });

  it('adds nothing when the model wrote text, or once the call is decided', () => {
    show(answer({ content: 'I will save it.', toolCalls: [call('pending_approval')] }));
    expect(screen.queryByText(note)).toBeNull();
    cleanup();
    show(answer({ toolCalls: [call('completed')] }));
    expect(screen.queryByText(note)).toBeNull();
  });
});

describe('a conversation reloaded while an approval is pending', () => {
  const event = (sequence: number, type: AgentRunEventType, data: Record<string, unknown>): AgentRunEvent =>
    ({ eventId: `e${sequence}`, runId: 'run-1', sequence, timestamp: '2026-01-01T00:00:00Z', type, message: '', data });

  it('has no empty message: the textless tool rounds become one answer that waits for the decision', () => {
    const stored = (id: string, role: 'user' | 'assistant', content: string) =>
      ({ id, role, content, createdAt: '2026-01-01T00:00:00Z', runId: 'run-1' });
    const messages = reconstructHistory(
      [stored('q', 'user', 'Save it'), stored('round-1', 'assistant', ''), stored('round-2', 'assistant', '')],
      [
        event(1, AgentRunEventType.ToolCallStarted, { toolCallId: 'read-1', toolName: 'read_file', arguments: '{}' }),
        event(2, AgentRunEventType.ToolCallCompleted, { toolCallId: 'read-1', toolName: 'read_file', result: 'ok' }),
        event(3, AgentRunEventType.ApprovalRequested, { toolCallId: 'write-1', toolName: 'write_file', arguments: '{}' }),
      ],
    );

    expect(messages.map((message) => message.id)).toEqual(['q', 'round-2']);
    expect(messages[1].toolCalls?.map((entry) => entry.status)).toEqual(['completed', 'pending_approval']);
    show(messages[1]);
    expect(screen.queryByText(note)).toBeNull();
  });
});
