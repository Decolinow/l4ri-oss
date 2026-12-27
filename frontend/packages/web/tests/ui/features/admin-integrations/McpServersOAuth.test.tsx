import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import IntegrationsAdminPanel from '../../../../dist/features/admin-integrations/IntegrationsAdminPanel.js';
import McpOAuthCallbackPage from '../../../../dist/features/admin-integrations/McpOAuthCallbackPage.js';
import { OAuthStatusChip } from '../../../../dist/features/admin-integrations/McpOAuth.js';
import { peekMcpOAuthResult } from '../../../../dist/features/admin-integrations/mcpOAuthResult.js';

vi.setConfig({ testTimeout: 60_000 });

function jsonResponse(body: unknown, ok = true, status = 200) {
  return { ok, status, headers: new Headers(), json: async () => body } as Response;
}

const baseStatus = {
  serverId: 'mcp-oauth',
  serverName: 'Docs MCP',
  scopes: ['read'],
  hasRefreshToken: true,
  requiredScopes: [] as string[],
};

const oauthServer = {
  id: 'mcp-oauth',
  tenantId: 'default',
  name: 'Docs MCP',
  command: '',
  arguments: '',
  transport: 'http',
  url: 'https://mcp.example.com/mcp',
  oauth: { clientId: null, clientSecretKey: null, scopes: 'read', registration: 'auto' },
  oauthStatus: { ...baseStatus, status: 'NotConnected', scopes: [] },
  isEnabled: true,
  tools: [],
  status: 'NotDiscovered',
  lastError: null,
  lastDiscoveredAt: null,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

const preview = {
  serverName: 'Docs MCP',
  serverUrl: 'https://mcp.example.com/mcp',
  issuer: 'https://auth.example.com',
  issuerHost: 'auth.example.com',
  authorizationHost: 'login.example.com',
  scopes: ['read', 'write'],
  registration: 'dynamic',
  redirectUri: 'https://lari.example.com/oauth/mcp/callback',
  refreshExpected: true,
};

describe('McpServers OAuth sign-in', () => {
  const originalFetch = global.fetch;
  const originalLocation = window.location;
  let assign: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    assign = vi.fn();
    Object.defineProperty(window, 'location', {
      configurable: true,
      value: { ...originalLocation, assign, search: '', pathname: '/admin/integrations', href: 'http://localhost/admin/integrations' },
    });
  });

  afterEach(() => {
    global.fetch = originalFetch;
    Object.defineProperty(window, 'location', { configurable: true, value: originalLocation });
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch({
    servers = [oauthServer] as unknown[],
    oauthEnabled = true,
    record = (_method: string, _url: string, _body?: unknown) => undefined,
    authorizationUrl = 'https://login.example.com/authorize?state=abc',
  } = {}) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      const body = init?.body ? JSON.parse(String(init.body)) : undefined;
      if (url.includes('/api/auth/status')) {
        return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true });
      }
      if (url.endsWith('/api/admin/integrations/api-tools')) return jsonResponse([]);
      if (method === 'GET' && url.endsWith('/api/admin/integrations/mcp-servers')) return jsonResponse(servers);
      if (url.endsWith('/api/admin/secrets')) return jsonResponse(['client-secret']);
      if (url.endsWith('/api/admin/system/status')) return jsonResponse({ host: { mcp: { allowedHostCount: 1, allowedHosts: ['mcp.example.com'], oauthEnabled } } });
      record(method, url, body);
      if (url.endsWith('/oauth/preview')) return jsonResponse(preview);
      if (url.endsWith('/oauth/authorize')) {
        return jsonResponse({ authorizationUrl, attemptId: 'attempt-1', expiresAt: '2026-01-01T00:10:00Z' });
      }
      if (url.endsWith('/oauth/disconnect')) return jsonResponse({ ...baseStatus, status: 'NotConnected', scopes: [] });
      if (url.endsWith('/oauth/callback')) return jsonResponse({ ...baseStatus, status: 'Connected' });
      if (method === 'POST' && url.endsWith('/api/admin/integrations/mcp-servers')) {
        return jsonResponse({ ...oauthServer, ...body, id: 'mcp-new', oauth: body.oauth ? { ...body.oauth, registration: 'auto' } : null });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  async function openMcpTab(onNotice: (message: string) => void = () => undefined, onError: (message: string | null) => void = () => undefined) {
    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={onNotice} onError={onError} />
      </AuthProvider>
    );
    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
  }

  async function chooseHttp() {
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Transport' }));
    fireEvent.click(await screen.findByRole('option', { name: 'HTTP (Streamable HTTP)' }));
  }

  it('offers the OAuth sign-in only when the host enabled it', async () => {
    global.fetch = mockFetch({ servers: [], oauthEnabled: false }) as unknown as typeof fetch;
    await openMcpTab();
    fireEvent.click(await screen.findByRole('button', { name: /New MCP/i }));
    await chooseHttp();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication type' }));
    expect(await screen.findByRole('option', { name: 'API key header' })).toBeInTheDocument();
    expect(screen.queryByRole('option', { name: 'OAuth sign-in' })).toBeNull();
  });

  it('offers the OAuth sign-in and saves it without an authentication member', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({ servers: [], record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;
    await openMcpTab();
    fireEvent.click(await screen.findByRole('button', { name: /New MCP/i }));
    await chooseHttp();
    fireEvent.change(screen.getByPlaceholderText('Filesystem MCP'), { target: { value: 'Docs MCP' } });
    fireEvent.change(screen.getByLabelText('URL'), { target: { value: 'https://mcp.example.com/mcp' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication type' }));
    fireEvent.click(await screen.findByRole('option', { name: 'OAuth sign-in' }));
    fireEvent.change(await screen.findByLabelText('OAuth scopes'), { target: { value: 'read write' } });
    expect(screen.getByText('Save the server to connect it.')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    const saved = calls.find((call) => call.method === 'POST')!.body as Record<string, unknown>;
    // The shared connection is the default and is not named for a new server.
    expect(saved.oauth).toEqual({ scopes: 'read write' });
    expect('authentication' in saved).toBe(false);
  });

  it('saves a server where each user connects their own account', async () => {
    const calls: Array<{ method: string; body?: unknown }> = [];
    global.fetch = mockFetch({ servers: [], record: (method, _url, body) => calls.push({ method, body }) }) as unknown as typeof fetch;
    await openMcpTab();
    fireEvent.click(await screen.findByRole('button', { name: /New MCP/i }));
    await chooseHttp();
    fireEvent.change(screen.getByPlaceholderText('Filesystem MCP'), { target: { value: 'Docs MCP' } });
    fireEvent.change(screen.getByLabelText('URL'), { target: { value: 'https://mcp.example.com/mcp' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication type' }));
    fireEvent.click(await screen.findByRole('option', { name: 'OAuth sign-in' }));
    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'OAuth connection mode' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Each user connects their own account' }));
    fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    await waitFor(() => expect(calls.some((call) => call.method === 'POST')).toBe(true));
    expect((calls.find((call) => call.method === 'POST')!.body as { oauth: unknown }).oauth).toEqual({ connectionMode: 'user' });
  });

  it('shows the review dialog with hosts and scopes before the browser leaves, and only Continue redirects', async () => {
    const calls: string[] = [];
    global.fetch = mockFetch({ record: (method, url) => calls.push(`${method} ${url}`) }) as unknown as typeof fetch;
    await openMcpTab();
    expect(await screen.findByText('Not connected')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Connect Docs MCP' }));
    const dialog = await screen.findByRole('dialog', { name: /Review before signing in/i });
    expect(within(dialog).getByText('auth.example.com')).toBeInTheDocument();
    expect(within(dialog).getByText('login.example.com')).toBeInTheDocument();
    expect(within(dialog).getByRole('note')).toHaveTextContent('Everyone in this organization uses the account you sign in with');
    expect(within(dialog).getByText('read write')).toBeInTheDocument();
    expect(within(dialog).getByText('https://lari.example.com/oauth/mcp/callback')).toBeInTheDocument();
    expect(assign).not.toHaveBeenCalled();
    expect(calls.some((call) => call.endsWith('/oauth/authorize'))).toBe(false);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /Review before signing in/i })).toBeNull());
    expect(assign).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: 'Connect Docs MCP' }));
    const again = await screen.findByRole('dialog', { name: /Review before signing in/i });
    fireEvent.click(within(again).getByRole('button', { name: 'Continue to sign in' }));
    await waitFor(() => expect(assign).toHaveBeenCalledWith('https://login.example.com/authorize?state=abc'));
  });

  it.each(['javascript:alert(1)', 'data:text/html;base64,PHNjcmlwdD4=', 'http://login.example.com/authorize', 'not a url'])(
    'does not navigate to the authorization address %s that is not https',
    async (authorizationUrl) => {
      global.fetch = mockFetch({ authorizationUrl }) as unknown as typeof fetch;
      const errors: Array<string | null> = [];
      await openMcpTab(undefined, (message) => errors.push(message));
      expect(await screen.findByText('Not connected')).toBeInTheDocument();

      fireEvent.click(screen.getByRole('button', { name: 'Connect Docs MCP' }));
      const dialog = await screen.findByRole('dialog', { name: /Review before signing in/i });
      fireEvent.click(within(dialog).getByRole('button', { name: 'Continue to sign in' }));

      await waitFor(() => expect(errors.some((message) => message && /sign-in address/i.test(message))).toBe(true));
      expect(assign).not.toHaveBeenCalled();
    }
  );

  it('asks for confirmation before it disconnects', async () => {
    const calls: string[] = [];
    const connected = { ...oauthServer, oauthStatus: { ...baseStatus, status: 'Connected', issuerHost: 'auth.example.com', accessTokenExpiresAt: '2026-01-01T12:00:00Z' } };
    global.fetch = mockFetch({ servers: [connected], record: (method, url) => calls.push(`${method} ${url}`) }) as unknown as typeof fetch;
    const onNotice = vi.fn();
    await openMcpTab(onNotice);
    expect(await screen.findByText(/Connected until/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Reconnect Docs MCP' })).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Disconnect Docs MCP' }));
    const confirmation = await screen.findByText('The stored token is deleted and the authorization server is asked to revoke it.');
    expect(calls.some((call) => call.endsWith('/oauth/disconnect'))).toBe(false);
    const dialog = confirmation.closest('[role="dialog"], .ant-popover, .ant-popconfirm') as HTMLElement;
    fireEvent.click(within(dialog).getByRole('button', { name: 'Disconnect' }));
    await waitFor(() => expect(calls.some((call) => call.endsWith('/oauth/disconnect'))).toBe(true));
    await waitFor(() => expect(screen.getByText('Not connected')).toBeInTheDocument());
    expect(onNotice).toHaveBeenCalledWith('Docs MCP is disconnected.');
  });

  it.each([
    ['NotConnected', 'Not connected'],
    ['Connected', 'Connected until'],
    ['NeedsAuthorization', 'Needs authorization'],
    ['Failed', 'Authorization failed'],
  ] as const)('shows the %s state as text', (state, text) => {
    render(<OAuthStatusChip status={{ ...baseStatus, status: state, accessTokenExpiresAt: '2026-01-01T12:00:00Z', requiredScopes: ['write'] }} />);
    expect(screen.getByText(new RegExp(text))).toBeInTheDocument();
  });
});

