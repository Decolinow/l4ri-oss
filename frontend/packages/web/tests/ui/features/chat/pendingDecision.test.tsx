import React from 'react';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ChatMessageItem } from '../../../../dist/features/chat/ChatMessageItem.js';
import type { ChatMessage, ToolCall } from '../../../../dist/types/index.js';

const pending: ToolCall = {
  id: 'child-2:call-1',
  toolName: 'generate_image',
  arguments: '{"count":1}',
  sequence: 3,
  status: 'pending_approval',
};

const message: ChatMessage = {
  id: 'reply',
  role: 'assistant',
  content: '',
  runId: 'run-1',
  toolCalls: [pending],
  timeline: [{
    id: 'delegation-1', kind: 'delegation', sequence: 1, runId: 'child-1', agentName: 'Director', status: 'running',
    children: [{
      id: 'delegation-2', kind: 'delegation', sequence: 2, runId: 'child-2', agentName: 'Studio', status: 'running',
      children: [{ id: 'tool-1', kind: 'tool', sequence: 3, toolCallId: pending.id }],
    }],
  }],
};

const show = (chatDisplayMode: 'default' | 'debug', onApproveTool = vi.fn()) => render(
  <ChatMessageItem
    message={message}
    isRunning={false}
    runningMessageId={undefined}
    isLastMessage
    canAct
    chatDisplayMode={chatDisplayMode}
    userName="Ada"
    chatAgents={[]}
    selectedAgentId="automatic"
    sessionId="session-1"
    inlineThreshold={1000}
    apiFetch={vi.fn()}
    loadFullText={vi.fn()}
    onRate={vi.fn()}
    onApproveTool={onApproveTool}
    onAnswerQuestion={vi.fn()}
    onContinue={vi.fn()}
    onRetry={vi.fn()}
    onAskAgain={vi.fn()}
    onEdit={vi.fn()}
  />,
);

afterEach(cleanup);

describe('a decision asked for by a specialist', () => {
  it.each(['default', 'debug'] as const)('is drawn once, outside every card (%s)', (mode) => {
    const onApproveTool = vi.fn();
    const { container } = show(mode, onApproveTool);

    const card = screen.getByRole('region', { name: 'Your decision' });
    expect(card.closest('.ant-collapse, .delegation-card, .action-group')).toBeNull();
    expect(card.querySelector('.ant-collapse .approval')).toBeNull();
    expect(screen.getAllByRole('button', { name: 'Approve' })).toHaveLength(1);
    expect(container.querySelector('.delegation-card .approval')).toBeNull();

    // The title is what will happen, and the waiting sentence is not repeated under it.
    expect(within(card).getByRole('heading', { level: 3 }).textContent).not.toBe('Your decision');
    expect(card.querySelector('.approval__sentence')).toBeNull();

    fireEvent.click(within(card).getByRole('button', { name: 'Approve' }));
    expect(onApproveTool).toHaveBeenCalledWith(message, pending, true, undefined);
  });
});
