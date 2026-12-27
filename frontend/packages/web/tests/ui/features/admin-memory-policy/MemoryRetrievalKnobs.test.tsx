import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import MemoryPolicyAdminPanel from '../../../../dist/features/admin-memory-policy/MemoryPolicyAdminPanel.js';

function jsonResponse(body: unknown, ok = true, status = ok ? 200 : 400) {
  return { ok, status, headers: new Headers(), json: async () => body } as unknown as Response;
}

const vectorModule = {
  name: 'qdrant', category: 'VectorStorage' as const, displayName: 'Qdrant', description: null, requiredCategory: null,
  isCore: false, isEnabled: true, updatedAt: '2026-01-01T00:00:00Z', updatedBy: 'system',
};

const embeddingView = {
  module: 'openai', model: 'text-embedding-3-small', dimensions: 1536,
  effective: { module: 'openai', model: 'text-embedding-3-small', dimensions: 1536, generation: 0, source: 'active' },
  pending: null,
  hostDefault: { module: 'openai', dimensions: 1536 },
  hostDefaultChanged: false,
  hasVectorData: true,
};

const tenantPolicy = {
  tenantId: 'default', agentId: null, isEnabled: true, retentionDays: 30, updatedAt: '2026-01-01T00:00:00Z', updatedBy: 'admin',
  embedding: embeddingView,
};

const storedRanking = {
  tenantId: 'default', agentId: null, strategy: 'ReciprocalRankFusion', topKPerBackend: 30, finalTopK: 8, minScore: 0.3,
  recencyHalfLifeHours: 48, importanceWeight: 0.4, enableCrossEncoderRerank: true, rerankModelId: 'anthropic',
  autoInjectIntoContext: true, autoInjectTokenBudget: 1200, tierWeights: { vector: 0.7, fulltext: 0.2 }, rrfK: 75,
  rerankCandidates: 30, autoInjectUsePreviousMessage: false,
  effective: { autoInjectTokenBudget: 1200, rrfK: 75, rerankCandidates: 30 },
  limits: { maxTopKPerBackend: 50, maxFinalTopK: 20, maxRerankCandidates: 50, maxAutoInjectTokenBudget: 4000, minRrfK: 1, maxRrfK: 1000 },
  updatedAt: '2026-01-01T00:00:00Z', updatedBy: 'system',
};

const idleStatus = {
  active: embeddingView.effective, policy: { module: 'openai', model: 'text-embedding-3-small', dimensions: 1536 }, effective: embeddingView.effective,
  pending: null, hostDefault: { module: 'openai', dimensions: 1536 }, hostDefaultChanged: false, hasVectorData: true, run: null, progress: null,
  queue: { pending: 0, running: 0, failed: 0, dead: 0, oldestPendingAgeSeconds: null, deadRetentionDays: 7 },
};

interface Setup {
  graphStatus?: Record<string, unknown>;
  ranking?: Record<string, unknown>;
  policy?: Record<string, unknown>;
  policyPut?: (body: Record<string, unknown>) => Response;
}

type Call = { method: string; url: string; body?: Record<string, unknown> };

function createFetch(setup: Setup = {}) {
  const calls: Call[] = [];
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const method = init?.method || 'GET';
    const body = init?.body ? JSON.parse(String(init.body)) : undefined;
    if (method !== 'GET') calls.push({ method, url, body });
    if (url.includes('/api/auth/status')) {
      return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false });
    }
    if (method === 'GET' && url.endsWith('/api/admin/memory-policy')) return jsonResponse(setup.policy ?? tenantPolicy);
    if (method === 'GET' && url.endsWith('/api/admin/memory/ranking-policy')) return jsonResponse(setup.ranking ?? storedRanking);
    if (method === 'PUT' && url.endsWith('/api/admin/memory-policy')) return setup.policyPut ? setup.policyPut(body!) : jsonResponse({ ...(setup.policy ?? tenantPolicy), ...body });
    if (method === 'PUT' && url.endsWith('/api/admin/memory/ranking-policy')) return jsonResponse({ ...(setup.ranking ?? storedRanking), ...body });
    if (method === 'GET' && url.endsWith('/api/admin/memory/embedding/status')) return jsonResponse(idleStatus);
    if (method === 'POST' && url.endsWith('/api/admin/memory/embedding/reindex')) {
      return jsonResponse({ id: 'run-1', mode: 'reindex', state: 'Running', target: { module: 'openai', model: 'text-embedding-3-large', dimensions: 3072 }, enqueued: 0, enumerationDone: false }, true, 202);
    }
    if (method === 'GET' && url.endsWith('/api/admin/memory/graph/status')) return setup.graphStatus ? jsonResponse(setup.graphStatus) : jsonResponse({}, false, 404);
    if (url.includes('/api/admin/agents')) return jsonResponse([]);
    if (url.includes('/api/admin/memory-policy/audit')) return jsonResponse([]);
    if (url.includes('/api/admin/agent-providers')) return jsonResponse({}, false, 403);
    return jsonResponse({}, false, 404);
  });
  return { fetchMock, calls };
}

