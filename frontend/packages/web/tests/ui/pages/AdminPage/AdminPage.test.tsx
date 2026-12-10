import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import AdminPage from '../../../../dist/pages/AdminPage/AdminPage.js';

// This suite mounts the full admin shell (sidebar nav + every panel) per
// test and drives several sequential antd Select dropdown interactions in
// some cases - both genuinely slower than the 5000ms default per-test
// budget, independent of any bug. The agent-form tests that pick several
// Selects in a row spend most of their time in getByRole/findByRole over the
// large admin DOM (about 40s on a loaded machine), so the budget is generous.
vi.setConfig({ testTimeout: 120000 });

// Several tests trigger a confirm() while an editor LariModal is still open
// underneath, so getByRole('dialog') is ambiguous (both the editor and the
// antd Modal.confirm popup have role="dialog" at once). Disambiguate by the
// confirm dialog's own antd class instead.
async function findConfirmDialog(): Promise<HTMLElement> {
  return waitFor(() => {
    const dialog = screen
      .queryAllByRole('dialog')
      .find((element) => element.className.includes('ant-modal-confirm'));
    if (!dialog) throw new Error('No antd Modal.confirm dialog is open yet.');
    return dialog;
  }, { timeout: 10000 });
}

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const settings = {
  tenantId: 'default',
  selfRegistrationEnabled: true,
  passwordRegistrationEnabled: true,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  defaultProfileIds: ['viewer'],
  updatedAt: '2026-01-01T00:00:00Z',
  googleConfigured: false,
  gitHubConfigured: false,
};

