import React from 'react';
import { render, screen } from '@testing-library/react';
import { expect, test } from 'vitest';
import { ChatMessageItem } from '../../../../dist/features/chat/ChatMessageItem.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';

const message = { id: 'm1', role: 'assistant' as const, content: 'Hello', runId: 'r1', createdAt: '2026-01-02T00:00:00Z' };
const nothing = () => undefined;

function renderWith(enabledBackendModules: string[]) {
  const registry = new FrontendModuleRegistry([{
    id: 'rate', version: '1.0.0', label: 'Rate', navigation: [], routes: [], requiredBackendModule: 'rate',
    chatMessageActions: [{ id: 'rate', replacesAnswerRating: true, render: () => <button type="button">Module rating</button> }],
  } as never]);
  const context = { tenantId: 't', roles: [], permissions: [], enabledBackendModules };
  const props = {
    message, isRunning: false, runningMessageId: undefined, isLastMessage: true, canAct: true, chatDisplayMode: 'detailed',
    userName: 'Ana', chatAgents: [], selectedAgentId: '', sessionId: 's1', inlineThreshold: 1000,
    apiFetch: async () => new Response(), loadFullText: async () => ({}), onRate: nothing, onApproveTool: async () => undefined,
    onAnswerQuestion: async () => undefined, onContinue: nothing, onRetry: nothing, onAskAgain: nothing, onEdit: nothing,
  };
  render(
    <FrontendHostProvider value={{ context, path: '/', registry }}>
      <ChatMessageItem {...(props as never)} />
    </FrontendHostProvider>,
  );
}

test('a module that rates answers takes the place of the chat rating', () => {
  renderWith(['rate']);
  expect(screen.getByRole('button', { name: 'Module rating' })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Good answer' })).toBeNull();
});

test('with that module off, the chat keeps its own rating', () => {
  renderWith([]);
  expect(screen.getByRole('button', { name: 'Good answer' })).toBeInTheDocument();
});