async function renderPanel(setup: Setup = {}, onError = vi.fn()) {
  const { fetchMock, calls } = createFetch(setup);
  global.fetch = fetchMock as unknown as typeof fetch;
  render(
    <AuthProvider>
      <MemoryPolicyAdminPanel modules={[vectorModule]} onNotice={() => undefined} onError={onError} />
    </AuthProvider>,
  );
  await screen.findByText('Organization memory policy');
  return { calls, onError };
}

const save = async () => { await act(async () => { fireEvent.click(screen.getByRole('button', { name: /Save organization policy/i })); }); };
const rankingPut = (calls: Call[]) => calls.find((call) => call.url.endsWith('/api/admin/memory/ranking-policy'))?.body;
const policyPut = (calls: Call[]) => calls.find((call) => call.url.endsWith('/api/admin/memory-policy'));

describe('memory retrieval knobs on the tenant policy screen', () => {
  const originalFetch = global.fetch;
  afterEach(() => { global.fetch = originalFetch; sessionStorage.clear(); vi.restoreAllMocks(); });

  it('saves the ranking policy with every stored field: minScore, rerank model and the new settings are not wiped', async () => {
    const { calls } = await renderPanel();
    await save();
    await waitFor(() => expect(rankingPut(calls)).toBeDefined());
    expect(rankingPut(calls)).toEqual({
      strategy: 'ReciprocalRankFusion', topKPerBackend: 30, finalTopK: 8, minScore: 0.3, recencyHalfLifeHours: 48, importanceWeight: 0.4,
      tierWeights: { fulltext: 0.2, vector: 0.7 }, rrfK: 75, enableCrossEncoderRerank: true, rerankModelId: 'anthropic', rerankCandidates: 30,
      autoInjectIntoContext: true, autoInjectTokenBudget: 1200, autoInjectUsePreviousMessage: false,
    });
  });

  it('shows and saves the minimum score, and sends null when it is emptied', async () => {
    const { calls } = await renderPanel();
    const minScore = screen.getByLabelText('Minimum score') as HTMLInputElement;
    expect(minScore.value).toBe('0.3');
    fireEvent.change(minScore, { target: { value: '0.55' } });
    await save();
    await waitFor(() => expect(rankingPut(calls)?.minScore).toBe(0.55));
    calls.length = 0;
    fireEvent.change(screen.getByLabelText('Minimum score'), { target: { value: '' } });
    await save();
    await waitFor(() => expect(rankingPut(calls)?.minScore).toBeNull());
  });

  it('enables the tier weights and the RRF k only for the strategies that use them, and says what each strategy ignores', async () => {
    await renderPanel({ ranking: { ...storedRanking, strategy: 'ScoreMerge', tierWeights: null, rrfK: null } });
    expect(screen.getByLabelText('Vector weight')).toBeDisabled();
    expect(screen.getByLabelText('RRF k')).toBeDisabled();
    expect(screen.getByLabelText('Recency half-life (hours)')).toBeDisabled();
    expect(screen.getByText(/Ignores the tier weights and the recency half-life/)).toBeInTheDocument();

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Strategy' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Reciprocal rank fusion' }));
    expect(screen.getByLabelText('Vector weight')).toBeEnabled();
    expect(screen.getByLabelText('Full text weight')).toBeEnabled();
    expect(screen.getByLabelText('Graph weight')).toBeEnabled();
    expect(screen.getByLabelText('RRF k')).toBeEnabled();
    expect(screen.getByLabelText('Effective tier weights').textContent).toContain('vector 1');

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Strategy' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Weighted fusion' }));
    expect(screen.getByLabelText('Vector weight')).toBeEnabled();
    expect(screen.getByLabelText('RRF k')).toBeDisabled();
    expect(screen.getByLabelText('Effective tier weights').textContent).toContain('vector 0.6');

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Strategy' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Recency + importance' }));
    expect(screen.getByLabelText('Vector weight')).toBeDisabled();
    expect(screen.getByLabelText('Recency half-life (hours)')).toBeEnabled();
  });

  it('refuses a value with the message of the server and does not send it', async () => {
    const { calls, onError } = await renderPanel();
    fireEvent.change(screen.getByLabelText('Final results'), { target: { value: '21' } });
    expect(await screen.findByText('FinalTopK must be between 1 and 20.')).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Candidates per backend'), { target: { value: '51' } });
    expect(screen.getByText('TopKPerBackend must be between 1 and 50.')).toBeInTheDocument();
    await save();
    expect(onError).toHaveBeenCalledWith('TopKPerBackend must be between 1 and 50.');
    expect(calls.filter((call) => call.method === 'PUT')).toHaveLength(0);
  });

  it('refuses a tier weight outside 0 and 1', async () => {
    const { calls, onError } = await renderPanel();
    fireEvent.change(screen.getByLabelText('Vector weight'), { target: { value: '1.5' } });
    expect(await screen.findByText("The TierWeights value of 'vector' must be between 0 and 1.")).toBeInTheDocument();
    await save();
    expect(onError).toHaveBeenCalledWith("The TierWeights value of 'vector' must be between 0 and 1.");
    expect(calls).toHaveLength(0);
  });

  it('describes the rerank section honestly, without the cross-encoder wording', async () => {
    await renderPanel();
    expect(screen.getByText('Costs one model call per search. The model changes the order only: every memory keeps its retrieval score. If the call fails, the search keeps the original order.')).toBeInTheDocument();
    expect(screen.getByRole('switch', { name: 'Rerank with a model' })).toBeChecked();
    expect((screen.getByLabelText('Candidates to rerank') as HTMLInputElement).value).toBe('30');
    expect(document.body.textContent).not.toMatch(/cross-encoder/i);
    fireEvent.change(screen.getByLabelText('Candidates to rerank'), { target: { value: '51' } });
    expect(await screen.findByText('RerankCandidates must be between 1 and 50.')).toBeInTheDocument();
  });

  it('offers the registered chat clients the server lists for the rerank model', async () => {
    await renderPanel({ ranking: { ...storedRanking, rerankModelId: 'anthropic', rerankClients: ['anthropic', 'openai'] } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Rerank model' }));
    expect(await screen.findByRole('option', { name: 'openai' })).toBeInTheDocument();
  });

  it('shows the budget in effect with its default and cap, and the previous-message flag', async () => {
    await renderPanel({ ranking: { ...storedRanking, autoInjectTokenBudget: null, effective: { autoInjectTokenBudget: 1000 } } });
    expect(screen.getByText(/From 1 to 4000 tokens/)).toBeInTheDocument();
    expect(screen.getByText(/In effect: 1000 \(default\)/)).toBeInTheDocument();
    expect(screen.getByRole('switch', { name: 'Use the previous message for short follow-ups' })).not.toBeChecked();
    fireEvent.change(screen.getByLabelText('Auto-inject token budget'), { target: { value: '4001' } });
    expect(await screen.findByText('AutoInjectTokenBudget must be between 1 and 4000 tokens when provided.')).toBeInTheDocument();
  });

  it('warns that graph-boosted degrades when the graph status says the recall is off, without any graph storage module', async () => {
    await renderPanel({ ranking: { ...storedRanking, strategy: 'GraphBoosted' }, graphStatus: { recallEnabled: false } });
    expect(await screen.findByText(/graph-boosted searches run as score merge/)).toBeInTheDocument();
  });

  it('does not warn when the recall is on, and lets the ranking policy report it first', async () => {
    await renderPanel({ ranking: { ...storedRanking, strategy: 'GraphBoosted' }, graphStatus: { recallEnabled: true } });
    expect(screen.getByRole('combobox', { name: 'Strategy' })).toBeInTheDocument();
    expect(screen.queryByText(/graph-boosted searches run as score merge/)).not.toBeInTheDocument();
  });

  it('shows a stored value that the server would refuse even when its switch is off, and blocks the save', async () => {
    const { calls, onError } = await renderPanel({ ranking: { ...storedRanking, autoInjectIntoContext: false, autoInjectTokenBudget: 5000 } });
    expect(await screen.findByText('AutoInjectTokenBudget must be between 1 and 4000 tokens when provided.')).toBeInTheDocument();
    await save();
    expect(onError).toHaveBeenCalledWith('AutoInjectTokenBudget must be between 1 and 4000 tokens when provided.');
    expect(calls).toHaveLength(0);
  });

  it('does not refuse all-zero tier weights on the tenant screen: only a template is held to it', async () => {
    const { calls } = await renderPanel({ ranking: { ...storedRanking, tierWeights: { vector: 0, fulltext: 0 } } });
    await save();
    await waitFor(() => expect(rankingPut(calls)).toBeDefined());
  });
});

