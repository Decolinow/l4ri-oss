import React from 'react';
import { render, waitFor } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { coreFrontendModule } from '../../../../dist/app/frontend/coreFrontendModule.js';

// The host's `chat.getRunHeaders` reaches the chat screen the shell mounts.
const received: Array<Record<string, unknown>> = [];

vi.mock('../../../../dist/pages/ChatPage/LariChat.js', () => ({
  default: (props: Record<string, unknown>) => { received.push(props); return null; },
}));
vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ profile: { roles: [], permissions: [] }, apiFetch: vi.fn() }),
}));

const context = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };

test('passes getRunHeaders from the host chat options to the chat', async () => {
  const getRunHeaders = () => ({ 'X-Lari-Brand-Id': 'brand-1' });
  const route = coreFrontendModule.routes.find((candidate) => candidate.id === 'workspace-chat')!;
  const Screen = route.screen;
  render(
    <FrontendHostProvider value={{ context, path: '/', chat: { getRunHeaders } }}>
      <Screen context={context} params={{}} navigate={() => undefined} />
    </FrontendHostProvider>,
  );
  // The chat is downloaded on demand, so it arrives after the first draw.
  await waitFor(() => expect(received.at(-1)?.getRunHeaders).toBe(getRunHeaders));
});

test('passes nothing when the host sets no chat options', async () => {
  received.length = 0;
  const route = coreFrontendModule.routes.find((candidate) => candidate.id === 'workspace-chat')!;
  const Screen = route.screen;
  render(
    <FrontendHostProvider value={{ context, path: '/' }}>
      <Screen context={context} params={{}} navigate={() => undefined} />
    </FrontendHostProvider>,
  );
  await waitFor(() => expect(received.length).toBeGreaterThan(0));
  expect(received.at(-1)?.getRunHeaders).toBeUndefined();
});

// FLOW-04: a conversation opened from the approvals inbox (`?from=approvals`) offers the way back.
async function renderChatAt(url: string, host: Record<string, unknown> = {}, sessionId = 'session-1') {
  window.history.pushState(null, '', url);
  received.length = 0;
  const route = coreFrontendModule.routes.find((candidate) => candidate.id === 'workspace-chat-session')!;
  const Screen = route.screen;
  const navigate = vi.fn();
  render(
    <FrontendHostProvider value={{ context, path: '/chat/session-1', ...host }}>
      <Screen context={context} params={{ sessionId }} navigate={navigate} />
    </FrontendHostProvider>,
  );
  await waitFor(() => expect(received.length).toBeGreaterThan(0));
  return { navigate, link: received.at(-1)?.returnLink as { label: string; onClick: () => void } | undefined };
}

test('has no return link when the address does not say where it came from', async () => {
  expect((await renderChatAt('/chat/session-1')).link).toBeUndefined();
  expect((await renderChatAt('/chat/session-1?from=Not%20a%20word')).link).toBeUndefined();
});

test('the host names the return link, with its own label and path', async () => {
  const getReturnLink = vi.fn((origin: string) => ({ label: `Back to To approve (7) from ${origin}`, path: '/studio/approvals' }));
  const { link, navigate } = await renderChatAt('/chat/session-1?from=approvals', { chat: { getReturnLink } });
  expect(getReturnLink).toHaveBeenCalledWith('approvals');
  expect(link?.label).toBe('Back to To approve (7) from approvals');
  link?.onClick();
  expect(navigate).toHaveBeenCalledWith('/studio/approvals');
});

test('falls back to the Approvals screen when the host names none and the screen is registered', async () => {
  const registry = { resolveRoute: (path: string) => (path === '/approvals' ? { route: {}, params: {} } : null) };
  const { link, navigate } = await renderChatAt('/chat/session-1?from=approvals', { registry });
  expect(link?.label).toBe('Back to Approvals');
  link?.onClick();
  expect(navigate).toHaveBeenCalledWith('/approvals');
  // Not registered (a user without the permission): no link rather than a dead one.
  expect((await renderChatAt('/chat/session-1?from=approvals', { registry: { resolveRoute: () => null } })).link).toBeUndefined();
  // An origin nobody knows: nothing.
  expect((await renderChatAt('/chat/session-1?from=elsewhere', { registry })).link).toBeUndefined();
});
