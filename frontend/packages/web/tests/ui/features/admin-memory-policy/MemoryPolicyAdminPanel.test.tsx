import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import MemoryPolicyAdminPanel from '../../../../dist/features/admin-memory-policy/MemoryPolicyAdminPanel.js';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const tenantPolicy = {
  tenantId: 'default',
  agentId: null,
  isEnabled: true,
  retentionDays: 30,
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: 'admin',
};

const tenantRankingPolicy = {
  tenantId: 'default',
  agentId: null,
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
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: 'system',
};

function createFetchMock(overrides?: {
  rankingPolicy?: typeof tenantRankingPolicy;
  onPutRanking?: (body: unknown) => void;
  /** The ranking PUT is refused (the governance PUT before it already succeeded). */
  failRankingPut?: boolean;
  /** Fields the server stores differently from what the form sent (for example a value it normalised). */
  governancePutOverride?: Record<string, unknown>;
}) {
  const putCalls: Array<{ url: string; body: unknown }> = [];
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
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

    if (method === 'GET' && url.endsWith('/api/admin/memory-policy')) {
      return jsonResponse(tenantPolicy);
    }

    if (method === 'GET' && url.endsWith('/api/admin/memory/ranking-policy')) {
      return jsonResponse(overrides?.rankingPolicy ?? tenantRankingPolicy);
    }

    if (method === 'PUT' && url.endsWith('/api/admin/memory-policy')) {
      const body = JSON.parse(String(init?.body));
      putCalls.push({ url, body });
      return jsonResponse({ ...tenantPolicy, ...body, ...overrides?.governancePutOverride });
    }

    if (method === 'PUT' && url.endsWith('/api/admin/memory/ranking-policy')) {
      const body = JSON.parse(String(init?.body));
      putCalls.push({ url, body });
      if (overrides?.failRankingPut) {
        return jsonResponse({ message: 'ranking store down' }, false);
      }

      overrides?.onPutRanking?.(body);
      return jsonResponse({ ...(overrides?.rankingPolicy ?? tenantRankingPolicy), ...body });
    }

    if (url.includes('/api/admin/agents')) {
      return jsonResponse([]);
    }

    if (url.includes('/api/admin/memory-policy/audit')) {
      return jsonResponse([
        {
          id: 'a1',
          tenantId: 'default',
          userId: 'user-1',
          action: 'Write',
          detail: 'Saved a preference.',
          timestamp: '2026-01-02T00:00:00Z',
        },
        {
          id: 'a2',
          tenantId: 'default',
          userId: 'user-1',
          action: 'Write',
          detail: '[deleted]',
          deletedAt: '2026-01-03T00:00:00Z',
          timestamp: '2026-01-02T01:00:00Z',
        },
      ]);
    }

    throw new Error(`Unexpected fetch call: ${method} ${url}`);
  });
  return { fetchMock, putCalls };
}

