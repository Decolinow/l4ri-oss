import React from 'react';
import { cleanup, render } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ChatMessageItem } from '../../../../dist/features/chat/ChatMessageItem.js';
import type { ChatMessage } from '../../../../dist/types/index.js';

const reason = 'The daily spending ceiling of the brand is R$ 0,01.';

const message: ChatMessage = {
  id: 'reply',
  role: 'assistant',
  content: reason,
  runId: 'run-1',
  status: 'failed',
  failureReason: reason,
  toolCalls: [],
  timeline: [
    { id: 'agent-activity', kind: 'activity', sequence: 1, content: reason, status: 'failed' },
    { id: 'content-2', kind: 'content', sequence: 2, content: reason },
  ],
};

afterEach(cleanup);

describe('a refused run that did no work', () => {
  it.each(['default', 'debug'] as const)('gives the reason once (%s)', (chatDisplayMode) => {
    const { container } = render(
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
        onApproveTool={vi.fn()}
        onAnswerQuestion={vi.fn()}
        onContinue={vi.fn()}
        onRetry={vi.fn()}
        onAskAgain={vi.fn()}
        onEdit={vi.fn()}
      />,
    );
    expect(container.textContent?.split(reason).length).toBe(2);
  });
});
