import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import IntegrationsAdminPanel from '../../../../dist/features/admin-integrations/IntegrationsAdminPanel.js';

// Some flows here (tab switch + nested modal + confirm) are genuinely
// slower than Jest's 5000ms default per-test budget, independent of bugs.
vi.setConfig({ testTimeout: 60_000 });

// antd's Modal.confirm doesn't unmount a dismissed dialog immediately (it
// just becomes display:none), and an editor LariModal may still be open
// underneath a delete-confirm popup - so neither plain text queries nor
// getByRole('dialog') are reliable here. Resolve to the confirm dialog
// specifically (by its own antd class) and require it to be accessible.
async function findConfirmDialog(): Promise<HTMLElement> {
  return waitFor(() => {
    const dialog = screen
      .queryAllByRole('dialog')
      .find((element) => element.className.includes('ant-modal-confirm'));
    if (!dialog) throw new Error('No antd Modal.confirm dialog is open yet.');
    return dialog;
  });
}

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const apiTool = {
  id: 'tool-1',
  tenantId: 'default',
  name: 'Look up order',
  exposedName: 'look_up_order',
  description: 'Finds an order by id.',
  httpMethod: 'GET',
  endpointTemplate: 'https://api.example.com/orders/{{orderId}}',
  bodyTemplate: null,
  contentType: 'application/json',
  headers: {},
  parameters: [{ name: 'orderId', description: '', type: 'string', isRequired: true, defaultValue: null }],
  isEnabled: true,
  risk: 'ReadOnly',
  requiresApproval: false,
  requiredRoles: [],
  requiredPermissions: [],
  timeoutSeconds: 30,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

const mcpServer = {
  id: 'mcp-1',
  tenantId: 'default',
  name: 'Filesystem MCP',
  command: 'npx',
  arguments: '-y @modelcontextprotocol/server-filesystem',
  workingDirectory: null,
  isEnabled: true,
  tools: [],
  status: 'NotDiscovered',
  lastError: null,
  lastDiscoveredAt: null,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

describe('IntegrationsAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch({
    apiTools = [] as unknown[],
    mcpServers = [] as unknown[],
    secrets = ['orders-token', 'github-token'] as string[],
    record = () => undefined,
  }: {
    apiTools?: unknown[];
    mcpServers?: unknown[];
    secrets?: string[];
    record?: (method: string, url: string, body?: unknown) => void;
  }) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';

      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false,
          registrationEnabled: false,
          passwordRegistrationEnabled: true,
          googleAuthenticationEnabled: false,
          gitHubAuthenticationEnabled: false,
          googleConfigured: false,
          gitHubConfigured: false,
        });
      }

      if (method === 'GET' && url.endsWith('/api/admin/integrations/api-tools')) {
        return jsonResponse(apiTools);
      }
      if (method === 'GET' && url.endsWith('/api/admin/integrations/mcp-servers')) {
        return jsonResponse(mcpServers);
      }
      if (method === 'GET' && url.endsWith('/api/admin/secrets')) {
        return jsonResponse(secrets);
      }
      if (method === 'PUT' && url.includes('/api/admin/integrations/mcp-servers/')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...mcpServer, ...body });
      }
      if (method === 'PUT' && url.includes('/api/admin/integrations/api-tools/')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...apiTool, ...body });
      }

      if (method === 'POST' && url.endsWith('/api/admin/integrations/api-tools')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...apiTool, ...body, id: 'tool-new', exposedName: 'new_tool' });
      }
      if (method === 'DELETE' && url.includes('/api/admin/integrations/api-tools/')) {
        record(method, url);
        return jsonResponse({});
      }

      if (method === 'POST' && url.endsWith('/api/admin/integrations/mcp-servers')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...mcpServer, ...body, id: 'mcp-new' });
      }
      if (method === 'POST' && url.includes('/discover')) {
        record(method, url);
        return jsonResponse({
          ...mcpServer,
          status: 'Ready',
          tools: [{
            sourceName: 'read_file',
            exposedName: 'read_file',
            description: 'Reads a file.',
            inputSchema: '{}',
            parameters: [],
            isEnabled: false,
            risk: 'ReadOnly',
            requiresApproval: false,
            requiredRoles: [],
            requiredPermissions: [],
          }],
        });
      }
      if (method === 'DELETE' && url.includes('/api/admin/integrations/mcp-servers/')) {
        record(method, url);
        return jsonResponse({});
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('keeps tools of tests out of the list and of the tab count', async () => {
    global.fetch = mockFetch({ apiTools: [apiTool, { ...apiTool, id: 'tool-2', name: 'qa_probe' }] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Look up order')).toBeInTheDocument();
    expect(screen.queryByText('qa_probe')).toBeNull();
    expect(screen.getByRole('tab', { name: /API Tools/i })).toHaveTextContent('1');
  });

  it('lists API tools and switches to the MCP tab', async () => {
    global.fetch = mockFetch({ apiTools: [apiTool], mcpServers: [mcpServer] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Look up order')).toBeInTheDocument();
    expect(document.querySelector('.integration-item')).toBeNull();

    fireEvent.click(screen.getByRole('tab', { name: /MCP Servers/i }));
    expect(await screen.findByText('Filesystem MCP')).toBeInTheDocument();
    expect(screen.getByText('Not discovered').closest('.ant-tag')).not.toBeNull();
    expect(screen.queryByText('NotDiscovered')).toBeNull();
  });

  it('shows empty states for both tabs when nothing is registered', async () => {
    global.fetch = mockFetch({}) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Register an endpoint to turn it into a tool.')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: /MCP Servers/i }));
    expect(await screen.findByText('Register a stdio, HTTP or SSE server to discover its tools.')).toBeInTheDocument();
  });

  it('publishes a new GET API tool', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/Register an endpoint/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New API tool/i }));

    fireEvent.change(screen.getByPlaceholderText('Look up order'), { target: { value: 'Look up order' } });
    fireEvent.change(screen.getByPlaceholderText('When and why this tool should be used'), {
      target: { value: 'Finds an order by id.' },
    });
    fireEvent.change(screen.getByPlaceholderText('https://api.example.com/orders/{{orderId}}'), {
      target: { value: 'https://api.example.com/orders/{{orderId}}' },
    });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save API tool$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      name: 'Look up order',
      description: 'Finds an order by id.',
      endpointTemplate: 'https://api.example.com/orders/{{orderId}}',
    });
    expect(onNotice).toHaveBeenCalledWith(expect.stringContaining('published as'));
  });

  it('does not delete an API tool when the confirmation is declined', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      apiTools: [apiTool],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Look up order'));
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));

    const confirmDialog = await findConfirmDialog();
    expect(within(confirmDialog).getByText('Delete the tool Look up order?')).toBeInTheDocument();
    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    });
    expect(calls).toHaveLength(0);
  });

  it('registers a new MCP server and runs tool discovery', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/Register an endpoint/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('tab', { name: /MCP Servers/i }));
    await waitFor(() => expect(screen.getByText(/Register a stdio, HTTP or SSE server/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New MCP/i }));

    fireEvent.change(screen.getByPlaceholderText('Filesystem MCP'), { target: { value: 'Filesystem MCP' } });
    fireEvent.change(screen.getByPlaceholderText('npx'), { target: { value: 'npx' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'POST' && call.url.endsWith('mcp-servers'))).toBe(true));
    expect(onNotice).toHaveBeenCalledWith(expect.stringContaining('saved.'));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Discover tools/i }));
    });

    expect(await screen.findByText('read_file', { selector: 'strong' })).toBeInTheDocument();
    // One discovered tool reads in the singular.
    expect(onNotice).toHaveBeenCalledWith(expect.stringContaining('1 tool discovered on'));
  });

  it('deletes an MCP server only after the confirmation is accepted', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      mcpServers: [mcpServer],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('tab', { name: /MCP Servers/i });
    fireEvent.click(screen.getByRole('tab', { name: /MCP Servers/i }));
    fireEvent.click(await screen.findByText('Filesystem MCP'));

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));

    let confirmDialog = await findConfirmDialog();
    expect(within(confirmDialog).getByText('Delete the MCP server Filesystem MCP?')).toBeInTheDocument();
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
    await waitFor(() => expect(
      screen.queryAllByRole('dialog').some((element) => element.className.includes('ant-modal-confirm'))
    ).toBe(false));

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));
    confirmDialog = await findConfirmDialog();
    expect(within(confirmDialog).getByText('Delete the MCP server Filesystem MCP?')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('DELETE');
    expect(onNotice).toHaveBeenCalledWith('MCP server deleted.');
  });
  it('masks the value of a header that carries a credential', async () => {
    global.fetch = mockFetch({ record: () => undefined }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/Register an endpoint/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New API tool/i }));
    fireEvent.click(screen.getByRole('button', { name: /Header/i }));

    expect((screen.getByLabelText('Header 1 value') as HTMLInputElement).type).toBe('text');
    fireEvent.change(screen.getByLabelText('Header 1 name'), { target: { value: 'Authorization' } });
    expect((screen.getByLabelText('Header 1 value') as HTMLInputElement).type).toBe('password');
  });

  async function pick(name: string) {
    fireEvent.click(await screen.findByRole('option', { name }));
  }

  /** The text an antd Select shows for its current value. */
  function shownIn(name: string): HTMLElement {
    const box = screen.getByRole('combobox', { name }).closest('.ant-select');
    if (!box) throw new Error(`No select named ${name}`);
    return box as HTMLElement;
  }

  function renderPanel() {
    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );
  }

  it('saves a bearer credential as a secret reference and sends no value', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      apiTools: [apiTool],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication type' }));
    await pick('Bearer token');
    // The secret picker lists key names only and points to Secrets.
    expect(screen.getByRole('link', { name: /Secrets/ })).toHaveAttribute('href', '/admin/secrets');
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication secret' }));
    await pick('orders-token');

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save API tool$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].body.authentication).toEqual({
      type: 'Bearer', secretKey: 'orders-token', headerName: null, username: null,
    });
    expect(JSON.stringify(calls[0].body)).not.toMatch(/Bearer [A-Za-z0-9]/);
  });

  it('edits the activity label of an API tool and sends it with the save', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      apiTools: [{ ...apiTool, annotation: 'Looking up order ${orderId}' }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    const field = screen.getByLabelText('Activity label');
    expect(field).toHaveValue('Looking up order ${orderId}');
    expect(screen.getByText(/Shown in the chat while the tool runs/)).toBeInTheDocument();
    expect(screen.getByText(/Use \$\{parameter\} to insert an argument/)).toBeInTheDocument();
    expect(field).toHaveAttribute('maxlength', '200');

    fireEvent.change(field, { target: { value: 'Checking order ${orderId}' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save API tool$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body.annotation).toBe('Checking order ${orderId}');
  });

  it('sends an empty activity label for a new API tool without one', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    await waitFor(() => expect(screen.getByText(/Register an endpoint/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New API tool/i }));
    expect(screen.getByLabelText('Activity label')).toHaveValue('');
    fireEvent.change(screen.getByPlaceholderText('Look up order'), { target: { value: 'Look up order' } });
    fireEvent.change(screen.getByPlaceholderText('When and why this tool should be used'), { target: { value: 'Finds an order.' } });
    fireEvent.change(screen.getByPlaceholderText('https://api.example.com/orders/{{orderId}}'), {
      target: { value: 'https://api.example.com/orders/{{orderId}}' },
    });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save API tool$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body.annotation).toBe('');
  });

  it('saves the activity label of an MCP tool when the field loses focus', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    const tool = {
      sourceName: 'read_file',
      exposedName: 'read_file',
      description: 'Reads a file.',
      inputSchema: '{}',
      parameters: [],
      isEnabled: true,
      risk: 'ReadOnly',
      requiresApproval: false,
      requiredRoles: [],
      requiredPermissions: [],
      annotation: 'Reading ${path}',
    };
    global.fetch = mockFetch({
      mcpServers: [{ ...mcpServer, status: 'Ready', tools: [tool] }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    fireEvent.click(await screen.findByText('Filesystem MCP'));
    const field = await screen.findByLabelText('Activity label for read_file');
    expect(field).toHaveValue('Reading ${path}');

    // Unchanged: no request on blur.
    fireEvent.blur(field);
    expect(calls).toHaveLength(0);

    fireEvent.change(field, { target: { value: '  Opening ${path}  ' } });
    await act(async () => {
      fireEvent.blur(field);
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].url).toContain('/tools/read_file');
    expect(calls[0].body).toMatchObject({ isEnabled: true, annotation: 'Opening ${path}' });
  });

  it('shows the stored execution mode of an API tool, explains it, and sends the chosen mode with the save', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      apiTools: [{ ...apiTool, executionMode: 'Background' }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    expect(shownIn('Execution mode')).toHaveTextContent('Run in background');
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Execution mode' }));
    expect(await screen.findByRole('option', { name: 'Run inline' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'Run in background' })).toBeInTheDocument();
    expect(screen.getByText(/Background tools return immediately with an action id/)).toBeInTheDocument();
    expect(screen.getByText(/get_background_action/)).toBeInTheDocument();

    await pick('Run inline');
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save API tool$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body.executionMode).toBe('Inline');
  });

  it('reads an API tool saved before execution modes existed as Inline and sends it explicitly', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      apiTools: [apiTool],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    expect(shownIn('Execution mode')).toHaveTextContent('Run inline');
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save API tool$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body.executionMode).toBe('Inline');
  });

  it('defaults a new API tool to Inline', async () => {
    global.fetch = mockFetch({}) as unknown as typeof fetch;
    renderPanel();

    await waitFor(() => expect(screen.getByText(/Register an endpoint/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New API tool/i }));
    expect(shownIn('Execution mode')).toHaveTextContent('Run inline');
  });

  it('changes the execution mode of an MCP tool and sends it with the rest of the tool settings', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    const tool = {
      sourceName: 'send_mail',
      exposedName: 'send_mail',
      description: 'Sends mail.',
      inputSchema: '{}',
      parameters: [],
      isEnabled: true,
      risk: 'Write',
      requiresApproval: true,
      requiredRoles: [],
      requiredPermissions: [],
      annotation: null,
    };
    global.fetch = mockFetch({
      mcpServers: [{ ...mcpServer, status: 'Ready', tools: [tool] }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    fireEvent.click(await screen.findByText('Filesystem MCP'));
    await screen.findByRole('combobox', { name: 'Execution mode for send_mail' });
    expect(shownIn('Execution mode for send_mail')).toHaveTextContent('Run inline');

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Execution mode for send_mail' }));
    await pick('Run in background');

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].url).toContain('/tools/send_mail');
    expect(calls[0].body).toMatchObject({ isEnabled: true, requiresApproval: true, executionMode: 'Background' });
  });

  it('cannot save an authentication type without a secret', async () => {
    global.fetch = mockFetch({ apiTools: [apiTool] }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication type' }));
    await pick('API key header');

    expect(screen.getByRole('button', { name: /Save API tool$/i })).toBeDisabled();
    fireEvent.change(screen.getByLabelText('Authentication header name'), { target: { value: 'X-Api-Key' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication secret' }));
    await pick('orders-token');
    expect(screen.getByRole('button', { name: /Save API tool$/i })).not.toBeDisabled();
  });

  it('shows a stored authentication and keeps a secret that is no longer listed selectable', async () => {
    global.fetch = mockFetch({
      apiTools: [{ ...apiTool, authentication: { type: 'Basic', secretKey: 'gone-secret', headerName: null, username: 'service' } }],
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    expect(screen.getByLabelText('Authentication user name')).toHaveValue('service');
    expect(screen.getByText('gone-secret (not found)')).toBeInTheDocument();
  });

  it('warns about a credential header that is still stored as a value, not about a secret reference', async () => {
    global.fetch = mockFetch({
      apiTools: [{
        ...apiTool,
        headers: { Authorization: '*****************1234' },
        credentialMigrationFailed: true,
      }],
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    expect(screen.getByText(/could not be moved to a secret automatically/)).toBeInTheDocument();
  });

  it('does not warn when a credential header only references a secret', async () => {
    global.fetch = mockFetch({
      apiTools: [{ ...apiTool, headers: { 'X-Partner-Token': '${{secret:partner}}' } }],
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByText('Look up order'));
    expect(screen.queryByText(/holds a credential/)).toBeNull();
    expect(screen.queryByText(/could not be moved/)).toBeNull();
  });

  it('saves stdio environment values and secret references separately', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    await waitFor(() => expect(screen.getByText(/Register an endpoint/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('tab', { name: /MCP Servers/i }));
    await waitFor(() => expect(screen.getByText(/Register a stdio, HTTP or SSE server/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New MCP/i }));

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Transport' }));
    // All three transports can be chosen.
    expect(await screen.findByRole('option', { name: 'HTTP (Streamable HTTP)' })).not.toHaveAttribute('aria-disabled', 'true');
    expect(screen.getByRole('option', { name: 'SSE (HTTP with server-sent events)' })).not.toHaveAttribute('aria-disabled', 'true');
    await pick('stdio (local process)');
    // A local process has no URL and no authentication.
    expect(screen.queryByLabelText('URL')).toBeNull();
    expect(screen.queryByRole('combobox', { name: 'Authentication type' })).toBeNull();

    fireEvent.change(screen.getByPlaceholderText('Filesystem MCP'), { target: { value: 'Files' } });
    fireEvent.change(screen.getByPlaceholderText('npx'), { target: { value: 'npx' } });

    fireEvent.click(screen.getByRole('button', { name: 'Variable' }));
    fireEvent.change(screen.getByLabelText('Variable 1 name'), { target: { value: 'LOG_LEVEL' } });
    fireEvent.change(screen.getByLabelText('Variable 1 value'), { target: { value: 'debug' } });
    fireEvent.click(screen.getByRole('button', { name: 'Variable' }));
    fireEvent.change(screen.getByLabelText('Variable 2 name'), { target: { value: 'GITHUB_TOKEN' } });
    // A credential-like name with a plain value is flagged until it becomes a secret.
    expect(screen.getByText(/named like a credential/)).toBeInTheDocument();
    fireEvent.click(screen.getAllByRole('checkbox', { name: 'secret' })[1]);
    expect(screen.queryByText(/named like a credential/)).toBeNull();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Variable 2 secret' }));
    await pick('github-token');

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      transport: 'stdio',
      environmentVariables: { LOG_LEVEL: 'debug' },
      secretEnvironmentVariables: { GITHUB_TOKEN: 'github-token' },
    });
  });

  it('shows stored environment variables and references, and sends the references back on save', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      mcpServers: [{
        ...mcpServer,
        transport: 'stdio',
        environmentVariables: { LOG_LEVEL: '*****ebug' },
        secretEnvironmentVariables: { GITHUB_TOKEN: 'github-token' },
      }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    fireEvent.click(await screen.findByText('Filesystem MCP'));
    expect(screen.getByLabelText('Variable 1 value')).toHaveValue('*****ebug');
    expect(screen.getByText('github-token')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].body.environmentVariables).toEqual({ LOG_LEVEL: '*****ebug' });
    expect(calls[0].body.secretEnvironmentVariables).toEqual({ GITHUB_TOKEN: 'github-token' });
  });

  it('shows the URL and authentication of an HTTP server, hides the process fields and names the operator setting', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    await waitFor(() => expect(screen.getByText(/Register a stdio, HTTP or SSE server/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New MCP/i }));
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Transport' }));
    await pick('HTTP (Streamable HTTP)');

    // The process fields are gone; the URL and the authentication take their place.
    expect(screen.queryByPlaceholderText('npx')).toBeNull();
    expect(screen.queryByLabelText('Variable 1 name')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Variable' })).toBeNull();
    expect(screen.getByText('Lari:Runtime:Mcp:AllowedHosts')).toBeInTheDocument();
    expect(screen.getByText('Lari:Runtime:Mcp:AllowInsecureLoopback')).toBeInTheDocument();

    const save = screen.getByRole('button', { name: /Save MCP server$/i });
    expect(save).toBeDisabled();
    fireEvent.change(screen.getByPlaceholderText('Filesystem MCP'), { target: { value: 'Docs' } });
    expect(screen.getByText(/Required: URL/)).toBeInTheDocument();

    // An address the form can already see is wrong is explained, and nothing can be saved.
    fireEvent.change(screen.getByLabelText('URL'), { target: { value: 'https://user:pw@mcp.example.com/mcp' } });
    expect(screen.getByText(/must not contain a user name or password/)).toBeInTheDocument();
    expect(save).toBeDisabled();
    fireEvent.change(screen.getByLabelText('URL'), { target: { value: 'https://mcp.example.com/mcp?token=abc' } });
    expect(screen.getByText(/must not contain a query string/)).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('URL'), { target: { value: 'ftp://mcp.example.com/mcp' } });
    expect(screen.getByText(/must start with https/)).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('URL'), { target: { value: 'https://mcp.example.com/mcp' } });
    expect(save).toBeEnabled();

    // Bearer and API key only: Basic is for API tools.
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication type' }));
    expect(screen.queryByRole('option', { name: /Basic/ })).toBeNull();
    await pick('API key header');
    expect(save).toBeDisabled();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Authentication secret' }));
    await pick('orders-token');
    fireEvent.change(screen.getByLabelText('Authentication header name'), { target: { value: ' X-Api-Key ' } });
    expect(save).toBeEnabled();

    await act(async () => {
      fireEvent.click(save);
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('POST');
    expect(calls[0].body).toEqual({
      name: 'Docs',
      transport: 'http',
      url: 'https://mcp.example.com/mcp',
      authentication: { type: 'ApiKey', secretKey: 'orders-token', headerName: 'X-Api-Key' },
      isEnabled: true,
    });
  });

  it('saves an SSE server without authentication as an explicit None and without any process field', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    await waitFor(() => expect(screen.getByText(/Register a stdio, HTTP or SSE server/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New MCP/i }));
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Transport' }));
    await pick('SSE (HTTP with server-sent events)');
    fireEvent.change(screen.getByPlaceholderText('Filesystem MCP'), { target: { value: 'Events' } });
    fireEvent.change(screen.getByLabelText('URL'), { target: { value: 'https://mcp.example.com/sse' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toEqual({
      name: 'Events',
      transport: 'sse',
      url: 'https://mcp.example.com/sse',
      authentication: { type: 'None' },
      isEnabled: true,
    });
    expect(calls[0].body).not.toHaveProperty('command');
    expect(calls[0].body).not.toHaveProperty('environmentVariables');
  });

  it('opens a stored remote server with its URL and authentication and lets the transport change back to stdio', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({
      mcpServers: [{
        ...mcpServer,
        name: 'Remote docs',
        command: '',
        arguments: '',
        transport: 'http',
        url: 'https://mcp.example.com/mcp',
        authentication: { type: 'Bearer', secretKey: 'orders-token' },
      }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    renderPanel();

    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    fireEvent.click(await screen.findByText('Remote docs'));
    expect(screen.getByLabelText('URL')).toHaveValue('https://mcp.example.com/mcp');
    expect(screen.getByText('orders-token')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    });
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].body.authentication).toEqual({ type: 'Bearer', secretKey: 'orders-token' });

    // Back to a local process: the command is required again and the URL is not sent.
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Transport' }));
    await pick('stdio (local process)');
    // (The mocked answer to the first save still carries a command; clear it to see the rule.)
    fireEvent.change(screen.getByPlaceholderText('npx'), { target: { value: '' } });
    expect(screen.getByRole('button', { name: /Save MCP server$/i })).toBeDisabled();
    fireEvent.change(screen.getByPlaceholderText('npx'), { target: { value: 'npx' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save MCP server$/i }));
    });
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1].body).toMatchObject({ transport: 'stdio', command: 'npx' });
    expect(calls[1].body).not.toHaveProperty('url');
    expect(calls[1].body).not.toHaveProperty('authentication');
  });
});

describe('mcpUrlProblem', () => {
  it('accepts an absolute http(s) address and explains everything else', async () => {
    const { mcpUrlProblem } = await import('../../../../dist/features/admin-integrations/McpServersPanel.js');

    expect(mcpUrlProblem('')).toBeNull();
    expect(mcpUrlProblem('https://mcp.example.com/mcp')).toBeNull();
    expect(mcpUrlProblem('http://127.0.0.1:8080/sse')).toBeNull();
    expect(mcpUrlProblem('mcp.example.com/mcp')).toMatch(/absolute URL/);
    expect(mcpUrlProblem('ftp://mcp.example.com/mcp')).toMatch(/https/);
    expect(mcpUrlProblem('https://user@mcp.example.com/mcp')).toMatch(/user name or password/);
    expect(mcpUrlProblem('https://mcp.example.com/mcp#x')).toMatch(/query string or a fragment/);
  });
});