describe('MemoryPolicyAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('loads the tenant policy and audit trail, then saves an edited tenant policy', async () => {
    const { fetchMock, putCalls } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Organization memory policy')).toBeInTheDocument();

    const retentionInput = screen.getByPlaceholderText('No expiration') as HTMLInputElement;
    await waitFor(() => expect(retentionInput.value).toBe('30'));

    await act(async () => {
      fireEvent.change(retentionInput, { target: { value: '90' } });
      fireEvent.click(screen.getByRole('button', { name: /Save organization policy/i }));
    });

    await waitFor(() => expect(putCalls.length).toBeGreaterThanOrEqual(1));
    const governancePut = putCalls.find((call) => call.url.endsWith('/api/admin/memory-policy'));
    // The tenant save also carries the memory graph extraction section; untouched, it follows the host in every field.
    expect(governancePut?.body).toEqual({
      isEnabled: true,
      retentionDays: 90,
      scope: 'Shared',
      graphExtraction: {
        enabled: 'inherit', provider: null, model: null, verificationProvider: null, verificationModel: null, verificationMode: null, minConfidence: null,
      },
    });

    fireEvent.click(screen.getByRole('tab', { name: /Audit trail/i }));
    expect(await screen.findByText(/Saved a preference\./)).toBeInTheDocument();
  });

  it('shows the saved policy and says so when the ranking request that follows it fails', async () => {
    const { fetchMock, putCalls } = createFetchMock({ failRankingPut: true, governancePutOverride: { retentionDays: 45 } });
    global.fetch = fetchMock as unknown as typeof fetch;
    const errors: Array<string | null> = [];

    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={(message) => errors.push(message)} />
      </AuthProvider>
    );
    expect(await screen.findByText('Organization memory policy')).toBeInTheDocument();
    const retentionInput = screen.getByPlaceholderText('No expiration') as HTMLInputElement;
    await waitFor(() => expect(retentionInput.value).toBe('30'));

    await act(async () => {
      fireEvent.change(retentionInput, { target: { value: '90' } });
      fireEvent.click(screen.getByRole('button', { name: /Save organization policy/i }));
    });

    await waitFor(() => expect(putCalls.some((call) => call.url.endsWith('/api/admin/memory/ranking-policy'))).toBe(true));
    // The first request was saved (the server stored 45): the form shows what is stored, not the unsaved 90.
    await waitFor(() => expect(retentionInput.value).toBe('45'));
    await waitFor(() => expect(errors.some((message) => message?.includes('memory policy was saved'))).toBe(true));
  });

  it('says once that a deleted memory was erased instead of "[deleted] (deleted)"', async () => {
    const { fetchMock } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;
    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );
    await screen.findByText('Organization memory policy');
    fireEvent.click(screen.getByRole('tab', { name: /Audit trail/i }));
    expect(await screen.findByText('Memory deleted; its text was erased')).toBeInTheDocument();
    expect(document.body.textContent).not.toMatch(/\[deleted\]/);
    expect(document.body.textContent).not.toMatch(/\(deleted\)/);
  });

  it('renders the ranking strategy selector and saves it alongside governance', async () => {
    const rankingPutBodies: unknown[] = [];
    const { fetchMock } = createFetchMock({
      onPutRanking: (body) => rankingPutBodies.push(body),
    });
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Ranking strategy')).toBeInTheDocument();

    const strategySelect = screen.getByRole('combobox', { name: 'Strategy' });
    fireEvent.mouseDown(strategySelect);
    fireEvent.click(await screen.findByRole('option', { name: 'Recency + importance' }));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save organization policy/i }));
    });

    await waitFor(() => expect(rankingPutBodies).toHaveLength(1));
    const body = rankingPutBodies[0] as Record<string, unknown>;
    expect(body.strategy).toBe('RecencyImportance');
  });

  it('hides fusion strategies when vector tier is inactive', async () => {
    const { fetchMock } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;

    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Ranking strategy')).toBeInTheDocument();

    const strategySelect = screen.getByRole('combobox', { name: 'Strategy' });
    fireEvent.mouseDown(strategySelect);

    expect(await screen.findByRole('option', { name: 'Score merge (default)' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'Recency + importance' })).toBeInTheDocument();
    expect(screen.queryByRole('option', { name: 'Weighted fusion' })).not.toBeInTheDocument();
    expect(screen.queryByRole('option', { name: 'Reciprocal rank fusion' })).not.toBeInTheDocument();
    // Graph-boosted runs on the memory graph recall of the host, not on a graph storage module: it is always on offer.
    expect(screen.getByRole('option', { name: 'Graph-boosted' })).toBeInTheDocument();
  });

  it('uses switches for the on/off settings and a secondary pill bar under the section tabs', async () => {
    const { fetchMock } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;
    const { container } = render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );
    await screen.findByText('Organization memory policy');

    expect(screen.getByRole('switch', { name: 'Durable memory enabled' })).toBeChecked();
    expect(screen.getByRole('switch', { name: 'Rerank with a model' })).not.toBeChecked();
    expect(screen.getByRole('switch', { name: 'Auto-inject into context' })).not.toBeChecked();
    expect(screen.queryAllByRole('checkbox')).toHaveLength(0);
    expect(container.querySelector('.lari-tabs-root--secondary')).not.toBeNull();
    expect(container.querySelector('.lari-tabs-root--primary')).toBeNull();
  });

  it('does not repeat the placeholder in the retention hint', async () => {
    const { fetchMock } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;
    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );
    await screen.findByText('Organization memory policy');

    expect(screen.getByPlaceholderText('No expiration')).toBeInTheDocument();
    expect(screen.queryByText('Leave empty for no expiration.')).not.toBeInTheDocument();
    expect(screen.getByText('How long a memory is kept before it expires.')).toBeInTheDocument();
  });

  it('lists the active tiers as tags without commas between them', async () => {
    const { fetchMock } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;
    const { container } = render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );
    await screen.findByText('Organization memory policy');

    const summary = container.querySelector('.memory-tier-summary') as HTMLElement;
    expect(summary.querySelectorAll('.lari-status-tag')).toHaveLength(3);
    expect(summary.textContent).not.toContain(',');
  });

  it('names the audit tab without a count and shows the action tags in the neutral tone', async () => {
    const { fetchMock } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;
    const { container } = render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );
    await screen.findByText('Organization memory policy');

    expect(screen.getByRole('tab', { name: 'Audit trail' })).toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'Audit trail' }));
    await screen.findByText(/Saved a preference\./);

    const tags = Array.from(container.querySelectorAll('.lari-dt-row .lari-status-tag, tbody .lari-status-tag'));
    expect(tags.length).toBeGreaterThan(0);
    expect(tags.every((tag) => tag.getAttribute('data-tone') === 'neutral')).toBe(true);
  });

  it('shows fusion strategies when vector tier is active', async () => {
    const { fetchMock } = createFetchMock();
    global.fetch = fetchMock as unknown as typeof fetch;

    const vectorModules = [
      { 
        name: 'qdrant', 
        category: 'VectorStorage' as const, 
        displayName: 'Qdrant', 
        description: null,
        requiredCategory: null,
        isCore: false,
        isEnabled: true,
        updatedAt: '2026-01-01T00:00:00Z',
        updatedBy: 'system',
      },
    ];

    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={vectorModules} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Ranking strategy')).toBeInTheDocument();

    const strategySelect = screen.getByRole('combobox', { name: 'Strategy' });
    fireEvent.mouseDown(strategySelect);

    expect(await screen.findByRole('option', { name: 'Weighted fusion' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'Reciprocal rank fusion' })).toBeInTheDocument();
    // Graph-boosted runs on the memory graph recall of the host, not on a graph storage module: it is always on offer.
    expect(screen.getByRole('option', { name: 'Graph-boosted' })).toBeInTheDocument();
  });
});

describe('MemoryPolicyAdminPanel memory scope', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('saves the memories as private to each agent when the toggle is on', async () => {
    const { fetchMock, putCalls } = createFetchMock();
    vi.stubGlobal('fetch', fetchMock);
    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>,
    );

    const toggle = await screen.findByRole('switch', { name: /Keep memories private to each agent/ });
    expect(toggle).not.toBeChecked();
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole('button', { name: 'Save organization policy' }));

    await waitFor(() => expect(putCalls.some((call) => call.url.endsWith('/api/admin/memory-policy'))).toBe(true));
    expect(putCalls.find((call) => call.url.endsWith('/api/admin/memory-policy'))?.body).toMatchObject({ scope: 'Agent' });
  });
});