describe('memory embedding section on the tenant policy screen', () => {
  const originalFetch = global.fetch;
  afterEach(() => { global.fetch = originalFetch; sessionStorage.clear(); vi.restoreAllMocks(); });

  it('chooses the embedding module from the model providers enabled for the tenant', async () => {
    const openai = { ...vectorModule, name: 'openai', category: 'ModelProvider' as const, displayName: 'OpenAI' };
    const { fetchMock } = createFetch();
    global.fetch = fetchMock as unknown as typeof fetch;
    render(<AuthProvider><MemoryPolicyAdminPanel modules={[vectorModule, openai]} onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);
    await screen.findByText('Organization memory policy');
    const select = screen.getByRole('combobox', { name: 'Embedding module' });
    // The stored module is one of the enabled providers: it is not reported as unavailable.
    expect(document.body.textContent).not.toMatch(/openai (not enabled)/);
    fireEvent.mouseDown(select);
    expect(await screen.findByRole('option', { name: 'OpenAI' })).toBeInTheDocument();
    expect(screen.getByLabelText('Embedding model')).toBeInTheDocument();
  });

  it('shows the embedding in effect with its source', async () => {
    await renderPanel();
    expect(screen.getByLabelText('Effective embedding').textContent).toContain('In effect now: openai / text-embedding-3-small / 1536 dimensions; from the vectors already stored.');
  });

  it('keeps an untouched embedding out of the save and sends a changed one', async () => {
    const { calls } = await renderPanel();
    await save();
    await waitFor(() => expect(policyPut(calls)).toBeDefined());
    expect(policyPut(calls)?.body).not.toHaveProperty('embedding');
    calls.length = 0;
    fireEvent.change(screen.getByLabelText('Embedding dimensions'), { target: { value: '3072' } });
    await save();
    await waitFor(() => expect(policyPut(calls)).toBeDefined());
    expect(policyPut(calls)?.body?.embedding).toEqual({ module: 'openai', model: 'text-embedding-3-small', dimensions: 3072 });
  });

  it('refuses dimensions outside 1 to 8192 with the message of the server', async () => {
    const { calls, onError } = await renderPanel();
    fireEvent.change(screen.getByLabelText('Embedding dimensions'), { target: { value: '9000' } });
    expect(await screen.findByText('dimensions must be between 1 and 8192.')).toBeInTheDocument();
    await save();
    expect(onError).toHaveBeenCalledWith('dimensions must be between 1 and 8192.');
    expect(calls).toHaveLength(0);
  });

  it('shows the refusal of an embedding change over stored vectors and starts the re-embedding from it', async () => {
    const message = 'The memories of this organization are embedded with openai / text-embedding-3-small / 1536 dimensions. Changing it needs a re-embedding.';
    const { calls, onError } = await renderPanel({
      policyPut: () => jsonResponse({ code: 'memory_embedding_change_requires_reindex', message }, false, 409),
    });
    fireEvent.change(screen.getByLabelText('Embedding dimensions'), { target: { value: '3072' } });
    await save();
    expect(await screen.findByText(/Saving this embedding was refused/)).toBeInTheDocument();
    expect(screen.getByText(/The memories of this organization are embedded with openai/)).toBeInTheDocument();
    expect(onError).not.toHaveBeenCalledWith(message);
    // Nothing else was saved: the ranking route was not called.
    expect(calls.some((call) => call.url.endsWith('/api/admin/memory/ranking-policy'))).toBe(false);

    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Start the re-embedding' })); });
    const reindex = () => calls.find((call) => call.url.endsWith('/api/admin/memory/embedding/reindex'));
    await waitFor(() => expect(reindex()).toBeDefined());
    expect(reindex()?.body).toEqual({ mode: 'reindex', embedding: { module: 'openai', model: 'text-embedding-3-small', dimensions: 3072 } });
    await waitFor(() => expect(screen.queryByText(/Saving this embedding was refused/)).not.toBeInTheDocument());
  });

  it('shows the pending embedding and the host default warning', async () => {
    await renderPanel({
      policy: {
        ...tenantPolicy,
        embedding: {
          ...embeddingView, hostDefaultChanged: true,
          pending: { module: 'openai', model: 'text-embedding-3-large', dimensions: 3072, generation: 1 },
        },
      },
    });
    expect(await screen.findByText('A re-embedding is needed')).toBeInTheDocument();
    expect(screen.getByText(/The policy asks for openai \/ text-embedding-3-large \/ 3072 dimensions/)).toBeInTheDocument();
    expect(screen.getByText('The server default embedding changed')).toBeInTheDocument();
    expect(within(document.body).getAllByRole('button', { name: 'Start the re-embedding' }).length).toBeGreaterThan(0);
  });
});
