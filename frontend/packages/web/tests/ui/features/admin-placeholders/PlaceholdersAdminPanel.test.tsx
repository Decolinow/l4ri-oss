import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import PlaceholdersAdminPanel from '../../../../dist/features/admin-placeholders/PlaceholdersAdminPanel.js';

// Measured idle: 1 to 7 s per test (antd role queries in jsdom are the cost), so 15 s left only a factor of two for a loaded
// CI worker. 60 s matches the other heavy admin suites; a hung test still fails.
vi.setConfig({ testTimeout: 60000 });

// The delete-confirm flow fires while the placeholder editor LariModal is
// still open underneath, so getByRole('dialog') is ambiguous (both the
// editor and the antd Modal.confirm popup have role="dialog" at once).
// Disambiguate by the confirm dialog's own antd class instead.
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

const orgNamePlaceholder = {
  name: 'orgName',
  description: 'Organization name',
  source: 'Fixed',
  value: 'Acme Corp',
  toolName: null,
  toolArguments: '{}',
  defaultValue: null,
  tenantId: 'default',
  isShared: false,
};

describe('PlaceholdersAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(
    placeholders: unknown[],
    record: (method: string, url: string, body?: unknown) => void,
    tools?: Array<{ name: string }>
  ) {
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

      if (method === 'GET' && url.endsWith('/api/admin/tools') && tools) {
        return jsonResponse(tools);
      }

      if (method === 'GET' && url.endsWith('/api/admin/placeholders/catalog')) {
        return jsonResponse({
          registered: placeholders,
          system: [
            {
              name: 'userId',
              description: 'Authenticated user identifier.',
              ownerModule: 'System runtime',
              source: 'System',
              isReadOnly: true,
            },
            {
              name: 'tenantId',
              description: 'Current company identifier.',
              ownerModule: 'System runtime',
              source: 'System',
              isReadOnly: true,
            },
          ],
          runtime: [
            {
              name: 'agent.skillIndex',
              description: 'Enabled skills.',
              ownerModule: 'Agent skills',
              source: 'Runtime',
              isReadOnly: true,
            },
          ],
        });
      }

      if ((method === 'POST' || method === 'PUT') && url.includes('/api/admin/placeholders')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...orgNamePlaceholder, ...body });
      }

      if (method === 'DELETE' && url.includes('/api/admin/placeholders/')) {
        record(method, url);
        return jsonResponse({});
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('loads placeholders and lists reserved system names', async () => {
    global.fetch = mockFetch([orgNamePlaceholder], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('${{orgName}}')).toBeInTheDocument();
    expect(screen.getByText('${{userId}}')).toBeInTheDocument();
    expect(screen.getByText('${{agent.skillIndex}}')).toBeInTheDocument();
  });

  it('shows the placeholder name as code, without a {{ }} badge on every row', async () => {
    global.fetch = mockFetch([orgNamePlaceholder], () => undefined) as unknown as typeof fetch;

    const { container } = render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('${{orgName}}');
    expect(screen.queryByText('{{ }}')).toBeNull();
    expect(container.querySelector('.http-method')).toBeNull();
    expect(screen.getByText('${{orgName}}')).toHaveClass('placeholder-token');
  });

  it('keeps the card eyebrows in the markup but under a class that sets them in sentence case', async () => {
    global.fetch = mockFetch([orgNamePlaceholder], () => undefined) as unknown as typeof fetch;

    const { container } = render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('${{orgName}}');
    // The text is written in sentence case; the stylesheet (placeholders-card) removes the shared upper-casing.
    expect(screen.getByText('Runtime catalog')).toBeInTheDocument();
    expect(screen.getByText('Organization configuration')).toBeInTheDocument();
    expect(container.querySelectorAll('.placeholders-card')).toHaveLength(2);
  });

  it('shows the empty state when there are no placeholders', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/No placeholders configured/)).toBeInTheDocument();
  });

  it('creates a new fixed-value placeholder', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch([], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No placeholders configured/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New placeholder/i }));

    fireEvent.change(screen.getByPlaceholderText('orgName'), { target: { value: 'orgName' } });
    fireEvent.change(screen.getByPlaceholderText('Acme Corp'), { target: { value: 'Acme Corp' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save placeholder$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('POST');
    expect(calls[0].body).toMatchObject({ name: 'orgName', source: 'Fixed', value: 'Acme Corp' });
    expect(onNotice).toHaveBeenCalledWith('Placeholder ${{orgName}} saved.');
  });

  it('disables save for a ToolResult source until a tool name is provided', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No placeholders configured/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New placeholder/i }));
    fireEvent.change(screen.getByPlaceholderText('orgName'), { target: { value: 'greeting' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Source' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Tool result' }));

    const saveButton = screen.getByRole('button', { name: /Save placeholder$/i }) as HTMLButtonElement;
    expect(saveButton.disabled).toBe(true);

    fireEvent.change(screen.getByPlaceholderText('get_greeting'), { target: { value: 'get_greeting' } });
    expect(saveButton.disabled).toBe(false);
  });

  it('does not delete when the confirmation is declined', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch([orgNamePlaceholder], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('${{orgName}}'));
    fireEvent.click(screen.getByTitle('Delete placeholder'));

    const confirmDialog = await findConfirmDialog();
    expect(within(confirmDialog).getByText('Delete the placeholder ${{orgName}}?')).toBeInTheDocument();
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
  });

  it('deletes the selected placeholder and reloads when confirmed', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch([orgNamePlaceholder], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('${{orgName}}'));
    fireEvent.click(screen.getByTitle('Delete placeholder'));

    const confirmDialog = await findConfirmDialog();
    expect(within(confirmDialog).getByText('Delete the placeholder ${{orgName}}?')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'DELETE')).toBe(true));
    expect(onNotice).toHaveBeenCalledWith('Placeholder deleted.');
  });
  async function openToolResultEditor() {
    await waitFor(() => expect(screen.getByText(/No placeholders configured/)).toBeInTheDocument());
    fireEvent.click(screen.getByRole('button', { name: /New placeholder/i }));
    fireEvent.change(screen.getByPlaceholderText('orgName'), { target: { value: 'greeting' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Source' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Tool result' }));
  }

  it('offers the tenant tools as a select for a ToolResult source', async () => {
    global.fetch = mockFetch([], () => undefined, [{ name: 'get_greeting' }, { name: 'search_documents' }]) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await openToolResultEditor();
    const tool = await screen.findByRole('combobox', { name: 'Tool' });
    fireEvent.mouseDown(tool);
    await screen.findByRole('option', { name: 'get_greeting' });
    const item = Array.from(document.querySelectorAll('.ant-select-item-option'))
      .find((node) => node.getAttribute('title') === 'get_greeting')!;
    fireEvent.click(item);

    expect((screen.getByRole('button', { name: /Save placeholder$/i }) as HTMLButtonElement).disabled).toBe(false);
  });

  it('blocks saving while the tool arguments are not a JSON object', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <PlaceholdersAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await openToolResultEditor();
    fireEvent.change(screen.getByPlaceholderText('get_greeting'), { target: { value: 'get_greeting' } });
    const saveButton = screen.getByRole('button', { name: /Save placeholder$/i }) as HTMLButtonElement;
    expect(saveButton.disabled).toBe(false);

    fireEvent.change(screen.getByLabelText('Arguments (JSON)'), { target: { value: '{ nope' } });
    expect(await screen.findByText('Arguments must be valid JSON.')).toBeInTheDocument();
    expect(saveButton.disabled).toBe(true);

    fireEvent.change(screen.getByLabelText('Arguments (JSON)'), { target: { value: '[1]' } });
    expect(await screen.findByText('Arguments must be a JSON object.')).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText('Arguments (JSON)'), { target: { value: '{"name":"Ada"}' } });
    expect(saveButton.disabled).toBe(false);
  });
});