describe('MCP OAuth callback page', () => {
  const originalFetch = global.fetch;
  const originalLocation = window.location;

  afterEach(() => {
    global.fetch = originalFetch;
    Object.defineProperty(window, 'location', { configurable: true, value: originalLocation });
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function arrive(search: string, callback: Response | Error) {
    const replaceState = vi.spyOn(window.history, 'replaceState');
    Object.defineProperty(window, 'location', {
      configurable: true,
      value: { ...originalLocation, search, pathname: '/oauth/mcp/callback' },
    });
    const posts: unknown[] = [];
    const urls: string[] = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) {
        return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true });
      }
      if (url.endsWith('/api/admin/integrations/mcp-servers/oauth/callback') || url.endsWith('/api/me/mcp-connections/callback')) {
        urls.push(url);
        posts.push(JSON.parse(String(init?.body)));
        if (callback instanceof Error) throw callback;
        return callback;
      }
      throw new Error(`Unexpected fetch call: ${url}`);
    }) as unknown as typeof fetch;
    return { posts, urls, replaceState };
  }

  it('posts the code once, hides it, and goes back to the panel with a message', async () => {
    const { posts, replaceState } = arrive('?code=secret-code&state=secret-state&iss=https%3A%2F%2Fauth.example.com',
      jsonResponse({ serverId: 's1', serverName: 'Docs MCP', status: 'Connected', scopes: [], hasRefreshToken: true, requiredScopes: [] }));
    const navigate = vi.fn();
    const { container } = render(
      <React.StrictMode>
        <AuthProvider>
          <McpOAuthCallbackPage navigate={navigate} />
        </AuthProvider>
      </React.StrictMode>
    );
    expect(screen.getByText('Finishing the connection')).toBeInTheDocument();
    await waitFor(() => expect(navigate).toHaveBeenCalledWith('/admin/integrations'));
    expect(posts).toEqual([{ code: 'secret-code', state: 'secret-state', iss: 'https://auth.example.com' }]);
    expect(replaceState).toHaveBeenCalled();
    expect(container.textContent).not.toContain('secret-code');
    expect(container.textContent).not.toContain('secret-state');
    expect(peekMcpOAuthResult()?.message).toBe('Docs MCP is connected.');
  });

  it('completes a personal sign-in through the personal route and goes back to Preferences', async () => {
    sessionStorage.setItem('lari.mcpOAuthPersonal', '1');
    const { urls } = arrive('?code=secret-code&state=secret-state',
      jsonResponse({ serverId: 's1', serverName: 'Docs MCP', status: 'Connected', scopes: [], hasRefreshToken: true, requiredScopes: [] }));
    const navigate = vi.fn();
    render(
      <AuthProvider>
        <McpOAuthCallbackPage navigate={navigate} />
      </AuthProvider>
    );
    await waitFor(() => expect(navigate).toHaveBeenCalledWith('/preferences'));
    expect(urls).toEqual([expect.stringContaining('/api/me/mcp-connections/callback')]);
  });

  it('shows the failure with a retry link and never renders the code or the state', async () => {
    arrive('?code=secret-code&state=secret-state', jsonResponse({ message: 'The attempt expired.' }, false, 400));
    const navigate = vi.fn();
    const { container } = render(
      <AuthProvider>
        <McpOAuthCallbackPage navigate={navigate} />
      </AuthProvider>
    );
    expect(await screen.findByText('The attempt expired.')).toBeInTheDocument();
    expect(container.textContent).not.toContain('secret-code');
    expect(container.textContent).not.toContain('secret-state');
    fireEvent.click(screen.getByRole('link', { name: 'Back to MCP servers' }));
    expect(navigate).toHaveBeenCalledWith('/admin/integrations');
  });

  it('reports the refusal of the authorization server through the API so the attempt is consumed', async () => {
    const { posts } = arrive('?error=access_denied&error_description=No&state=secret-state', jsonResponse({ message: 'Access was denied.' }, false, 400));
    render(
      <AuthProvider>
        <McpOAuthCallbackPage navigate={() => undefined} />
      </AuthProvider>
    );
    expect(await screen.findByText('Access was denied.')).toBeInTheDocument();
    expect(posts).toEqual([{ error: 'access_denied', errorDescription: 'No', state: 'secret-state' }]);
  });
});
