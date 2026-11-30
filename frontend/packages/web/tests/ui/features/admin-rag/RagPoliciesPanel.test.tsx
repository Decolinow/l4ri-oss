import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import RagPoliciesPanel from '../../../../dist/features/admin-rag/RagPoliciesPanel.js';
import { defaultChunkingOptions, defaultHybridSearchConfig } from '../../../../dist/types/index.js';
import { clickRowAction } from '../../rowActionHelper';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const policy = {
  id: 'policy-1',
  tenantId: 'default',
  name: 'Fast retrieval',
  description: 'Tuned for low latency.',
  hybridSearch: {
    ...defaultHybridSearchConfig,
    vectorEnabled: true,
    keywordEnabled: true,
  },
  chunking: null,
  queryLogEnabled: true,
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: 'admin',
};

describe('RagPoliciesPanel', () => {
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

      if (method === 'GET' && url.endsWith('/api/admin/rag/policies')) {
        return jsonResponse(policies);
      }

      if (method === 'POST' && url.endsWith('/api/admin/rag/policies')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({
          ...policy,
          ...body,
          id: 'policy-new',
          hybridSearch: body.hybridSearch || defaultHybridSearchConfig,
        });
      }

      if (method === 'PUT' && url.match(/\/api\/admin\/rag\/policies\/[^/]+$/)) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({
          ...policy,
          ...body,
          hybridSearch: body.hybridSearch || defaultHybridSearchConfig,
        });
      }

      if (method === 'DELETE' && url.match(/\/api\/admin\/rag\/policies\/[^/]+$/)) {
        record(method, url);
        return jsonResponse({});
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('lists policies with search modes and query-log badges', async () => {
    global.fetch = mockFetch({ policies: [policy] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Fast retrieval')).toBeInTheDocument();
    expect(screen.getByText('Vector + Keyword')).toBeInTheDocument();
    expect(screen.getByText('Enabled')).toBeInTheDocument();
  });

  it('shows the empty state when no policies exist', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(
      'Create your first RAG policy to reuse retrieval settings.'
    )).toBeInTheDocument();
  });

  it('creates a policy that inherits tenant defaults when not customized', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagPoliciesPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /New policy/i }));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Tenant default' } });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save policy/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('POST');
    expect(calls[0].body).toMatchObject({
      name: 'Tenant default',
      description: null,
      hybridSearch: null,
      chunking: null,
      queryLogEnabled: true,
    });
    expect(onNotice).toHaveBeenCalledWith('Policy Tenant default saved.');
  });

  it('persists a customized hybrid search config and chunking overrides', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      policies: [policy],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Fast retrieval'));
    fireEvent.click(screen.getByText('Keyword search'));
    fireEvent.click(screen.getByText('Override import chunking defaults'));
    fireEvent.change(screen.getByLabelText('Max tokens per chunk'), {
      target: { value: '800' },
    });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save policy/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].body).toMatchObject({
      name: 'Fast retrieval',
      hybridSearch: {
        ...defaultHybridSearchConfig,
        keywordEnabled: false,
      },
      chunking: {
        ...defaultChunkingOptions,
        maxTokensPerChunk: 800,
      },
      queryLogEnabled: true,
    });
  });

  it('shows the stored relevance floor, saves a changed one and sends null when it is emptied', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      policies: [{ ...policy, hybridSearch: { ...policy.hybridSearch, keywordEnabled: false, minScore: 0.45 } }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Fast retrieval'));
    const floor = screen.getByLabelText('Minimum score') as HTMLInputElement;
    expect(floor.value).toBe('0.45');

    fireEvent.change(floor, { target: { value: '0.3' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save policy/i }));
    });
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ hybridSearch: { minScore: 0.3 } });

    fireEvent.click(await screen.findByText('Fast retrieval'));
    fireEvent.change(screen.getByLabelText('Minimum score'), { target: { value: '' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save policy/i }));
    });
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1].body).toMatchObject({ hybridSearch: { minScore: null } });
  });

  it('asks the server to clear the stored chunking when the override is switched off', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      policies: [{ ...policy, chunking: defaultChunkingOptions }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagPoliciesPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Fast retrieval'));
    fireEvent.click(screen.getByText('Override import chunking defaults'));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save policy/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].body).toMatchObject({ chunking: null, clearChunking: true });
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
        <RagPoliciesPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Fast retrieval');
    await clickRowAction('Delete', 'Fast retrieval');
    // Query via role, not text, and scope to the dialog: antd's Modal.confirm
    // doesn't unmount a dismissed dialog immediately (it just becomes
    // display:none), so a second confirm() call later would leave two
    // elements matching the same content text - getByRole('dialog') is safe
    // because getByRole excludes inaccessible (display:none) elements.
    let confirmDialog = await screen.findByRole('dialog');
    expect(within(confirmDialog).getByText('Delete the policy Fast retrieval?')).toBeInTheDocument();
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    await clickRowAction('Delete', 'Fast retrieval');
    confirmDialog = await screen.findByRole('dialog');
    expect(within(confirmDialog).getByText('Delete the policy Fast retrieval?')).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('DELETE');
    expect(onNotice).toHaveBeenCalledWith('Policy deleted.');
  });
});
