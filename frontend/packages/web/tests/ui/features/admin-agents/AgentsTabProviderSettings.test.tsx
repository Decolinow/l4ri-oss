import React from 'react';
import { configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import {
  buildProviderOptionsFields,
  pruneProviderOptions,
  readProviderOptions,
  setProviderOption,
  toParameterDefinition,
} from '../../../../dist/features/admin-agents/agentProviderOptions.js';

// AgentsTab is a large form; mounting it exceeds the default per-test and per-wait budgets.
vi.setConfig({ testTimeout: 90000 });
configure({ asyncUtilTimeout: 10000 });

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const timeoutOption = {
  name: 'TimeoutSeconds',
  displayName: 'Request timeout',
  description: 'Maximum time to wait for a provider request.',
  type: 'int',
  min: 1,
  max: 3600,
  unit: 'seconds',
  isCeiling: true,
  isHostPinned: false,
  providerValue: '600',
};

const cachingOption = {
  name: 'PromptCaching',
  displayName: 'Prompt caching',
  description: 'Cache the prompt prefix.',
  type: 'bool',
  isCeiling: false,
  isHostPinned: false,
  providerValue: 'false',
};

const ttlOption = {
  name: 'CacheTtl',
  displayName: 'Cache TTL',
  type: 'enum',
  allowedValues: [{ value: '5m', label: '5m' }, { value: '1h', label: '1h' }],
  isCeiling: false,
  isHostPinned: false,
  providerValue: '5m',
};

const optionsByProvider: Record<string, unknown[]> = {
  openrouter: [timeoutOption],
  anthropic: [cachingOption, ttlOption],
  plain: [],
  // Six settings: the first three stay in view, the rest sit under "Advanced settings".
  many: ['A', 'B', 'C', 'D', 'E', 'F'].map((letter) => ({
    name: `Option${letter}`,
    displayName: `Setting ${letter}`,
    type: 'string',
    isCeiling: false,
    isHostPinned: false,
    providerValue: null,
  })),
};

const providers = ['openrouter', 'anthropic', 'plain', 'many'].map((name) => ({
  name,
  models: [{ id: `${name}-model`, name: `${name} model`, supportedParameters: [] }],
}));

const baseAgent = {
  id: 'agent-1',
  name: 'Writer',
  description: 'Writes things',
  systemPrompt: 'You write.',
  chatClientName: 'openrouter',
  modelId: 'openrouter-model',
  isEnabled: true,
  isShared: false,
  toolNames: [],
  knowledgeBases: [],
  tags: [],
  delegationTargetIds: [],
};

describe('provider option helpers', () => {
  const options = [timeoutOption, cachingOption] as never[];

  it('reads an unexpected body as no options', () => {
    expect(readProviderOptions([])).toEqual([]);
    expect(readProviderOptions(null)).toEqual([]);
    expect(readProviderOptions({ options: [timeoutOption] })).toHaveLength(1);
  });

  it('lowers the maximum of a ceiling setting to the value an operator set', () => {
    const limited = { ...timeoutOption, limit: '300' };
    expect(toParameterDefinition(limited as never).max).toBe(300);
    expect(toParameterDefinition({ ...timeoutOption, limit: '9000' } as never).max).toBe(3600);
    expect(toParameterDefinition({ ...timeoutOption, limit: null } as never).max).toBe(3600);
    expect(toParameterDefinition({ ...timeoutOption, isCeiling: false, limit: '300' } as never).max).toBe(3600);
  });

  it('maps an option to the typed parameter control, with the provider value as the default', () => {
    const parameter = toParameterDefinition(timeoutOption as never);
    expect(parameter.type).toBe('int');
    expect(parameter.defaultValue).toBe('600');
    expect(parameter.isSecret).toBe(false);
    expect(parameter.max).toBe(3600);
  });

  it('drops the keys the provider no longer offers and keeps the others with the descriptor casing', () => {
    const { kept, dropped } = pruneProviderOptions({ timeoutseconds: '90', Gone: '1' }, options);
    expect(kept).toEqual({ TimeoutSeconds: '90' });
    expect(dropped).toEqual(['Gone']);
  });

  it('keeps a value scoped to one model and drops it with its parameter', () => {
    const { kept, dropped } = pruneProviderOptions({ 'timeoutseconds|some-model': '90', 'Gone|some-model': '1' }, options);
    expect(kept).toEqual({ 'TimeoutSeconds|some-model': '90' });
    expect(dropped).toEqual(['Gone|some-model']);
  });

  it('drops a setting the host now pins', () => {
    const pinned = [{ ...timeoutOption, isHostPinned: true }] as never[];
    expect(pruneProviderOptions({ TimeoutSeconds: '90' }, pinned).dropped).toEqual(['TimeoutSeconds']);
  });

  it('sets, replaces and removes a value; an empty value means the provider default', () => {
    expect(setProviderOption({}, 'TimeoutSeconds', '90')).toEqual({ TimeoutSeconds: '90' });
    expect(setProviderOption({ timeoutseconds: '90' }, 'TimeoutSeconds', '120')).toEqual({ TimeoutSeconds: '120' });
    expect(setProviderOption({ TimeoutSeconds: '90' }, 'TimeoutSeconds', ' ')).toEqual({});
  });

  it('sends the map only when it changed, an empty map to clear, and nothing for a CLI agent', () => {
    expect(buildProviderOptionsFields({}, undefined, false)).toEqual({});
    expect(buildProviderOptionsFields({ TimeoutSeconds: '90' }, { TimeoutSeconds: '90' }, false)).toEqual({});
    expect(buildProviderOptionsFields({ TimeoutSeconds: '120' }, { TimeoutSeconds: '90' }, false))
      .toEqual({ providerOptions: { TimeoutSeconds: '120' } });
    expect(buildProviderOptionsFields({}, { TimeoutSeconds: '90' }, false)).toEqual({ providerOptions: {} });
    expect(buildProviderOptionsFields({ TimeoutSeconds: '90' }, undefined, true)).toEqual({});
  });
});

describe('AgentsTab provider settings for this agent', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(agent: Record<string, unknown>, onSave: (body: any) => void, requested: string[] = []) {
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
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) return jsonResponse(providers);
      const optionsMatch = /\/api\/admin\/agent-providers\/([^/]+)\/options$/.exec(url);
      if (method === 'GET' && optionsMatch) {
        const name = decodeURIComponent(optionsMatch[1]);
        requested.push(name);
        return jsonResponse({ provider: name, available: true, options: optionsByProvider[name] ?? [] });
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      if (method === 'PUT' && url.endsWith('/api/admin/agents/agent-1')) {
        const body = JSON.parse(String(init?.body));
        onSave(body);
        return jsonResponse({ ...agent, ...body });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab(agent: Record<string, unknown>) {
    return render(
      <AuthProvider>
        <AgentsTab
          agents={[agent] as never}
          onAgentsChange={() => undefined}
          users={[]}
          tools={[]}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  async function openEditor() {
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    await screen.findByText('Provider settings for this agent');
  }

  it('shows the settings the provider offers with its value as the default and sends nothing when untouched', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(baseAgent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(baseAgent);
    await openEditor();

    expect(await screen.findByLabelText('Request timeout')).toBeInTheDocument();
    expect(screen.getByText(/Default: 600 seconds/)).toBeInTheDocument();
    // No operator value is set, so the default is not shown as a limit.
    expect(screen.queryByText(/not raise it above/)).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    await waitFor(() => expect(saves).toHaveLength(1));
    expect('providerOptions' in saves[0]).toBe(false);
  });

  it('keeps the first settings in view and the rest under Advanced, never hiding one the agent changes', async () => {
    const agent = { ...baseAgent, chatClientName: 'many', modelId: 'many-model', providerOptions: { OptionE: 'x' } };
    global.fetch = mockFetch(agent, () => undefined) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();

    expect(await screen.findByLabelText('Setting A')).toBeInTheDocument();
    expect(screen.getByLabelText('Setting C')).toBeInTheDocument();
    // The changed setting stays in plain view even though it is the fifth one.
    expect(screen.getByLabelText('Setting E')).toHaveValue('x');
    // The two untouched ones are folded into one disclosure.
    expect(screen.getByText('Advanced settings (2)')).toBeInTheDocument();
    expect(screen.queryByLabelText('Setting D')).toBeNull();
    fireEvent.click(screen.getByText('Advanced settings (2)'));
    expect(await screen.findByLabelText('Setting D')).toBeInTheDocument();
    expect(screen.getByLabelText('Setting F')).toBeInTheDocument();
  });

  it('shows no Advanced disclosure for a short list, and puts Reset to default right after the control', async () => {
    const agent = { ...baseAgent, providerOptions: { TimeoutSeconds: '90' } };
    global.fetch = mockFetch(agent, () => undefined) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();

    const control = await screen.findByLabelText('Request timeout');
    expect(screen.queryByText(/Advanced settings/)).toBeNull();
    const row = control.closest('.agent-provider-setting') as HTMLElement;
    expect(row).not.toBeNull();
    const reset = screen.getByRole('button', { name: 'Reset Request timeout to the provider default' });
    expect(row).toContainElement(reset);
    // The control wrapper comes first and the reset follows it in the same row, so it is not pushed to the far edge.
    expect(control.closest('.agent-provider-setting__control')?.nextElementSibling).toBe(reset);
  });

  it('sends only the changed value', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(baseAgent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(baseAgent);
    await openEditor();
    fireEvent.change(await screen.findByLabelText('Request timeout'), { target: { value: '120' } });
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].providerOptions).toEqual({ TimeoutSeconds: '120' });
  });

  it('resets a stored value to the provider default and clears it on save', async () => {
    const agent = { ...baseAgent, providerOptions: { TimeoutSeconds: '90' } };
    const saves: any[] = [];
    global.fetch = mockFetch(agent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();
    expect(await screen.findByDisplayValue('90')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Reset Request timeout to the provider default' }));
    await waitFor(() => expect(screen.queryByDisplayValue('90')).toBeNull());
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].providerOptions).toEqual({});
  });

  it('drops a stored setting the provider no longer offers, with a notice', async () => {
    const agent = { ...baseAgent, providerOptions: { TimeoutSeconds: '90', Removed: '1' } };
    const saves: any[] = [];
    global.fetch = mockFetch(agent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();
    expect(await screen.findByText(/Removed settings that no longer apply to openrouter: Removed/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].providerOptions).toEqual({ TimeoutSeconds: '90' });
  });

  it('shows no section for a provider that offers nothing', async () => {
    const agent = { ...baseAgent, chatClientName: 'plain', modelId: 'plain-model' };
    const requested: string[] = [];
    global.fetch = mockFetch(agent, () => undefined, requested) as unknown as typeof fetch;

    renderTab(agent);
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    await screen.findByText('Reasoning');
    await waitFor(() => expect(requested).toContain('plain'));
    expect(screen.queryByText('Provider settings for this agent')).toBeNull();
  });

  it('changing the provider clears the settings, says so and loads the new list', async () => {
    const agent = { ...baseAgent, providerOptions: { TimeoutSeconds: '90' } };
    const saves: any[] = [];
    const requested: string[] = [];
    global.fetch = mockFetch(agent, (body) => saves.push(body), requested) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();
    await screen.findByLabelText('Request timeout');
    fireEvent.mouseDown(screen.getByLabelText('Provider'));
    fireEvent.click(await screen.findByRole('option', { name: 'anthropic' }));

    expect(await screen.findByText(/Cleared 1 provider setting of the previous provider/)).toBeInTheDocument();
    expect(await screen.findByLabelText('Prompt caching')).toBeInTheDocument();
    expect(screen.getByLabelText('Cache TTL')).toBeInTheDocument();
    expect(screen.queryByLabelText('Request timeout')).toBeNull();
    expect(requested).toContain('anthropic');

    fireEvent.click(screen.getByLabelText('Prompt caching'));
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].chatClientName).toBe('anthropic');
    expect(saves[0].providerOptions).toEqual({ PromptCaching: 'true' });
  });

  it('does not carry the notice or the values of one agent over to the next agent of the same provider', async () => {
    const first = { ...baseAgent, id: 'agent-1', name: 'Alpha', providerOptions: { TimeoutSeconds: '90', Removed: '1' } };
    const second = { ...baseAgent, id: 'agent-2', name: 'Beta' };
    global.fetch = mockFetch(first, () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <AgentsTab
          agents={[first, second] as never}
          onAgentsChange={() => undefined}
          users={[]}
          tools={[]}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>
    );
    const editButtons = await screen.findAllByRole('button', { name: /edit/i });
    fireEvent.click(editButtons[0]);
    expect(await screen.findByText(/Removed settings that no longer apply to openrouter: Removed/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /^Cancel$/i }));
    await waitFor(() => expect(screen.queryByText('Provider settings for this agent')).toBeNull());

    fireEvent.click((await screen.findAllByRole('button', { name: /edit/i }))[1]);
    await screen.findByLabelText('Request timeout');
    expect(screen.queryByText(/Removed settings that no longer apply/)).toBeNull();
    expect(screen.queryByDisplayValue('90')).toBeNull();
  });

  it('does not offer provider settings for a CLI agent', async () => {
    const cliAgent = { ...baseAgent, executionKind: 'claude-code', executionProfileId: 'p', providerConnectionId: 'c' };
    const requested: string[] = [];
    global.fetch = mockFetch(cliAgent, () => undefined, requested) as unknown as typeof fetch;

    renderTab(cliAgent);
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    await screen.findByRole('heading', { name: 'Identity and model' });
    expect(screen.queryByText('Provider settings for this agent')).toBeNull();
    expect(requested).toHaveLength(0);
  });
});