const user = {
  userId: 'user-1',
  tenantId: 'default',
  userName: 'jdoe',
  email: 'jdoe@example.com',
  displayName: 'Jane Doe',
  roles: ['Viewer'],
  permissions: [],
  authenticationProviders: [],
  isActive: true,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

const agent = {
  id: 'agent-1',
  versionId: 'v1',
  name: 'Support Bot',
  description: 'Handles support tickets.',
  systemPrompt: 'You are a support agent.',
  chatClientName: 'OpenRouter',
  modelId: 'openrouter/model-a',
  temperature: null,
  topP: null,
  topK: null,
  maxOutputTokens: null,
  isEnabled: true,
  toolNames: [],
  delegationTargetIds: [],
  knowledgeBases: [],
  tags: [],
  tenantId: 'default',
  createdAt: '2026-01-01T00:00:00Z',
  isShared: false,
  risk: 0,
  requiresApproval: false,
  requiredRoles: [],
  requiredProfiles: [],
};

const agentProvider = {
  name: 'OpenRouter',
  models: [{ id: 'openrouter/model-a', name: 'Model A', supportedParameters: [] }],
};

const moduleAgent = {
  ...agent,
  name: 'Marketing Director',
  description: 'Customized marketing orchestrator.',
  systemPrompt: 'Tenant-specific prompt.',
  kind: 'Module',
  ownerModule: 'marketing',
  hasModuleDefault: true,
  isCustomized: true,
};

const budget = {
  id: 'budget-1',
  tenantId: 'default',
  userId: null,
  limitType: 'Currency',
  limit: 100,
  period: 'Monthly',
  alertThreshold: 0.8,
  isActive: true,
  currency: 'USD',
};

describe('AdminPage', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    window.history.pushState(null, '', '/admin');
    vi.restoreAllMocks();
  });

  function mockFetch({
    agents = [] as unknown[],
    budgets = [] as unknown[],
    budgetProgress = { generatedAtUtc: '2026-01-01T00:00:00Z', budgets: [] as unknown[] },
    modules = [] as unknown[],
    tools = [] as unknown[],
    ragPolicies = [] as unknown[],
    memoryPolicies = [] as unknown[],
    executionOptions = [] as unknown[],
    record = () => undefined,
  }: {
    agents?: unknown[];
    budgets?: unknown[];
    budgetProgress?: unknown;
    modules?: unknown[];
    tools?: unknown[];
    ragPolicies?: unknown[];
    memoryPolicies?: unknown[];
    executionOptions?: unknown[];
    record?: (method: string, url: string, body?: unknown) => void;
  } = {}) {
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

      if (url.endsWith('/api/admin/presentation-settings')) return jsonResponse({ locale: 'en-US', currency: null, timeZone: 'UTC' });
      if (method === 'GET' && url.endsWith('/api/admin/settings')) return jsonResponse(settings);
      if (method === 'PUT' && url.endsWith('/api/admin/settings')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...settings, ...body });
      }

      if (method === 'GET' && url.endsWith('/api/admin/access-profiles')) return jsonResponse({ items: [], limits: { maxProfiles: 100, maxPerUser: 10 } });
      if (method === 'GET' && url.endsWith('/api/admin/permissions')) return jsonResponse({ areas: [], hostLevel: [] });
      if (method === 'GET' && url.endsWith('/api/admin/users')) return jsonResponse([user]);
      if (method === 'PUT' && url.includes('/api/admin/users/')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...user, ...body });
      }

      if (method === 'GET' && url.endsWith('/api/admin/agents')) return jsonResponse(agents);
      if (method === 'POST' && /\/api\/admin\/agents\/[^/]+\/reset$/.test(url)) {
        record(method, url);
        return jsonResponse({
          ...moduleAgent,
          systemPrompt: 'Library default prompt.',
          description: 'Library default marketing orchestrator.',
          isCustomized: false,
        });
      }
      if (method === 'POST' && url.endsWith('/api/admin/agents')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...agent, ...body, id: 'agent-new' });
      }
      if (method === 'DELETE' && url.includes('/api/admin/agents/')) {
        record(method, url);
        return jsonResponse({});
      }

      if (method === 'GET' && url.endsWith('/api/admin/tools')) return jsonResponse(tools);
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) return jsonResponse([agentProvider]);
      if (method === 'GET' && url.endsWith('/api/admin/agent-execution-options')) return jsonResponse(executionOptions);
      if (method === 'GET' && url.endsWith('/api/admin/rag/policies')) return jsonResponse(ragPolicies);
      if (method === 'GET' && url.endsWith('/api/admin/memory/policies')) return jsonResponse(memoryPolicies);

      if (method === 'GET' && url.endsWith('/api/admin/budgets')) return jsonResponse(budgets);
      if (method === 'GET' && url.endsWith('/api/admin/budgets/progress')) return jsonResponse(budgetProgress);
      if (method === 'POST' && url.endsWith('/api/admin/budgets')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...budget, ...body, id: 'budget-new' });
      }
      if (method === 'DELETE' && url.includes('/api/admin/budgets/')) {
        record(method, url);
        return jsonResponse({});
      }

      if (method === 'GET' && url.endsWith('/api/admin/rag/collections')) return jsonResponse([]);
      if (method === 'GET' && url.endsWith('/api/admin/modules')) return jsonResponse(modules);

      if (method === 'GET' && url.includes('/api/admin/memory-policy/audit')) return jsonResponse([]);
      if (method === 'GET' && url.includes('/api/admin/memory-policy')) {
        return jsonResponse({
          tenantId: 'default',
          agentId: null,
          isEnabled: false,
          retentionDays: null,
          updatedAt: '2026-01-01T00:00:00Z',
          updatedBy: 'system',
        });
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('loads the admin console and renders system settings by default', async () => {
    const fetchMock = mockFetch();
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { level: 1, name: 'System' })).toBeInTheDocument();
    expect(screen.getByText('Registration and identity')).toBeInTheDocument();
    expect(document.querySelector('.setting-row')).toBeNull();
    // antd Menu sets aria-current on an inner <span>, not the menuitem <li> itself.
    expect(
      screen.getByRole('menuitem', { name: /^\s*System/i }).querySelector('[aria-current="page"]')
    ).toBeInTheDocument();
    expect(fetchMock.mock.calls.map(([input]) => String(input))).not.toEqual(
      expect.arrayContaining([
        expect.stringContaining('/api/admin/users'),
        expect.stringContaining('/api/admin/agents'),
        expect.stringContaining('/api/admin/tools'),
        expect.stringContaining('/api/admin/budgets'),
        expect.stringContaining('/api/admin/rag/collections'),
      ])
    );
  });

  it('asks for the agents and the tools once when the console opens on the Agents tab', async () => {
    window.history.pushState(null, '', '/admin/agents');
    const fetchMock = mockFetch();
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('button', { name: /New agent/i });

    const urls = () =>
      fetchMock.mock.calls.map(([input]) => String(input).replace(/\?.*$/, ''));
    await waitFor(() => expect(urls().filter((u) => u.endsWith('/api/admin/tools')).length).toBeGreaterThan(0));
    expect(urls().filter((u) => u.endsWith('/api/admin/agents'))).toHaveLength(1);
    expect(urls().filter((u) => u.endsWith('/api/admin/tools'))).toHaveLength(1);
  });

  it('does not claim a system status in the header', async () => {
    // There is no health endpoint behind the header; the Status tab reports on integrations.
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { level: 1, name: 'System' })).toBeInTheDocument();
    expect(screen.queryByText('Operational')).not.toBeInTheDocument();
  });

  it('renders the page title as the single level-one heading inside the shared page header', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    const { container } = render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { level: 1, name: 'System' })).toBeInTheDocument();
    expect(screen.getAllByRole('heading', { level: 1 })).toHaveLength(1);
    expect(container.querySelector('.lari-page-header')).toBeInTheDocument();
    const breadcrumb = screen.getByRole('navigation', { name: 'Breadcrumb' });
    expect(breadcrumb).toHaveTextContent('Administration');
    expect(breadcrumb).toHaveTextContent('System');
  });

  it('has no duplicate back control and no user count on a tab that never loaded users', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    expect(screen.queryByRole('button', { name: 'Back to chat' })).not.toBeInTheDocument();
    expect(screen.queryByText(/active users/i)).not.toBeInTheDocument();
  });

  it('shows the active user count once the tab has loaded users', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    window.history.pushState(null, '', '/admin/users');

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { level: 1, name: 'Users' })).toBeInTheDocument();
    expect(document.title).toBe('Users · Lari.AI');
    expect(screen.getByText(/People who can sign in to this tenant/)).toBeInTheDocument();
    expect(await screen.findByText('1 active user')).toBeInTheDocument();
  });

  it('aborts a pending tab request when the administrator changes section', async () => {
    let usersSignal: AbortSignal | undefined;
    const fetchMock = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) {
        return Promise.resolve(jsonResponse({ requiresBootstrap: false }));
      }
      if (url.endsWith('/api/admin/settings')) return Promise.resolve(jsonResponse(settings));
      if (url.endsWith('/api/admin/modules')) return Promise.resolve(jsonResponse([]));
      if (url.endsWith('/api/admin/users')) {
        const signal = init?.signal as AbortSignal;
        if (!usersSignal) {
          usersSignal = signal;
          return new Promise<Response>(() => undefined);
        }
        return Promise.resolve(jsonResponse([user]));
      }
      return Promise.resolve(jsonResponse([]));
    });
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /Users/i }));
    await waitFor(() => expect(usersSignal).toBeDefined());
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));

    await waitFor(() => expect(usersSignal?.aborted).toBe(true));
  });

  it('saves edited system settings', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({ record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByText('Allow new registrations'));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save registration settings/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ selfRegistrationEnabled: false });
  });

  it('shows an error state instead of an empty table when the users load fails', async () => {
    window.history.pushState(null, '', '/admin/users');
    const base = mockFetch();
    let usersCalls = 0;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.endsWith('/api/admin/users')) {
        usersCalls += 1;
        if (usersCalls === 1) {
          return { ok: false, status: 503, headers: new Headers(), json: async () => ({}) } as Response;
        }
      }
      return base(input, init);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Service unavailable');
    expect(alert).toHaveTextContent('Request failed (503).');
    expect(screen.queryByRole('table')).toBeNull();
    expect(document.querySelector('.ant-empty')).toBeNull();
    expect((alert.querySelector('details') as HTMLDetailsElement).open).toBe(false);

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
    expect(await screen.findByText('Jane Doe')).toBeInTheDocument();
    expect(usersCalls).toBe(2);
  });

  it('shows the permission state when the admin settings are forbidden', async () => {
    window.history.pushState(null, '', '/admin');
    const base = mockFetch();
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.endsWith('/api/admin/settings')) {
        return { ok: false, status: 403, headers: new Headers(), json: async () => ({ title: 'Forbidden' }) } as Response;
      }
      return base(input, init);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('You do not have access');
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });

  it('shows an error state with Retry when the budgets load fails', async () => {
    window.history.pushState(null, '', '/admin/budgets');
    const base = mockFetch();
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.endsWith('/api/admin/budgets')) {
        return { ok: false, status: 500, headers: new Headers(), json: async () => ({}) } as Response;
      }
      return base(input, init);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    const alert = await screen.findByText('Service unavailable');
    expect(alert).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
    expect(screen.queryByText(/No budgets/i)).toBeNull();
  });

  it('updates a user access profile', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({ record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /Users/i }));

    const userRow = (await screen.findByText('Jane Doe')).closest('li') as HTMLElement;
    fireEvent.click(within(userRow).getByRole('button', { name: 'Edit Jane Doe' }));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save user$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].url).toContain('/api/admin/users/user-1');
  });

  it('creates a new agent from the agents tab', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({ record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;
    const onBack = vi.fn();

    render(
      <AuthProvider>
        <AdminPage onBack={onBack} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));

    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));

    await screen.findByRole('dialog');
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Support Bot' } });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: 'Handles support tickets.' } });
    fireEvent.mouseDown(screen.getByLabelText('Provider'));
    fireEvent.click(await screen.findByRole('option', { name: 'OpenRouter' }));
    fireEvent.mouseDown(screen.getByLabelText('Model'));
    fireEvent.click(await screen.findByRole('option', { name: 'Model A (openrouter/model-a)' }));
    fireEvent.mouseDown(screen.getByLabelText('Risk level'));
    fireEvent.click(await screen.findByRole('option', { name: 'Writes data (has side effects)' }));
    fireEvent.click(screen.getByLabelText('Requires manual approval (HITL)'));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      name: 'Support Bot',
      description: 'Handles support tickets.',
      modelId: 'openrouter/model-a',
      risk: 1,
      requiresApproval: true,
    });
  });

  it('creates a CLI agent by explicitly choosing type, profile, connection and model', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      executionOptions: [
        {
          executionKind: 'codex',
          profileId: 'codex-default',
          revision: '1',
          connections: [
            {
              id: 'openai-main',
              provider: 'openai',
              revision: '1',
              models: [{ id: 'gpt-test', name: 'gpt-test' }],
            },
          ],
        },
      ],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={vi.fn()} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));
    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));
    await screen.findByRole('dialog');
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Codex Bot' } });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: 'Runs Codex.' } });

    const save = screen.getByRole('button', { name: /Save agent$/i });
    fireEvent.mouseDown(await screen.findByLabelText('Execution type'));
    fireEvent.click(await screen.findByRole('option', { name: 'Codex' }));
    // No silent defaults: nothing is selected, so saving stays disabled.
    expect(save).toBeDisabled();

    fireEvent.mouseDown(screen.getByLabelText('Execution profile'));
    fireEvent.click(await screen.findByRole('option', { name: 'codex-default' }));
    fireEvent.mouseDown(screen.getByLabelText('Provider connection'));
    fireEvent.click(await screen.findByRole('option', { name: 'openai-main (openai)' }));
    fireEvent.mouseDown(screen.getByLabelText('Model'));
    fireEvent.click(await screen.findByRole('option', { name: 'gpt-test' }));
    await waitFor(() => expect(save).toBeEnabled());

    await act(async () => {
      fireEvent.click(save);
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      name: 'Codex Bot',
      executionKind: 'codex',
      executionProfileId: 'codex-default',
      providerConnectionId: 'openai-main',
      modelId: 'gpt-test',
    });
  });

  it('binds rag and memory policy templates to a new agent', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      ragPolicies: [{
        id: 'rag-policy-1',
        tenantId: 'default',
        name: 'Fast retrieval',
        description: '',
        hybridSearch: {
          vectorEnabled: true,
          keywordEnabled: false,
          graphEnabled: false,
          fusionType: 'ReciprocalRankFusion',
          rrfK: 60,
          weightVector: 0.5,
          weightKeyword: 0.25,
          weightGraph: 0.25,
          maxResults: 5,
          rerankerEnabled: false,
          rerankerKind: 'None',
          rerankModelId: null,
        },
        chunking: null,
        queryLogEnabled: true,
        updatedAt: '2026-01-01T00:00:00Z',
        updatedBy: 'admin',
      }],
      memoryPolicies: [{
        id: 'memory-policy-1',
        tenantId: 'default',
        name: 'Recurring assistant',
        description: '',
        config: {
          activeTiers: ['FullText'],
          strategy: 'ScoreMerge',
          topKPerBackend: 20,
          finalTopK: 5,
          minScore: null,
          recencyHalfLifeHours: 0,
          importanceWeight: 0,
          enableCrossEncoderRerank: false,
          rerankModelId: null,
          autoInjectIntoContext: false,
          autoInjectTokenBudget: null,
        },
        updatedAt: '2026-01-01T00:00:00Z',
        updatedBy: 'admin',
      }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));
    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));

    await screen.findByRole('dialog');
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Support Bot' } });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: 'Handles support tickets.' } });
    fireEvent.mouseDown(screen.getByLabelText('Provider'));
    fireEvent.click(await screen.findByRole('option', { name: 'OpenRouter' }));
    fireEvent.mouseDown(screen.getByLabelText('Model'));
    fireEvent.click(await screen.findByRole('option', { name: 'Model A (openrouter/model-a)' }));
    fireEvent.mouseDown(screen.getByLabelText('RAG policy template'));
    fireEvent.click(await screen.findByRole('option', { name: 'Fast retrieval' }));
    fireEvent.mouseDown(screen.getByLabelText('Memory policy template'));
    fireEvent.click(await screen.findByRole('option', { name: 'Recurring assistant' }));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      name: 'Support Bot',
      ragPolicyId: 'rag-policy-1',
      memoryPolicyId: 'memory-policy-1',
    });
  });

  it('resets a customized module agent to its library default', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      agents: [moduleAgent],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));
    fireEvent.click((await screen.findAllByText('Marketing Director', { selector: 'strong' }))[0]);
    fireEvent.click(screen.getByRole('button', { name: /Reset to module default/i }));

    const resetDialog = await findConfirmDialog();
    expect(within(resetDialog).getByText(/This removes the tenant customizations of Marketing Director/)).toBeInTheDocument();
    fireEvent.click(within(resetDialog).getByRole('button', { name: 'Reset' }));

    await waitFor(() => expect(calls).toEqual([
      expect.objectContaining({
        method: 'POST',
        url: expect.stringContaining('/api/admin/agents/agent-1/reset'),
      }),
    ]));
    expect(await screen.findByText('Marketing Director reset to the module default.')).toBeInTheDocument();
  });

  it('shows the provider model catalog and groups tools by module when editing an agent', async () => {
    const modules = [{
      name: 'marketing',
      displayName: 'Marketing',
      category: 'Plugins',
      requiredCategory: null,
      description: null,
      isCore: false,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    }];
    const tools = [
      {
        name: 'marketing.lookup',
        displayName: 'Lookup leads',
        ownerModule: 'marketing',
        source: 'Local',
        description: 'Looks up leads.',
        risk: 0,
        requiresApproval: false,
        requiredRoles: [],
        requiredPermissions: ['lari.marketing.read'],
      },
      {
        name: 'core.search',
        displayName: 'Search',
        source: 'Local',
        description: 'Searches records.',
        risk: 0,
        requiresApproval: false,
        requiredRoles: [],
        requiredPermissions: ['lari.tools.execute'],
      },
    ];
    global.fetch = mockFetch({
      agents: [moduleAgent],
      modules,
      tools,
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));
    fireEvent.click((await screen.findAllByText('Marketing Director', { selector: 'strong' }))[0]);

    const modelSelect = await screen.findByLabelText('Model');
    fireEvent.mouseDown(modelSelect);
    expect(await screen.findByRole('option', { name: /Model A/ })).toBeInTheDocument();
    expect(screen.getAllByText('Marketing').length).toBeGreaterThan(0);
    expect(screen.getByText('Core platform')).toBeInTheDocument();
    // The permission id is shown as a readable tag; the id itself is the tag's tooltip.
    expect(screen.getByText('Marketing · Read')).toBeInTheDocument();
    expect(screen.queryByText('lari.marketing.read')).toBeNull();
    expect(screen.getByText('Tools · Execute')).toBeInTheDocument();
  });

  it('does not delete an agent when the confirmation is declined', async () => {    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      agents: [agent],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));
    fireEvent.click((await screen.findAllByText('Support Bot', { selector: 'strong' }))[0]);
    fireEvent.click(screen.getByTitle('Delete agent'));

    const confirmDialog = await findConfirmDialog();
    expect(within(confirmDialog).getByText('Delete the agent Support Bot?')).toBeInTheDocument();
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
  });

  it('deletes an agent when confirmed', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      agents: [agent],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Agents/i }));
    fireEvent.click((await screen.findAllByText('Support Bot', { selector: 'strong' }))[0]);
    fireEvent.click(screen.getByTitle('Delete agent'));

    const confirmDialog = await findConfirmDialog();
    expect(within(confirmDialog).getByText('Delete the agent Support Bot?')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('DELETE');
  });

  it('creates a new budget with default values', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({ record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    // "Budgets" lives in the collapsed "Governance" nav section - expand it first. The submenu
    // opens through antd's expand motion, which never settles under jsdom, so the revealed item
    // stays out of the accessibility tree and has to be matched with `hidden`.
    fireEvent.click(screen.getByText('Governance'));
    fireEvent.click(await screen.findByRole('menuitem', { name: /Budgets/i, hidden: true }));

    fireEvent.click(await screen.findByRole('button', { name: /New budget/i }));

    await screen.findByRole('button', { name: /Save budget$/i });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save budget$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ limitType: 'Currency', limit: 100, currency: 'USD' });
  });

  it('names each agent in its row actions', async () => {
    global.fetch = mockFetch({ agents: [agent] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^s*Agents/i }));

    expect(await screen.findByRole('button', { name: 'Edit Support Bot' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'More actions for Support Bot' })).toBeInTheDocument();
  });

  it('does not delete a budget when the confirmation is declined', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      budgets: [budget],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    // "Budgets" lives in the collapsed "Governance" nav section - expand it first. The submenu
    // opens through antd's expand motion, which never settles under jsdom, so the revealed item
    // stays out of the accessibility tree and has to be matched with `hidden`.
    fireEvent.click(screen.getByText('Governance'));
    fireEvent.click(await screen.findByRole('menuitem', { name: /Budgets/i, hidden: true }));
    fireEvent.click(await screen.findByText('$100.00'));
    fireEvent.click(screen.getByTitle('Delete budget'));

    const confirmDialog = await findConfirmDialog();
    expect(
      within(confirmDialog).getByText('Delete the $100.00 monthly budget for the whole tenant? This cannot be undone.')
    ).toBeInTheDocument();
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
  });

  it('hides the RAG nav button when qdrant module is not enabled', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    expect(screen.queryByRole('button', { name: /RAG/i })).not.toBeInTheDocument();
  });

  it('shows the RAG nav button when qdrant module is enabled', async () => {
    const qdrantEnabled = [{
      name: 'qdrant',
      displayName: 'Qdrant',
      category: 'VectorStorage',
      requiredCategory: null,
      description: null,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    }];
    global.fetch = mockFetch({ modules: qdrantEnabled }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    expect(screen.getByRole('menuitem', { name: /RAG/i })).toBeInTheDocument();
  });

  it.each([
    ['/admin/rag', 'VectorStorage', 'RAG'],
    ['/admin/storage', 'Storage', 'Storage'],
  ])('keeps a hard load of %s on that tab while the module list is still loading', async (path, category, heading) => {
    const enabledModule = [{
      name: 'test-module',
      displayName: 'Test module',
      category,
      requiredCategory: null,
      description: null,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    }];
    global.fetch = mockFetch({ modules: enabledModule }) as unknown as typeof fetch;
    window.history.pushState(null, '', path);

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { level: 1, name: heading })).toBeInTheDocument();
    expect(window.location.pathname).toBe(path);
  });

  it('falls back to System when Tenants is opened without the tenant-management permission', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    window.history.pushState(null, '', '/admin/tenants');

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { level: 1, name: 'System' })).toBeInTheDocument();
    expect(screen.queryByRole('menuitem', { name: /Tenants/i })).toBeNull();
    expect(screen.queryByRole('heading', { level: 1, name: 'Tenants' })).toBeNull();
    expect(screen.getByText(/tenant-management permission \(lari\.tenants\.manage\)/)).toBeInTheDocument();
  });

  it('opens the single Pricing screen from its route, and the old Model pricing address lands on it', async () => {
    const base = mockFetch();
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.endsWith('/api/admin/pricing/overview')) {
        return jsonResponse({
          overridesScope: 'host',
          catalog: { asOf: '2026-11-24', oldestAsOf: '2026-11-24', oldestAgeDays: 1, staleAfterDays: 120, isStale: false },
          units: [], kinds: ['chat'],
          items: [{
            key: 'acme/acme-1', provider: 'acme', modelId: 'acme-1', displayName: 'Acme One', kind: 'chat', currency: 'USD',
            effective: { source: 'catalog', currency: 'USD', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 2 } },
            table: { source: 'catalog', currency: 'USD', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 2 } },
            override: null, isVerified: true, catalogEntry: true, asOf: '2026-11-24', ageDays: 1, isStale: false, usedByAgents: [],
          }],
        });
      }
      return base(input, init);
    }) as unknown as typeof fetch;
    window.history.pushState(null, '', '/admin/model-pricing');

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { level: 1, name: 'Pricing' })).toBeInTheDocument();
    expect(await screen.findByText('Acme One')).toBeInTheDocument();
    expect(
      screen.getByRole('menuitem', { name: /^s*Pricing/i }).querySelector('[aria-current="page"]')
    ).toBeInTheDocument();
    expect(screen.queryByRole('menuitem', { name: /Model pricing|Embedding pricing/i })).toBeNull();
  });

  it('opens a Pricing view from its deep link and keeps the choice in the address', async () => {
    const base = mockFetch();
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.endsWith('/api/admin/pricing/overview')) {
        return jsonResponse({
          overridesScope: 'host',
          catalog: { asOf: '2026-11-24', oldestAsOf: '2026-11-24', oldestAgeDays: 1, staleAfterDays: 120, isStale: false },
          units: [], kinds: ['chat'],
          items: [{
            key: 'acme/acme-1', provider: 'acme', modelId: 'acme-1', displayName: 'Acme One', kind: 'chat', currency: 'USD',
            effective: { source: 'override', currency: 'USD', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 2 } },
            table: null,
            override: { id: 'ov-1', kind: 'chat', note: 'Contract', updatedAt: '2026-11-20T10:00:00Z', updatedBy: 'ana', currency: 'USD' },
            isVerified: true, catalogEntry: true, asOf: '2026-11-24', ageDays: 1, isStale: false, usedByAgents: [],
          }],
        });
      }
      return base(input, init);
    }) as unknown as typeof fetch;
    window.history.pushState(null, '', '/admin/pricing?view=overrides');

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Contract')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /^Overrides/ })).toHaveAttribute('aria-selected', 'true');

    fireEvent.click(screen.getByRole('tab', { name: /How prices are resolved/ }));
    await waitFor(() => expect(window.location.search).toBe('?view=how'));
    expect(window.location.pathname).toBe('/admin/pricing');
    expect(await screen.findByText(/replaces the table price completely/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('tab', { name: 'Model prices' }));
    await waitFor(() => expect(window.location.search).toBe(''));
    expect(await screen.findByText('Acme One')).toBeInTheDocument();
  });

  it('shows RAG content when qdrant is enabled and RAG tab is selected', async () => {
    const qdrantEnabled = [{
      name: 'qdrant',
      displayName: 'Qdrant',
      category: 'VectorStorage',
      requiredCategory: null,
      description: null,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    }];
    global.fetch = mockFetch({ modules: qdrantEnabled }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /RAG/i }));
    expect(await screen.findByRole('heading', { level: 1, name: 'RAG' })).toBeInTheDocument();
  });

  it('opens the RAG policy templates from the policies sub-tab', async () => {
    const qdrantEnabled = [{
      name: 'qdrant',
      displayName: 'Qdrant',
      category: 'VectorStorage',
      requiredCategory: null,
      description: null,
      isEnabled: true,
      updatedAt: '2026-01-01T00:00:00Z',
      updatedBy: 'system',
    }];
    global.fetch = mockFetch({ modules: qdrantEnabled }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /RAG/i }));
    await screen.findByRole('heading', { level: 1, name: 'RAG' });
    fireEvent.click(screen.getByRole('tab', { name: /Policies/i }));

    expect(await screen.findByText(
      'Create your first RAG policy to reuse retrieval settings.'
    )).toBeInTheDocument();
  });

  it('opens the memory policy templates from the templates sub-tab', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AdminPage onBack={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { level: 1, name: 'System' });
    fireEvent.click(screen.getByRole('menuitem', { name: /^\s*Memory$/i }));
    await screen.findByRole('heading', { level: 1, name: 'Memory' });
    fireEvent.click(screen.getByRole('tab', { name: /Templates/i }));

    expect(await screen.findByText(
      'Create your first memory policy to reuse tier and ranking settings.'
    )).toBeInTheDocument();
  });
});
