import React from 'react';
import { render, screen } from '@testing-library/react';
import { expect, test } from 'vitest';
import { ChatMessageActions } from '../../../../dist/features/chat/ChatMessageActions.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';

const context = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: ['rate'] };
const message = { id: 'm1', role: 'assistant' as const, content: 'Hello', runId: 'r1' };

function host(actions: unknown[], moduleExtra: Record<string, unknown> = {}) {
  const registry = new FrontendModuleRegistry([{
    id: 'rate', version: '1.0.0', label: 'Rate', navigation: [], routes: [], chatMessageActions: actions, ...moduleExtra,
  } as never]);
  return ({ children }: { children: React.ReactNode }) => (
    <FrontendHostProvider value={{ context, path: '/', registry }}>{children}</FrontendHostProvider>
  );
}

test('a module action is drawn under an assistant message and receives the message and the conversation', () => {
  const Wrapper = host([{ id: 'rate', render: (c: { message: { id: string }; sessionId: string | null }) => <button className="message__action">{`Rate ${c.message.id} in ${c.sessionId}`}</button> }]);
  render(<Wrapper><ChatMessageActions message={message} sessionId="s1" /></Wrapper>);
  expect(screen.getByRole('group', { name: 'Message actions' })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Rate m1 in s1' })).toBeInTheDocument();
});

test('actions follow roles, the visibleWhen condition and the module being active', () => {
  const Wrapper = host([
    { id: 'user-only', roles: ['user'], render: () => <span>user action</span> },
    { id: 'hidden', visibleWhen: () => false, render: () => <span>hidden action</span> },
    { id: 'shown', render: () => <span>shown action</span> },
  ]);
  render(<Wrapper><ChatMessageActions message={message} sessionId={null} /></Wrapper>);
  expect(screen.getByText('shown action')).toBeInTheDocument();
  expect(screen.queryByText('user action')).toBeNull();
  expect(screen.queryByText('hidden action')).toBeNull();
});

test('with no action, or with the module off for the tenant, nothing is drawn', () => {
  const Off = host([{ id: 'rate', render: () => <span>x</span> }], { requiredBackendModule: 'missing' });
  const { container } = render(<Off><ChatMessageActions message={message} sessionId={null} /></Off>);
  expect(container).toBeEmptyDOMElement();
  const None = host([]);
  const second = render(<None><ChatMessageActions message={message} sessionId={null} /></None>);
  expect(second.container).toBeEmptyDOMElement();
});

test('an action receives the tool calls of the answer, with their results', () => {
  const Wrapper = host([{ id: 'calls', render: (c: { message: { toolCalls?: { toolName: string; result?: string }[] } }) => <span>{c.message.toolCalls?.map((call) => `${call.toolName}=${call.result}`).join()}</span> }]);
  const toolCalls = [{ id: 't1', toolName: 'make_image', arguments: '{}', status: 'completed' as const, result: 'ok', sequence: 0 }];
  render(<Wrapper><ChatMessageActions message={{ ...message, toolCalls }} sessionId="s1" /></Wrapper>);
  expect(screen.getByText('make_image=ok')).toBeInTheDocument();
});
