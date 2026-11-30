import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

describe('AgentsTab provider field of a new agent', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(providers: unknown[] | 'fail', saves: unknown[]) {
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
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) {
        if (providers === 'fail') throw new Error('providers unavailable');
        return jsonResponse(providers);
      }
      if (method === 'POST' && url.endsWith('/api/admin/agents')) {
        saves.push(JSON.parse(String(init?.body)));
        return jsonResponse({ id: 'agent-new' });
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  async function openNewAgentDrawer() {
    render(
      <AuthProvider>
        <AgentsTab
          agents={[] as never}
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
    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));
    await screen.findByRole('dialog');
  }

  function fillRequiredFieldsExceptProvider() {
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Support Bot' } });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: 'Handles support tickets.' } });
  }

  it('shows a placeholder, not a preselected provider, and says that a model provider must be selected', async () => {
    const saves: unknown[] = [];
    global.fetch = mockFetch(
      [{ name: 'local-echo', models: [{ id: 'echo', name: 'Echo', supportedParameters: [] }] }],
      saves,
    ) as unknown as typeof fetch;

    await openNewAgentDrawer();
    fillRequiredFieldsExceptProvider();

    // No hard-coded provider name is shown as if it were a selected value.
    expect(screen.queryByText('OpenRouter')).not.toBeInTheDocument();
    const placeholder = await screen.findByText('Select a model provider');
    expect(placeholder).toHaveClass('ant-select-placeholder');

    // The footer names the missing field and the save button is not available.
    expect(screen.getByText(/Required:.*Model provider/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Save agent$/i })).toBeDisabled();

    // Choosing a provider clears the reason from the footer.
    fireEvent.mouseDown(screen.getByLabelText('Provider'));
    fireEvent.click(await screen.findByRole('option', { name: 'local-echo' }));
    await waitFor(() => expect(screen.queryByText(/Model provider/)).not.toBeInTheDocument());
    expect(screen.queryByText('Select a model provider')).not.toBeInTheDocument();
    expect(saves).toHaveLength(0);
  });

  it('does not offer a provider that was never loaded and never sends a save without one', async () => {
    const saves: unknown[] = [];
    global.fetch = mockFetch('fail', saves) as unknown as typeof fetch;

    await openNewAgentDrawer();
    fillRequiredFieldsExceptProvider();

    expect(screen.queryByText('OpenRouter')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Save agent$/i })).toBeDisabled();
    expect(screen.getByText(/Required:.*Model provider/)).toBeInTheDocument();
    expect(saves).toHaveLength(0);
  });
});
