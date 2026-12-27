import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const skills = [
  { key: 'summarise', displayName: 'Summarise', description: 'Short answers', isEnabled: true },
  { key: 'retired', displayName: 'Retired', description: 'Old', isEnabled: false },
];

const agent = {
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
  // One binding on an enabled skill (switched off) and one on a skill that is no longer selectable.
  skillBindings: [
    { skillKey: 'summarise', isEnabled: false, toolOverride: ['read_file'] },
    { skillKey: 'retired', isEnabled: true, toolOverride: null },
  ],
};

describe('AgentsTab skill bindings', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(skillList: unknown[], onSave: (method: string, url: string, body: any) => void) {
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
      if (method === 'GET' && url.endsWith('/api/admin/tools')) return jsonResponse([]);
      if (method === 'GET' && url.endsWith('/api/admin/skills')) return jsonResponse(skillList);
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) {
        return jsonResponse([
          { name: 'openrouter', models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', supportedParameters: [] }] },
        ]);
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      if (method === 'PUT' && url.endsWith('/api/admin/agents/agent-1')) {
        const body = JSON.parse(String(init?.body));
        onSave(method, url, body);
        return jsonResponse({ ...agent, ...body });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab() {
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

  it('keeps existing bindings, including ones on skills that are no longer selectable, when an agent is saved', async () => {
    const saves: Array<{ method: string; url: string; body: any }> = [];
    global.fetch = mockFetch(skills, (method, url, body) => saves.push({ method, url, body })) as unknown as typeof fetch;

    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    fireEvent.click(await screen.findByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].body.skillBindings).toEqual([
      { skillKey: 'summarise', isEnabled: false, toolOverride: ['read_file'] },
      { skillKey: 'retired', isEnabled: true, toolOverride: null },
    ]);
  });

  it('tells the administrator when the tenant has no skills to bind', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));

    expect(await screen.findByText('No skills are available for this organization.')).toBeInTheDocument();
  });
});
