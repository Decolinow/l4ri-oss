import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { McpConnectionsSection } from '../../../../dist/features/preferences/McpConnectionsSection.js';
import { isPersonalSignIn } from '../../../../dist/features/admin-integrations/mcpOAuthResult.js';

vi.setConfig({ testTimeout: 60_000 });

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({ useAuth: () => ({ apiFetch: mocks.apiFetch }) }));

const reply = (status: number, body?: unknown) =>
  ({ ok: status >= 200 && status < 300, status, json: async () => body ?? {} }) as Response;

const mine = { serverId: 'mcp-1', serverName: 'Docs MCP', status: 'NotConnected', scopes: [], hasRefreshToken: false, requiredScopes: [] };

const originalLocation = window.location;
const assign = vi.fn();

beforeEach(() => {
  sessionStorage.clear();
  mocks.apiFetch.mockReset();
  assign.mockReset();
  Object.defineProperty(window, 'location', { configurable: true, value: { ...originalLocation, assign } });
});

afterEach(() => {
  cleanup();
  Object.defineProperty(window, 'location', { configurable: true, value: originalLocation });
});

describe('McpConnectionsSection', () => {
  test('shows nothing when the host does not offer personal connections', async () => {
    mocks.apiFetch.mockResolvedValue(reply(404));
    const { container } = render(<McpConnectionsSection />);
    await waitFor(() => expect(mocks.apiFetch).toHaveBeenCalled());
    expect(container).toBeEmptyDOMElement();
  });

  test('connects the signed-in person through the personal routes only', async () => {
    mocks.apiFetch.mockImplementation(async (url: string) => {
      if (url.endsWith('/preview')) {
        return reply(200, {
          serverName: 'Docs MCP', serverUrl: 'https://mcp.example.com/mcp', issuerHost: 'auth.example.com',
          authorizationHost: 'login.example.com', scopes: [], registration: 'dynamic',
          redirectUri: 'https://lari.example.com/oauth/mcp/callback', refreshExpected: true,
        });
      }
      if (url.endsWith('/authorize')) return reply(200, { authorizationUrl: 'https://login.example.com/authorize' });
      return reply(200, [mine]);
    });
    render(<McpConnectionsSection />);

    fireEvent.click(await screen.findByRole('button', { name: 'Connect Docs MCP' }));
    const dialog = await screen.findByRole('dialog', { name: /Review before signing in/i });
    expect(within(dialog).getByRole('note')).toHaveTextContent('Only your own runs use the account you sign in with');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Continue to sign in' }));

    await waitFor(() => expect(assign).toHaveBeenCalledWith('https://login.example.com/authorize'));
    expect(isPersonalSignIn()).toBe(true);
    expect(mocks.apiFetch.mock.calls.every(([url]) => String(url).startsWith('/api/me/mcp-connections'))).toBe(true);
  });
});
