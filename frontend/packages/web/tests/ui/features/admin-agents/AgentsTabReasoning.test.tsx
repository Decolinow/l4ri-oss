import React from 'react';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import {
  buildReasoningFields,
  reasoningEffortChoices,
  storedDelegationMode,
} from '../../../../dist/features/admin-agents/agentReasoning.js';

// AgentsTab is a large form; mounting it exceeds the default per-test and per-wait budgets.
vi.setConfig({ testTimeout: 90000 });
configure({ asyncUtilTimeout: 10000 });

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const baseAgent = {
  id: 'agent-1',
  name: 'Writer',
  description: 'Writes things',
  systemPrompt: 'You write.',
  chatClientName: 'openrouter',
  modelId: 'openai/gpt-4o-mini',
  isEnabled: true,
  isShared: false,
  toolNames: [],
  knowledgeBases: [],
  tags: [],
  delegationTargetIds: [],
};

const providers = [
  { name: 'openrouter', models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', supportedParameters: [] }] },
  {
    name: 'anthropic',
    models: [
      {
        id: 'claude-x',
        name: 'Claude X',
        supportedParameters: ['reasoning', 'reasoning_effort'],
        capabilities: { 'effort.low': true, 'effort.high': true, 'effort.xhigh': true, 'thinking.disabled': true },
      },
      {
        id: 'claude-y',
        name: 'Claude Y',
        supportedParameters: ['reasoning', 'reasoning_effort'],
        capabilities: { 'effort.medium': true, 'thinking.disabled': false },
      },
    ],
  },
];

describe('reasoning helpers', () => {
  it('offers the full enum when the catalog declares no efforts', () => {
    const choices = reasoningEffortChoices(undefined);
    expect(choices.declared).toBe(false);
    expect(choices.choices.map((choice: { value: string }) => choice.value)).toEqual(['None', 'Low', 'Medium', 'High', 'ExtraHigh']);
    expect(reasoningEffortChoices({ id: 'm', name: 'm', supportedParameters: [] }).declared).toBe(false);
  });

  it('offers only the declared levels, with Off unless the model cannot disable thinking', () => {
    const open = reasoningEffortChoices(providers[1].models[0] as never);
    expect(open.declared).toBe(true);
    expect(open.choices.map((choice: { value: string }) => choice.value)).toEqual(['None', 'Low', 'High', 'ExtraHigh']);
    const locked = reasoningEffortChoices(providers[1].models[1] as never);
    expect(locked.choices.map((choice: { value: string }) => choice.value)).toEqual(['Medium']);
  });

  it('sends a changed value, a clear flag for a removed value, and nothing when unchanged or for a CLI agent', () => {
    expect(buildReasoningFields({ reasoningEffort: 'High', reasoningOutput: '' }, undefined, false))
      .toEqual({ reasoningEffort: 'High' });
    expect(buildReasoningFields({ reasoningEffort: '', reasoningOutput: '' }, { reasoningEffort: 'Low', reasoningOutput: 'Full' }, false))
      .toEqual({ clearReasoningEffort: true, clearReasoningOutput: true });
    expect(buildReasoningFields({ reasoningEffort: 'Low', reasoningOutput: 'Full' }, { reasoningEffort: 'Low', reasoningOutput: 'Full' }, false))
      .toEqual({});
    expect(buildReasoningFields({ reasoningEffort: 'High', reasoningOutput: 'Summary' }, undefined, true)).toEqual({});
  });

  it('reads the delegation mode, falling back to the legacy flag', () => {
    expect(storedDelegationMode({ delegationMode: 'FirstLevelAgents' as never })).toBe('FirstLevelAgents');
    expect(storedDelegationMode({ autoDelegateToAllAgents: true })).toBe('AllVisibleAgents');
    expect(storedDelegationMode({})).toBe('Explicit');
  });
});

describe('AgentsTab reasoning and delegation controls', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(agent: Record<string, unknown>, onSave: (body: any) => void) {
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
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      if (method === 'PUT' && url.endsWith('/api/admin/agents/agent-1')) {
        const body = JSON.parse(String(init?.body));
        onSave(body);
        return jsonResponse({ ...agent, ...body });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab(agent: Record<string, unknown>, onNotice: (notice: string) => void = () => undefined) {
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
          onNotice={onNotice}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  async function openEditor() {
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    await screen.findByLabelText('Reasoning effort');
  }

  async function choose(label: string, option: string | RegExp) {
    fireEvent.mouseDown(screen.getByLabelText(label));
    fireEvent.click(await screen.findByRole('option', { name: option }));
  }

  it('sends no reasoning or delegation conflict when the agent is saved untouched', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(baseAgent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(baseAgent);
    await openEditor();
    fireEvent.click(await screen.findByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    for (const member of ['reasoningEffort', 'reasoningOutput', 'clearReasoningEffort', 'clearReasoningOutput', 'autoDelegateToAllAgents']) {
      expect(member in saves[0]).toBe(false);
    }
    expect(saves[0].delegationMode).toBe('Explicit');
  });

  it('offers the full effort enum for a model without declared levels and sends the chosen values', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch(baseAgent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(baseAgent);
    await openEditor();
    fireEvent.mouseDown(screen.getByLabelText('Reasoning effort'));
    const names = (await screen.findAllByRole('option')).map((option) => option.textContent);
    expect(names).toEqual(expect.arrayContaining(['Off (no reasoning)', 'Low', 'Medium', 'High', 'Extra high']));
    fireEvent.click(await screen.findByRole('option', { name: 'Medium' }));
    await choose('Reasoning output', 'Summary');
    expect(screen.getByText(/does not declare its levels/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].reasoningEffort).toBe('Medium');
    expect(saves[0].reasoningOutput).toBe('Summary');
  });

  it('says what a saved agent asks for that will not be applied', async () => {
    const saved = mockFetch(baseAgent, () => undefined);
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const response = await saved(input, init);
      if (init?.method !== 'PUT') return response;
      return jsonResponse({ ...(await response.json()), warnings: ['The temperature of this agent will not be applied.'] });
    }) as unknown as typeof fetch;
    const notices: string[] = [];

    renderTab(baseAgent, (notice) => notices.push(notice));
    await openEditor();
    fireEvent.click(await screen.findByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(notices).toEqual(['Agent Writer saved. The temperature of this agent will not be applied.']));
  });

  it('offers only the levels a model declares', async () => {
    const agent = { ...baseAgent, chatClientName: 'anthropic', modelId: 'claude-x' };
    global.fetch = mockFetch(agent, () => undefined) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();
    fireEvent.mouseDown(screen.getByLabelText('Reasoning effort'));
    const listbox = await screen.findByRole('listbox');
    const names = within(listbox).getAllByRole('option').map((option) => option.textContent);
    expect(names).toEqual(['Not set (provider default)', 'Off (no reasoning)', 'Low', 'High', 'Extra high']);
    expect(screen.getByText(/levels this model declares/)).toBeInTheDocument();
  });

  it('asks to clear a stored effort when it is set back to not set, and keeps an untouched output', async () => {
    const agent = { ...baseAgent, reasoningEffort: 'High', reasoningOutput: 'Full' };
    const saves: any[] = [];
    global.fetch = mockFetch(agent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();
    await choose('Reasoning effort', 'Not set (provider default)');
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].clearReasoningEffort).toBe(true);
    expect('reasoningEffort' in saves[0]).toBe(false);
    expect('reasoningOutput' in saves[0]).toBe(false);
    expect('clearReasoningOutput' in saves[0]).toBe(false);
  });

  it('sends the delegation mode instead of the legacy flag and shows what each mode does', async () => {
    const agent = { ...baseAgent, delegationMode: 'FirstLevelAgents' };
    const saves: any[] = [];
    global.fetch = mockFetch(agent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();
    expect(screen.getByText(/Replaces the selected list with the agents no other agent delegates to/)).toBeInTheDocument();
    await choose('Delegation mode', 'All visible agents');
    expect(screen.getByText(/Also offers the newest enabled agents/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].delegationMode).toBe('AllVisibleAgents');
    expect('autoDelegateToAllAgents' in saves[0]).toBe(false);
  });

  it('keeps a stored first-level mode when the agent is saved untouched', async () => {
    const agent = { ...baseAgent, delegationMode: 'FirstLevelAgents' };
    const saves: any[] = [];
    global.fetch = mockFetch(agent, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab(agent);
    await openEditor();
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));
    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].delegationMode).toBe('FirstLevelAgents');
  });

  it('does not offer reasoning for a CLI agent', async () => {
    const cliAgent = { ...baseAgent, executionKind: 'claude-code', executionProfileId: 'p', providerConnectionId: 'c' };
    global.fetch = mockFetch(cliAgent, () => undefined) as unknown as typeof fetch;

    renderTab(cliAgent);
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    await screen.findByRole('heading', { name: 'Identity and model' });
    expect(screen.queryByLabelText('Reasoning effort')).toBeNull();
    expect(screen.queryByLabelText('Reasoning output')).toBeNull();
  });
});
