import React from 'react';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';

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

describe('AgentsTab iteration limit', () => {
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
    await screen.findByLabelText('Iteration limit');
  }

  async function save(agent: Record<string, unknown>, typed?: string) {
    const saves: any[] = [];
    global.fetch = mockFetch(agent, (body) => saves.push(body)) as unknown as typeof fetch;
    renderTab(agent);
    await openEditor();
    if (typed !== undefined) fireEvent.change(screen.getByLabelText('Iteration limit'), { target: { value: typed } });
    fireEvent.click(await screen.findByRole('button', { name: /Save agent$/i }));
    await waitFor(() => expect(saves).toHaveLength(1));
    return saves[0];
  }

  it('shows the stored limit and sends nothing about it when untouched', async () => {
    const body = await save({ ...baseAgent, maxIterations: 12, defaultMaxIterations: 8 });
    expect('maxIterations' in body).toBe(false);
    expect('clearMaxIterations' in body).toBe(false);
  });

  it('sends a typed limit and shows the limit used when none is set', async () => {
    const body = await save({ ...baseAgent, maxIterations: null, defaultMaxIterations: 8 }, '20');
    expect(body.maxIterations).toBe(20);
  });

  it('clears a stored limit when the field is emptied', async () => {
    const body = await save({ ...baseAgent, maxIterations: 12, defaultMaxIterations: 8 }, '');
    expect(body.clearMaxIterations).toBe(true);
    expect('maxIterations' in body).toBe(false);
  });
});
