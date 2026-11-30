import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import MemoryPoliciesPanel from '../../../../dist/features/admin-memory-policy/MemoryPoliciesPanel.js';
import { clickRowAction } from '../../rowActionHelper';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const policy = {
  id: 'memory-policy-1',
  tenantId: 'default',
  name: 'Recurring assistant',
  description: 'Keeps recent context fresh.',
  config: {
    activeTiers: ['FullText', 'Vector'],
    strategy: 'RecencyImportance',
    topKPerBackend: 20,
    finalTopK: 5,
    minScore: null,
    recencyHalfLifeHours: 24,
    importanceWeight: 0.4,
    enableCrossEncoderRerank: false,
    rerankModelId: null,
    autoInjectIntoContext: true,
    autoInjectTokenBudget: 1500,
  },
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: 'admin',
};

describe('MemoryPoliciesPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch({
    policies = [] as unknown[],
    record = () => undefined,
  }: {
    policies?: unknown[];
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

      if (method === 'GET' && url.endsWith('/api/admin/memory/policies')) {
        return jsonResponse(policies);
      }

      if (method === 'POST' && url.endsWith('/api/admin/memory/policies')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...policy, ...body, id: 'memory-policy-new' });
      }

      if (method === 'PUT' && url.match(/\/api\/admin\/memory\/policies\/[^/]+$/)) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...policy, ...body });
      }

      if (method === 'DELETE' && url.match(/\/api\/admin\/memory\/policies\/[^/]+$/)) {
        record(method, url);
        return jsonResponse({});
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('lists policies with tiers, ranking, and auto-inject badge', async () => {
    global.fetch = mockFetch({ policies: [policy] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Recurring assistant')).toBeInTheDocument();
    expect(screen.getByText('Full text + Vector')).toBeInTheDocument();
    expect(screen.getByText('Recency + importance · top 5')).toBeInTheDocument();
    expect(screen.getByText('On')).toBeInTheDocument();
  });

  it('shows the empty state when no policies exist', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(
      'Create your first memory policy to reuse tier and ranking settings.'
    )).toBeInTheDocument();
  });

  it('creates a policy with no custom config (tenant defaults apply)', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <MemoryPoliciesPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /New policy/i }));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Tenant default' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save memory policy$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      name: 'Tenant default',
      description: null,
      config: null,
    });
    expect(onNotice).toHaveBeenCalledWith('Policy Tenant default saved.');
  });

  it('persists a customized memory configuration', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      policies: [policy],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Recurring assistant'));
    fireEvent.click(screen.getByText('Graph'));
    fireEvent.change(screen.getByLabelText('Final results'), { target: { value: '8' } });
    fireEvent.click(screen.getByRole('switch', { name: 'Rerank with a model' }));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save memory policy$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].body).toMatchObject({
      name: 'Recurring assistant',
      config: {
        activeTiers: ['FullText', 'Vector', 'Graph'],
        finalTopK: 8,
        enableCrossEncoderRerank: true,
      },
    });
  });

  it('deletes a policy only after the confirmation is accepted', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      policies: [policy],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <MemoryPoliciesPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Recurring assistant');
    await clickRowAction('Delete', 'Recurring assistant');
    // Query via role, not text, and scope to the dialog: antd's Modal.confirm
    // doesn't unmount a dismissed dialog immediately (it just becomes
    // display:none), so a second confirm() call later would leave two
    // elements matching the same content text - getByRole('dialog') is safe
    // because getByRole excludes inaccessible (display:none) elements.
    let confirmDialog = await screen.findByRole('dialog');
    expect(within(confirmDialog).getByText('Delete the policy Recurring assistant?')).toBeInTheDocument();
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
    // Wait for the cancelled dialog to actually leave the accessibility tree
    // before opening a new one, so the next findByRole('dialog') can't race
    // and grab the old (closing) instance instead of the new one.
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    await clickRowAction('Delete', 'Recurring assistant');
    confirmDialog = await screen.findByRole('dialog');
    expect(within(confirmDialog).getByText('Delete the policy Recurring assistant?')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('DELETE');
    expect(onNotice).toHaveBeenCalledWith('Policy deleted.');
  });

  it('uses switches for the on/off settings and checkboxes only to pick the tiers', async () => {
    global.fetch = mockFetch({ policies: [policy] }) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Recurring assistant'));

    expect(screen.getByRole('switch', { name: 'Customize memory configuration' })).toBeChecked();
    expect(screen.getByRole('switch', { name: 'Rerank with a model' })).not.toBeChecked();
    expect(screen.getByRole('switch', { name: 'Auto-inject into context' })).toBeChecked();
    expect(screen.getAllByRole('checkbox').map((box) => box.closest('label')?.textContent)).toEqual(['FullText', 'Vector', 'Graph']);
  });

  describe('template parity with the ranking policy screen', () => {
    it('offers the same retrieval knobs as the tenant ranking screen', async () => {
      global.fetch = mockFetch({ policies: [policy] }) as unknown as typeof fetch;
      render(<AuthProvider><MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);
      fireEvent.click(await screen.findByText('Recurring assistant'));
      for (const label of ['Strategy', 'Minimum score', 'Candidates per backend', 'Final results', 'Vector weight', 'Full text weight', 'Graph weight', 'RRF k', 'Recency half-life (hours)', 'Importance weight', 'Auto-inject token budget']) {
        expect(screen.getByLabelText(label)).toBeInTheDocument();
      }
      expect(screen.getByRole('switch', { name: 'Use the previous message for short follow-ups' })).toBeChecked();
      expect(screen.getByLabelText('Vector weight')).toBeDisabled();
      expect(document.body.textContent).not.toMatch(/cross-encoder/i);
    });

    it('refuses the values the server refuses, with its message, and blocks the save', async () => {
      const calls: Array<{ method: string; url: string; body?: unknown }> = [];
      global.fetch = mockFetch({ policies: [policy], record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;
      render(<AuthProvider><MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);
      fireEvent.click(await screen.findByText('Recurring assistant'));
      const saveButton = () => screen.getByRole('button', { name: /Save memory policy$/i });

      fireEvent.change(screen.getByLabelText('Final results'), { target: { value: '21' } });
      expect((await screen.findAllByText('FinalTopK must be between 1 and 20.')).length).toBeGreaterThan(0);
      expect(saveButton()).toBeDisabled();
      fireEvent.change(screen.getByLabelText('Final results'), { target: { value: '5' } });
      fireEvent.change(screen.getByLabelText('Candidates per backend'), { target: { value: '100' } });
      expect((await screen.findAllByText('TopKPerBackend must be between 1 and 50.')).length).toBeGreaterThan(0);
      expect(saveButton()).toBeDisabled();
      fireEvent.change(screen.getByLabelText('Candidates per backend'), { target: { value: '50' } });
      fireEvent.change(screen.getByLabelText('Minimum score'), { target: { value: '2' } });
      expect((await screen.findAllByText('MinScore must be between 0 and 1 when provided.')).length).toBeGreaterThan(0);
      expect(saveButton()).toBeDisabled();
      fireEvent.change(screen.getByLabelText('Minimum score'), { target: { value: '0.2' } });
      await waitFor(() => expect(saveButton()).toBeEnabled());
      expect(calls).toHaveLength(0);
    });

    it('refuses a template without a tier', async () => {
      global.fetch = mockFetch({ policies: [policy] }) as unknown as typeof fetch;
      render(<AuthProvider><MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);
      fireEvent.click(await screen.findByText('Recurring assistant'));
      fireEvent.click(screen.getByText('FullText'));
      fireEvent.click(screen.getByText('Vector'));
      expect(await screen.findByText('ActiveTiers must list at least one tier.')).toBeInTheDocument();
      expect(screen.getByRole('button', { name: /Save memory policy$/i })).toBeDisabled();
    });

    it('saves every retrieval field of the template', async () => {
      const calls: Array<{ method: string; url: string; body?: unknown }> = [];
      global.fetch = mockFetch({ policies: [policy], record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;
      render(<AuthProvider><MemoryPoliciesPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);
      fireEvent.click(await screen.findByText('Recurring assistant'));
      fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Strategy' }));
      fireEvent.click(await screen.findByRole('option', { name: 'Reciprocal rank fusion' }));
      fireEvent.change(screen.getByLabelText('Vector weight'), { target: { value: '0.8' } });
      fireEvent.change(screen.getByLabelText('RRF k'), { target: { value: '90' } });
      fireEvent.change(screen.getByLabelText('Minimum score'), { target: { value: '0.15' } });
      fireEvent.click(screen.getByRole('switch', { name: 'Rerank with a model' }));
      fireEvent.change(screen.getByLabelText('Rerank model'), { target: { value: 'anthropic' } });
      fireEvent.change(screen.getByLabelText('Candidates to rerank'), { target: { value: '12' } });
      fireEvent.click(screen.getByRole('switch', { name: 'Use the previous message for short follow-ups' }));

      await act(async () => { fireEvent.click(screen.getByRole('button', { name: /Save memory policy$/i })); });
      await waitFor(() => expect(calls).toHaveLength(1));
      expect(calls[0].body).toMatchObject({
        config: {
          activeTiers: ['FullText', 'Vector'],
          strategy: 'ReciprocalRankFusion',
          minScore: 0.15,
          tierWeights: { vector: 0.8 },
          rrfK: 90,
          enableCrossEncoderRerank: true,
          rerankModelId: 'anthropic',
          rerankCandidates: 12,
          autoInjectUsePreviousMessage: false,
          autoInjectTokenBudget: 1500,
        },
      });
    });
  });
});
