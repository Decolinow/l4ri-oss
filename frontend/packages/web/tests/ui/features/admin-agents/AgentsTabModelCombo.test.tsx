import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';

function jsonResponse(body: unknown) {
  return { ok: true, json: async () => body } as Response;
}

describe('AgentsTab model field', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(providers: unknown[]) {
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
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  async function openDrawerWithProvider(providers: Array<{ name: string }>) {
    global.fetch = mockFetch(providers) as unknown as typeof fetch;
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
    fireEvent.mouseDown(screen.getByLabelText('Provider'));
    fireEvent.click(await screen.findByRole('option', { name: providers[0].name }));
  }

  it('lists the models of the selected provider and accepts a custom model id', async () => {
    await openDrawerWithProvider([
      { name: 'acme', models: [{ id: 'acme-1', name: 'Acme One', supportedParameters: [] }, { id: 'acme-2', name: 'Acme Two', supportedParameters: [] }] },
    ] as never);

    await waitFor(() => expect(screen.getByText('Acme One (acme-1)')).toBeInTheDocument());
    fireEvent.mouseDown(screen.getByLabelText('Model'));
    expect(await screen.findByRole('option', { name: 'Acme Two (acme-2)' })).toBeInTheDocument();

    // A model the catalog does not list can still be typed.
    fireEvent.click(await screen.findByRole('option', { name: 'Custom model id…' }));
    const custom = await screen.findByLabelText('Model (custom)');
    fireEvent.change(custom, { target: { value: 'acme-experimental' } });
    expect((screen.getByLabelText('Model (custom)') as HTMLInputElement).value).toBe('acme-experimental');
  });

  it('preselects the model the provider is configured with instead of the first listed one', async () => {
    await openDrawerWithProvider([
      {
        name: 'acme',
        defaultModelId: 'acme-2',
        models: [{ id: 'acme-1', name: 'Acme One', supportedParameters: [] }, { id: 'acme-2', name: 'Acme Two', supportedParameters: [] }],
      },
    ] as never);

    await waitFor(() => expect(screen.getByText('Acme Two (acme-2)')).toBeInTheDocument());
  });

  it('falls back to a text field with a hint when the provider lists no model', async () => {
    await openDrawerWithProvider([{ name: 'bare', models: [] }] as never);

    const input = await screen.findByLabelText('Model');
    expect(input.tagName).toBe('INPUT');
    expect(screen.getByText(/catalog is unavailable/i)).toBeInTheDocument();
    fireEvent.change(input, { target: { value: 'my-model' } });
    expect((screen.getByLabelText('Model') as HTMLInputElement).value).toBe('my-model');
  });
});
