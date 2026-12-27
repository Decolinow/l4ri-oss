import React from 'react';
import { render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { coreFrontendModules, LariApplication } from '../../../dist/app/index.js';

// The host's `chat` options reach the chat screen of a registered route (they used to reach only the not-found screen).
const received: Array<Record<string, unknown>> = [];

// The auth values are stable objects: a new one on every render would make the shell re-render without end.
const auth = vi.hoisted(() => ({
  profile: { roles: ['Administrator'], permissions: ['lari.system.configure'] },
  isLoading: false,
  apiFetch: vi.fn().mockResolvedValue({ ok: true, json: async () => [] }),
  authStatus: { tenantMode: 'MultiTenant' },
}));
vi.mock('../../../dist/app/AuthContext.js', () => ({
  AuthProvider: ({ children }: { children: React.ReactNode }) => children,
  useAuth: () => auth,
}));
vi.mock('../../../dist/pages/ChatPage/LariChat.js', () => ({
  default: (props: Record<string, unknown>) => { received.push(props); return <div>chat</div>; },
}));

afterEach(() => {
  window.history.pushState(null, '', '/');
  received.length = 0;
});

test('getRunHeaders and getReturnLink of the host reach the chat screen', async () => {
  const getRunHeaders = () => ({ 'X-Test': '1' });
  const getReturnLink = () => ({ label: 'Back to the inbox', path: '/inbox' });
  window.history.pushState(null, '', '/chat/session-1?from=inbox');
  render(<LariApplication modules={coreFrontendModules} chat={{ getRunHeaders, getReturnLink }} />);
  expect(await screen.findByText('chat')).toBeInTheDocument();
  const props = received.at(-1)!;
  expect(props.getRunHeaders).toBe(getRunHeaders);
  expect((props.returnLink as { label: string }).label).toBe('Back to the inbox');
});
