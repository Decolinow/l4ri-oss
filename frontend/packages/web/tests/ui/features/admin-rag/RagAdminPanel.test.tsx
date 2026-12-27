import React from 'react';
import { act, configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import RagAdminPanel from '../../../../dist/features/admin-rag/RagAdminPanel.js';
import { defaultHybridSearchConfig } from '../../../../dist/types/index.js';
import { clickRowAction } from '../../rowActionHelper';

// This suite mounts the collections/documents shell (fixed-column
// LariDataTable + upload/preview flows) repeatedly, which is genuinely
// slower than Jest's 5000ms default per-test budget, independent of bugs.
// Measured on a developer machine: 2 to 11 s per test while idle (the role queries below are the cost), so the old
// 20 s budget left less than a factor of two for a loaded CI worker. 60 s matches the other heavy admin suites.
vi.setConfig({ testTimeout: 60000 });
// The same mount cost exceeds Testing Library's 1000ms default wait for the first render of a collection.
configure({ asyncUtilTimeout: 5000 });

// antd's Modal.confirm doesn't unmount a dismissed dialog immediately (it
// just becomes display:none), so getByRole('dialog') can resolve to a stale
// dialog from an earlier confirm() in the same test. Resolve to the confirm
// dialog specifically (by its own antd class) and require it to be
// accessible (display:none dialogs are excluded by role queries).
async function findConfirmDialog(expectedText: string): Promise<HTMLElement> {
  return waitFor(() => {
    const dialog = screen
      .queryAllByRole('dialog')
      .find((element) => element.className.includes('ant-modal-confirm')
        && window.getComputedStyle(element).display !== 'none'
        && element.textContent?.includes(expectedText));
    if (!dialog) throw new Error('No antd Modal.confirm dialog is open for: ' + expectedText);
    return dialog;
  });
}

// getByRole('button', { name }) computes the accessible name of every button and checks every ancestor's computed style.
// jsdom resolves each getComputedStyle against all the rules antd injected, so on this panel one such query costs
// several seconds (measured: about 4.7 s each, against 20 s for the whole test). The text lookup finds the same button.
function buttonByLabel(label: RegExp): HTMLButtonElement {
  const button = screen.getByText(label).closest('button');
  if (!button) throw new Error(`No button is labelled ${label}.`);
  return button;
}

// Advanced settings are closed until asked for.
function openAdvanced() {
  fireEvent.click(screen.getByText('Advanced'));
}

function openAddDocuments() {
  fireEvent.click(buttonByLabel(/Add documents/));
}

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const collection = {
  id: 'col-1',
  tenantId: 'default',
  name: 'Support Docs',
  description: 'Customer support knowledge base.',
  vectorStoreName: 'support-docs',
  embeddingDimensions: 1536,
  isEnabled: true,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

const document1 = {
  id: 'doc-1',
  tenantId: 'default',
  collectionId: 'col-1',
  title: 'Refund Policy',
  description: 'How refunds work.',
  tags: ['finance'],
  importance: 3,
  fileName: 'refund-policy.txt',
  contentType: 'text/plain',
  status: 'Ready',
  chunkCount: 4,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

const importSettings = {
  tenantId: 'default',
  maxUploadBatchSize: 10,
  maxFileSizeMb: 25,
  allowedExtensions: ['.txt', '.md', '.pdf'],
};

const importResult = {
  fileName: 'refund-policy.txt',
  succeeded: true,
  documentId: 'doc-imported',
  chunkCount: 6,
  warning: null,
  error: null,
};

const documentPreview = {
  previewId: 'preview-1',
  tenantId: 'default',
  fileName: 'refund.md',
  contentType: 'text/markdown',
  fileSizeBytes: 42,
  extractedCharacterCount: 120,
  estimatedTokenCount: 30,
  contentTruncated: false,
  chunkCount: 1,
  chunks: [
    { index: 0, content: 'Refund Policy content.', tokenCount: 10, sectionPath: null, isTruncated: false },
  ],
  suggestions: {
    suggestedTitle: 'Refund Policy',
    suggestedKeywords: ['refund', 'policy'],
    suggestedDescription: null,
    descriptionSource: 'none',
    llmAvailable: false,
  },
  warnings: [],
  expiresAt: '2026-01-01T00:15:00Z',
};

const explained = {
  results: [
    {
      content: 'Refunds are processed within 5 business days.',
      score: 0.0328,
      metadata: { title: 'Refund Policy', documentId: 'doc-1', chunkIndex: 0 },
      sources: [{ source: 'vector', rank: 1, score: 0.91 }, { source: 'keyword', rank: 2, score: 4.2 }],
      section: 'Refunds',
      page: '3',
    },
    {
      content: 'Shipping takes two weeks.',
      score: 0.0164,
      metadata: { title: 'Shipping', documentId: 'doc-2', chunkIndex: 1 },
      sources: [{ source: 'vector', rank: 2, score: 0.5 }],
    },
  ],
  summary: { sourcesRequested: ['vector', 'keyword'], sourcesAnswered: ['vector', 'keyword'], degradations: ['reranker:failed'], removedByScoreFloor: 0, scoreFloorSkipped: false },
  settings: { hybridSearch: { ...defaultHybridSearchConfig, keywordEnabled: true }, origin: 'agent', policyName: 'Support rules', hyDEAvailable: false },
};

const supportAgent = { id: 'agent-1', name: 'Support agent', knowledgeBases: ['support-docs'] };

describe('RagAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch({
    collections = [collection],
    documents = [] as unknown[] | (() => unknown[]),
    preview = documentPreview,
    policies = [] as unknown[],
    duplicateOnce = false,
    rebuildAnswer = undefined as unknown,
    agents = [] as unknown[],
    searchAnswer = explained as unknown,
    dimensions = 1536,
    effective = undefined as unknown,
    vectors = undefined as unknown,
    record = () => undefined,
  }: {
    agents?: unknown[];
    searchAnswer?: unknown;
    dimensions?: number;
    effective?: unknown;
    vectors?: unknown;
    duplicateOnce?: boolean;
    rebuildAnswer?: unknown;
    collections?: unknown[];
    documents?: unknown[] | (() => unknown[]);
    preview?: unknown;
    policies?: unknown[];
    record?: (method: string, url: string, body?: unknown) => void;
  }) {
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

      if (method === 'GET' && url.endsWith('/api/admin/rag/collections')) {
        return jsonResponse(collections);
      }

      if (method === 'GET' && url.endsWith('/api/admin/agents')) {
        return jsonResponse(agents);
      }

      if (method === 'POST' && url.endsWith('/api/admin/rag/embedding-dimension')) {
        return jsonResponse({ dimensions });
      }

      if (method === 'GET' && url.includes('/search-settings/effective')) {
        return jsonResponse(effective);
      }

      if (method === 'GET' && url.endsWith('/vectors')) {
        return jsonResponse(vectors);
      }

      if (method === 'POST' && url.includes('/reindex')) {
        record(method, url);
        return jsonResponse({ documentsChecked: 1, requeued: [], ready: [], failed: [] });
      }

      if (method === 'GET' && url.endsWith('/api/admin/rag/policies')) {
        return jsonResponse(policies);
      }

      if (method === 'POST' && url.endsWith('/api/admin/rag/collections')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...collection, ...body, id: 'col-new' });
      }

      if (method === 'DELETE' && url.match(/\/api\/admin\/rag\/collections\/[^/]+$/)) {
        record(method, url);
        return jsonResponse({});
      }

      if (method === 'GET' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents$/)) {
        return jsonResponse(typeof documents === 'function' ? documents() : documents);
      }

      if (method === 'POST' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents\/preview$/)) {
        const body = init?.body as FormData;
        record(method, url, {
          fileName: (body.get('file') as File | null)?.name,
          policyId: body.get('policyId'),
          maxTokensPerChunk: body.get('maxTokensPerChunk'),
        });
        return jsonResponse(preview);
      }

      if (method === 'POST' && url.match(/\/api\/admin\/rag\/previews\/[^/]+\/description$/)) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({
          previewId: 'preview-1',
          description: 'A generated description of the refund policy.',
          confidence: 0.82,
          evidence: ['thirty days'],
          model: 'test-model',
          source: 'llm',
          usage: { inputTokens: 100, outputTokens: 20 },
        });
      }

      if (method === 'POST' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents(\?replace=true)?$/)) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        // The collection already holds this content: the server answers 409 naming the existing document and indexes nothing.
        if (duplicateOnce && !url.includes('replace=true')) {
          return {
            ok: false,
            status: 409,
            json: async () => ({
              code: 'rag_document_duplicate',
              message: `The collection already holds a document with the same content: '${document1.title}' (4f9c2a10-7b3d-4e8a-9c61-0d5a8e2b1f77).`,
              existingDocumentId: 'doc-1',
            }),
          } as Response;
        }
        // `?replace=true` updates the existing document in place: same id.
        return jsonResponse({ ...document1, ...body, chunkCount: 2, replaced: url.includes('replace=true') });
      }

      if (method === 'POST' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents\/upload$/)) {
        const body = init?.body as FormData;
        record(method, url, {
          fileName: (body.get('file') as File | null)?.name,
          title: body.get('title'),
          previewId: body.get('previewId'),
          policyId: body.get('policyId'),
          strategy: body.get('strategy'),
          maxTokensPerChunk: body.get('maxTokensPerChunk'),
        });
        return jsonResponse({ ...document1, title: body.get('title'), id: 'doc-new', chunkCount: 3 });
      }

      if (url.endsWith('/api/admin/rag/source-settings')) {
        if (method === 'PUT') record(method, url, JSON.parse(String(init?.body)));
        return jsonResponse(method === 'PUT' ? JSON.parse(String(init?.body)) : { allowSourceDownload: false });
      }

      if (method === 'PUT' && url.match(/\/api\/admin\/rag\/documents\/[^/]+\/source-access$/)) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...document1, hasSourceFile: false, ...body });
      }

      if (method === 'POST' && url.match(/\/api\/admin\/rag\/documents\/[^/]+\/retry$/)) {
        record(method, url);
        return jsonResponse({ ...document1, status: 'Processing' });
      }

      if (method === 'POST' && url.match(/\/api\/admin\/rag\/documents\/[^/]+\/rebuild-graph$/)) {
        record(method, url);
        if (rebuildAnswer) return jsonResponse(rebuildAnswer, false);
        return jsonResponse({ ...document1, warning: 'graph_incomplete', graphRebuildRunning: true });
      }

      if (method === 'PUT' && url.match(/\/api\/admin\/rag\/documents\/[^/]+$/)) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...document1, ...body });
      }

      if (method === 'DELETE' && url.includes('/api/admin/rag/documents/')) {
        record(method, url);
        return jsonResponse({});
      }

      if (method === 'POST' && url.includes('/search')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse(searchAnswer);
      }

      if (method === 'GET' && url.endsWith('/api/admin/rag/import-settings')) {
        return jsonResponse(importSettings);
      }

      if (method === 'POST' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/import$/)) {
        const body = init?.body as FormData;
        record(method, url, {
          fileName: (body.get('files') as File | null)?.name,
          strategy: body.get('strategy'),
          maxTokensPerChunk: body.get('maxTokensPerChunk'),
        });
        return jsonResponse([importResult, { fileName: 'broken.txt', succeeded: false, chunkCount: 0, error: 'The file is empty.' }]);
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('auto-selects the first collection and lists its documents', async () => {
    global.fetch = mockFetch({ documents: [document1] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByRole('heading', { name: 'Support Docs' })).toBeInTheDocument();
    expect((await screen.findAllByText('Refund Policy'))[0]).toBeInTheDocument();
  });

  it('shows the collection-picker empty state when there are no collections', async () => {
    global.fetch = mockFetch({ collections: [] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Organized knowledge, better answers')).toBeInTheDocument();
  });

  it('creates a new collection and selects it', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      collections: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /Create collection/i }));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'New KB' } });

    await act(async () => {
      fireEvent.click(buttonByLabel(/Save collection/i));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ name: 'New KB' });
    expect(onNotice).toHaveBeenCalledWith(expect.stringContaining('saved.'));
  });

  it('creates a collection with the chosen embedding module and model', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      collections: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const modules = [
      { name: 'openrouter', displayName: 'OpenRouter', category: 'ModelProvider', isEnabled: true },
      { name: 'anthropic', displayName: 'Anthropic', category: 'ModelProvider', isEnabled: false },
    ];

    render(
      <AuthProvider>
        <RagAdminPanel modules={modules as never} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /Create collection/i }));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Embedded KB' } });
    openAdvanced();
    // The module is a select of the enabled model providers (the disabled one is not offered).
    fireEvent.mouseDown(screen.getByLabelText('Service that reads the documents'));
    expect(await screen.findByText('OpenRouter')).toBeInTheDocument();
    expect(screen.queryByText('Anthropic')).not.toBeInTheDocument();
    fireEvent.click(screen.getByText('OpenRouter'));
    fireEvent.change(screen.getByLabelText('Model of the service'), { target: { value: 'openai/text-embedding-3-small' } });

    await act(async () => {
      fireEvent.click(buttonByLabel(/Save collection/i));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      name: 'Embedded KB',
      embeddingModuleName: 'openrouter',
      embeddingModel: 'openai/text-embedding-3-small',
    });
  });

  it('sends no embedding module when none is chosen (the host default)', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      collections: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /Create collection/i }));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Default KB' } });
    await act(async () => {
      fireEvent.click(buttonByLabel(/Save collection/i));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ name: 'Default KB', embeddingModuleName: null, embeddingModel: null });
  });

  it('shows the embedding module and model read-only after creation with the change guard, and an update does not send them', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    const pinned = { ...collection, embeddingModuleName: 'openrouter', embeddingModel: 'openai/text-embedding-3-small' };
    const baseFetch = mockFetch({
      collections: [pinned],
      record: (method, url, body) => calls.push({ method, url, body }),
    });
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (init?.method === 'PUT' && url.endsWith('/api/admin/rag/collections/col-1')) {
        calls.push({ method: 'PUT', url, body: JSON.parse(String(init.body)) });
        return jsonResponse(pinned);
      }
      return baseFetch(input, init);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    fireEvent.click(buttonByLabel(/Configure/i));
    openAdvanced();

    const module = screen.getByLabelText('Service that reads the documents') as HTMLInputElement;
    const model = screen.getByLabelText('Model of the service') as HTMLInputElement;
    expect(module).toBeDisabled();
    expect(module.value).toBe('openrouter');
    expect(model).toBeDisabled();
    expect(model.value).toBe('openai/text-embedding-3-small');
    expect(screen.getByText(/cannot be changed while the collection has documents/i)).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(buttonByLabel(/Save collection/i));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'PUT')).toBe(true));
    const put = calls.find((call) => call.method === 'PUT')!;
    expect(put.body).not.toHaveProperty('embeddingModuleName');
    expect(put.body).not.toHaveProperty('embeddingModel');
  });

  it('does not delete the collection when the confirmation is declined', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({ record: (method, url) => calls.push({ method, url }) }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    await clickRowAction('Delete', 'Support Docs');

    const confirmDialog = await findConfirmDialog('Delete the collection Support Docs');
    expect(confirmDialog.textContent).toContain('Delete the collection Support Docs');
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
  });

  it('falls back to the next available collection after deleting the selected one', async () => {
    const secondCollection = { ...collection, id: 'col-2', name: 'Engineering Docs' };
    let currentCollections = [collection, secondCollection];

    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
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
      if (method === 'GET' && url.endsWith('/api/admin/rag/collections')) {
        return jsonResponse(currentCollections);
      }
      if (method === 'DELETE' && url.match(/\/api\/admin\/rag\/collections\/[^/]+$/)) {
        currentCollections = currentCollections.filter((c) => !url.endsWith(c.id));
        return jsonResponse({});
      }
      if (method === 'GET' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents$/)) {
        return jsonResponse([]);
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });

    await clickRowAction('Delete', 'Support Docs');
    const confirmDialog = await findConfirmDialog('Delete the collection Support Docs');
    expect(confirmDialog.textContent).toContain('Delete the collection Support Docs');

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    expect(await screen.findByRole('heading', { name: 'Engineering Docs' })).toBeInTheDocument();
  });

  it('creates a text document for the selected collection', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    fireEvent.change(screen.getByPlaceholderText('E.g.: Refund Policy 2026'), {
      target: { value: 'Refund Policy' },
    });
    fireEvent.change(screen.getByRole('textbox', { name: /Or paste the content/i }), {
      target: { value: 'Refunds take 5 days.' },
    });

    await act(async () => {
      fireEvent.click(buttonByLabel(/Index document/i));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ title: 'Refund Policy', content: 'Refunds take 5 days.' });
    expect(onNotice).toHaveBeenCalledWith(expect.stringContaining('indexed into'));
  });

  it('explains a search: strength in words, sources, failed step, and scores only under technical details', async () => {
    global.fetch = mockFetch({ documents: [document1] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    fireEvent.change(screen.getByPlaceholderText('Ask a question'), { target: { value: 'refund' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Search' }));
    });

    expect(await screen.findByText(/Refunds are processed within 5 business days\./)).toBeInTheDocument();
    const results = document.querySelectorAll('.rag-results article');
    expect(results).toHaveLength(2);
    const first = within(results[0] as HTMLElement);
    expect(first.getByText('Strong')).toBeInTheDocument();
    expect(first.getAllByText('By meaning').length).toBeGreaterThan(0);
    expect(first.getAllByText('By exact word').length).toBeGreaterThan(0);
    expect(first.getByText('Refunds · page 3')).toBeInTheDocument();
    expect(first.getByText('Score 0.0328').closest('details')).not.toBeNull();
    expect(screen.getByText('Reordering did not run; showing the original order.')).toBeInTheDocument();
    expect(screen.getByText(/Using the rules of the agent/)).toBeInTheDocument();
  });

  it('searches as a chosen agent that uses the collection', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      agents: [supportAgent, { id: 'agent-2', name: 'Other agent', knowledgeBases: [] }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'See it as the assistant…' }));
    expect(screen.queryByText('Other agent', { selector: '.ant-select-item-option-content' })).not.toBeInTheDocument();
    fireEvent.click(await screen.findByText('Support agent', { selector: '.ant-select-item-option-content' }));
    fireEvent.change(screen.getByPlaceholderText('Ask a question'), { target: { value: 'refund' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Search' }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].url).toContain('explain=true');
    expect(calls[0].body).toMatchObject({ agentId: 'agent-1', limit: 5 });
  });

  it('writes one chunk in the singular', async () => {
    global.fetch = mockFetch({ documents: [{ ...document1, chunkCount: 1 }] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('1 chunk')).toBeInTheDocument();
    expect(screen.queryByText('1 chunks')).not.toBeInTheDocument();
  });

  it('deletes a document only after the confirmation is accepted', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      documents: [document1],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    fireEvent.click((await screen.findAllByText('Refund Policy'))[0]);
    const documentDeleteButton = screen.getByRole('button', { name: 'Delete Refund Policy' });

    fireEvent.click(documentDeleteButton);
    let confirmDialog = await findConfirmDialog('Delete the document "Refund Policy"?');
    // One dialog that says what goes with the document: its chunks and their vectors, and that it cannot be undone.
    expect(confirmDialog.querySelector('.ant-modal-confirm-title')?.textContent).toBe('Delete document');
    expect(confirmDialog.textContent).toContain('Its 4 chunks and their vectors are removed from the collection');
    expect(confirmDialog.textContent).toContain('This cannot be undone.');
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
    await waitFor(() => expect(
      screen.queryAllByRole('dialog').some((element) => element.className.includes('ant-modal-confirm'))
    ).toBe(false));

    fireEvent.click(documentDeleteButton);
    confirmDialog = await findConfirmDialog('Delete the document "Refund Policy"?');

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete document' }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(onNotice).toHaveBeenCalledWith('Document and chunks removed.');
  });

  it('keeps exact words on when own search settings are switched on without touching anything', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      collections: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /Create collection/i }));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Hybrid KB' } });
    openAdvanced();
    fireEvent.click(screen.getByText('Record the query log'));
    fireEvent.click(screen.getByText('Use its own search settings'));

    await act(async () => {
      fireEvent.click(buttonByLabel(/Save collection/i));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({
      name: 'Hybrid KB',
      queryLogEnabled: false,
      hybridSearch: { ...defaultHybridSearchConfig, keywordEnabled: true },
    });
  });

  it('starts own search settings from the settings in force', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    const inForce = { ...defaultHybridSearchConfig, keywordEnabled: true, maxResults: 8 };
    const base = mockFetch({ effective: { hybridSearch: inForce, origin: 'module-default', hyDEAvailable: false } });
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'PUT') {
        calls.push({ method: 'PUT', url: String(input), body: JSON.parse(String(init.body)) });
        return jsonResponse(collection);
      }
      return base(input, init);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    fireEvent.click(buttonByLabel(/Configure/i));
    openAdvanced();
    await act(async () => {
      fireEvent.click(screen.getByText('Use its own search settings'));
    });
    await act(async () => {
      fireEvent.click(buttonByLabel(/Save collection/i));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ hybridSearch: inForce });
  });

  it('asks only for name and description, in plain words, to create a collection', async () => {
    global.fetch = mockFetch({ collections: [] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /Create collection/i }));
    expect(screen.getByRole('dialog').textContent).not.toMatch(/embedding|vector|dimension|module|model|rerank/i);
  });

  it('refuses a wrong vector size before the collection exists', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      collections: [],
      dimensions: 768,
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /Create collection/i }));
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Sized KB' } });
    openAdvanced();
    // The size is asked for only once a service is named.
    expect(screen.queryByLabelText('Dimensions')).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Service that reads the documents'), { target: { value: 'openrouter' } });
    fireEvent.change(screen.getByLabelText('Dimensions'), { target: { value: '1536' } });
    await act(async () => {
      fireEvent.click(buttonByLabel(/Save collection/i));
    });

    expect(await screen.findByText(/This model returns 768 numbers, not 1536\./)).toBeInTheDocument();
    expect(calls).toHaveLength(0);
  });

  it('keeps automatic collections in a closed group', async () => {
    const kept = { ...collection, id: 'col-kept', name: 'Channel memory' };
    const base = mockFetch({ collections: [kept, collection] });
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => (
      String(input).endsWith('/collections/keepers')
        ? jsonResponse([{ collectionId: 'col-kept', name: 'Team channel' }])
        : base(input, init)
    )) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    expect(screen.queryByText(/Channel memory/)).not.toBeInTheDocument();
    fireEvent.click(screen.getByText('Automatic (1)'));
    expect(await screen.findByText('Channel memory · Team channel')).toBeInTheDocument();
  });

  it('adds several files at once and lists the ones that were not added', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const files = [
      new File(['refund content'], 'refund-policy.txt', { type: 'text/plain' }),
      new File([''], 'broken.txt', { type: 'text/plain' }),
    ];
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/Files/i), { target: { files } });
    });
    await act(async () => {
      fireEvent.click(buttonByLabel(/Add 2 files/));
    });

    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/import'))).toBe(true));
    expect(calls.find((call) => call.url.endsWith('/import'))?.body).toMatchObject({
      fileName: 'refund-policy.txt',
      strategy: 'MarkdownAware',
      maxTokensPerChunk: '500',
    });
    expect(await screen.findByText('broken.txt was not added: The file is empty.')).toBeInTheDocument();
    expect(onNotice).toHaveBeenCalledWith('Imported 1 of 2 files (1 failed).');
  });

  it('sends pasted text with the same chunking as an upload', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({ documents: [], record: (method, url, body) => calls.push({ method, url, body }) }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    fireEvent.change(screen.getByPlaceholderText('E.g.: Refund Policy 2026'), { target: { value: 'Refund Policy' } });
    fireEvent.change(screen.getByRole('textbox', { name: /Or paste the content/i }), { target: { value: 'Refunds take 5 days.' } });
    await act(async () => {
      fireEvent.click(buttonByLabel(/Index document/i));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toMatchObject({ strategy: 'MarkdownAware', maxTokensPerChunk: 500, overlapTokens: 0 });
  });

  it('filters documents by status and says a failure in words', async () => {
    global.fetch = mockFetch({
      documents: [document1, { ...document1, id: 'doc-2', title: 'Scan', fileName: 'scan.pdf', status: 'Failed', error: 'Unsupported content type.' }],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('This type of file cannot be read.')).toBeInTheDocument();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Filter by status' }));
    fireEvent.click(await screen.findByText('With error', { selector: '.ant-select-item-option-content' }));
    expect(screen.queryByText('Refund Policy')).not.toBeInTheDocument();
    expect(screen.getByText('Scan')).toBeInTheDocument();
  });

  it('says the index is complete', async () => {
    global.fetch = mockFetch({
      documents: [document1],
      vectors: { documentsChecked: 1, documentsMissingVectors: [], complete: true },
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Refund Policy');
    await act(async () => {
      fireEvent.click(buttonByLabel(/Check the index/));
    });
    expect(await screen.findByText('The index is complete: 1 document checked.')).toBeInTheDocument();
  });

  it('offers to rebuild what is missing from the index', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      documents: [document1],
      vectors: { documentsChecked: 1, documentsMissingVectors: ['doc-1'], complete: false },
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Refund Policy');
    await act(async () => {
      fireEvent.click(buttonByLabel(/Check the index/));
    });
    expect(await screen.findByText('1 document is missing from the index.')).toBeInTheDocument();
    await act(async () => {
      fireEvent.click(buttonByLabel(/Rebuild what is missing/));
    });
    await waitFor(() => expect(calls.some((call) => call.url.includes('/reindex?missingOnly=true'))).toBe(true));
  });

  it('previews a selected file, auto-fills suggestions, and only then enables indexing', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const indexButton = buttonByLabel(/Index document/i);
    expect(indexButton).toBeDisabled();

    const file = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/File/i), { target: { files: [file] } });
    });

    expect(await screen.findByText('Chunk 1')).toBeInTheDocument();
    expect(screen.getByPlaceholderText('E.g.: Refund Policy 2026')).toHaveValue('Refund Policy');
    const tagsCombo = screen.getByRole('combobox', { name: 'Document tags' });
    // jsdom has no layout, so the tags fold into the responsive counter: the open list below shows the full selection.
    expect(tagsCombo.closest('.ant-select')).toHaveTextContent('+ 1 ...');
    fireEvent.mouseDown(tagsCombo);
    expect(await screen.findByRole('option', { name: 'refund' })).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByRole('option', { name: 'policy' })).toHaveAttribute('aria-selected', 'true');
    expect(calls.some((call) => call.method === 'POST' && call.url.includes('/documents/preview'))).toBe(true);
    expect(indexButton).not.toBeDisabled();
  });

  it('does not overwrite a manually edited title with the suggestion', async () => {
    global.fetch = mockFetch({ documents: [] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    fireEvent.change(screen.getByPlaceholderText('E.g.: Refund Policy 2026'), {
      target: { value: 'My custom title' },
    });

    const file = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/File/i), { target: { files: [file] } });
    });

    await screen.findByText('Chunk 1');
    expect(screen.getByPlaceholderText('E.g.: Refund Policy 2026')).toHaveValue('My custom title');
  });

  it('generates, shows, and applies an LLM description suggestion on explicit action', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [],
      preview: { ...documentPreview, suggestions: { ...documentPreview.suggestions, llmAvailable: true } },
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const file = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/File/i), { target: { files: [file] } });
    });
    await screen.findByText('Chunk 1');

    await act(async () => {
      fireEvent.click(buttonByLabel(/Generate description with LLM/i));
    });

    expect(await screen.findByText('A generated description of the refund policy.')).toBeInTheDocument();
    expect(screen.getByText(/Confidence 82%/)).toBeInTheDocument();
    expect(calls.some((call) => call.method === 'POST' && call.url.includes('/description'))).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: /Apply suggested description/i }));
    expect(screen.getByRole('textbox', { name: /^Description$/i }))
      .toHaveValue('A generated description of the refund policy.');
  });

  it('shows an inline error when description generation fails, without blocking indexing', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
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
      if (method === 'GET' && url.endsWith('/api/admin/rag/collections')) {
        return jsonResponse([collection]);
      }
      if (method === 'GET' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents$/)) {
        return jsonResponse([]);
      }
      if (method === 'POST' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents\/preview$/)) {
        return jsonResponse({
          ...documentPreview,
          suggestions: { ...documentPreview.suggestions, llmAvailable: true },
        });
      }
      if (method === 'POST' && url.match(/\/api\/admin\/rag\/previews\/[^/]+\/description$/)) {
        return jsonResponse({ message: 'LLM description generation is disabled for this tenant.' }, false);
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const file = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/File/i), { target: { files: [file] } });
    });
    await screen.findByText('Chunk 1');

    await act(async () => {
      fireEvent.click(buttonByLabel(/Generate description with LLM/i));
    });

    expect(await screen.findByText('LLM description generation is disabled for this tenant.')).toBeInTheDocument();
    expect(buttonByLabel(/Index document/i)).not.toBeDisabled();
  });

  it('says once, without its id, that duplicate content is already held and replaces it only after the confirmation', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [document1],
      duplicateOnce: true,
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    // First attempt: declined, nothing replaced.
    fireEvent.change(screen.getByPlaceholderText('E.g.: Refund Policy 2026'), { target: { value: 'Refund Policy' } });
    fireEvent.change(screen.getByRole('textbox', { name: /Or paste the content/i }), { target: { value: 'Refunds take 5 days.' } });
    await act(async () => {
      fireEvent.click(buttonByLabel(/Index document/i));
    });
    let confirmDialog = await findConfirmDialog('already holds a document');
    expect(within(confirmDialog).getByText(/nothing was indexed again/i)).toBeInTheDocument();
    expect(confirmDialog.textContent).toContain(`'${document1.title}'.`);
    expect(confirmDialog.textContent).not.toContain('4f9c2a10');
    expect(confirmDialog.textContent).not.toContain('Already in this collection');
    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    });
    await waitFor(() => expect(onNotice).toHaveBeenCalledWith(`The collection already holds a document with the same content: '${document1.title}'. Nothing was indexed again.`));
    expect(calls.filter((call) => call.method === 'POST')).toHaveLength(1);
    expect(calls[0].url).not.toContain('replace=true');

    // Second attempt: the confirm button says "Replace" (not "Delete") and is not danger-styled.
    await act(async () => {
      fireEvent.click(buttonByLabel(/Index document/i));
    });
    confirmDialog = await findConfirmDialog('already holds a document');
    expect(within(confirmDialog).queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument();
    const replaceButton = within(confirmDialog).getByRole('button', { name: 'Replace' });
    expect(replaceButton.className).not.toMatch(/dangerous|danger/);
    await act(async () => {
      fireEvent.click(replaceButton);
    });
    await waitFor(() => expect(calls.some((call) => call.url.includes('replace=true'))).toBe(true));
  });

  it('sends previewId and chunking options when indexing a previewed file', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const file = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/File/i), { target: { files: [file] } });
    });
    await screen.findByText('Chunk 1');

    await act(async () => {
      fireEvent.click(buttonByLabel(/Index document/i));
    });

    await waitFor(() => expect(
      calls.some((call) => call.method === 'POST' && call.url.includes('/documents/upload'))
    ).toBe(true));
    const uploadCall = calls.find((call) => call.url.includes('/documents/upload'));
    expect(uploadCall?.body).toMatchObject({
      fileName: 'refund.md',
      previewId: 'preview-1',
      strategy: 'MarkdownAware',
      maxTokensPerChunk: '500',
    });
    expect(onNotice).toHaveBeenCalledWith(expect.stringContaining('indexed into'));
  });

  it('shows chunk progress for a Processing document and polls the list every 3 seconds until it is Ready', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      let current: unknown[] = [{
        ...document1,
        status: 'Processing',
        chunkCount: 0,
        chunksDone: 64,
        chunksTotal: 130,
      }];
      global.fetch = mockFetch({ documents: () => current }) as unknown as typeof fetch;

      render(
        <AuthProvider>
          <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
        </AuthProvider>
      );

      expect(await screen.findByText(/indexing 64 \/ 130 chunks/)).toBeInTheDocument();

      current = [{ ...document1, status: 'Ready', chunkCount: 130, chunksDone: 130, chunksTotal: 130 }];
      await act(async () => {
        await vi.advanceTimersByTimeAsync(3000);
      });

      expect(await screen.findByText(/130 chunks/)).toBeInTheDocument();
      expect(screen.queryByText(/indexing 64/)).not.toBeInTheDocument();
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows the error of a Failed document and retries it through the retry route', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    let current: unknown[] = [{ ...document1, status: 'Failed', chunkCount: 0, error: 'The vector store is unavailable.' }];
    global.fetch = mockFetch({
      documents: () => current,
      record: (method, url) => {
        calls.push({ method, url });
        if (url.endsWith('/retry')) {
          current = [{ ...document1, status: 'Processing', chunkCount: 0, chunksDone: 0, chunksTotal: 0 }];
        }
      },
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/The vector store is unavailable\./)).toBeInTheDocument();
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Retry Refund Policy' }));
    });

    await waitFor(() => expect(
      calls.some((call) => call.method === 'POST' && call.url.endsWith('/api/admin/rag/documents/doc-1/retry'))
    ).toBe(true));
    expect(await screen.findByText(/queued for indexing/)).toBeInTheDocument();
    expect(onNotice).toHaveBeenCalledWith('Refund Policy queued for another attempt.');
  });

  it('tags a Ready document that carries the graph_incomplete warning, in the row and in the details', async () => {
    global.fetch = mockFetch({
      documents: [
        { ...document1, warning: 'graph_incomplete' },
        { ...document1, id: 'doc-2', title: 'Shipping Policy', fileName: 'shipping.txt', warning: null },
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Shipping Policy')).toBeInTheDocument();
    const rowTags = screen.getAllByTestId('rag-document-warning');
    expect(rowTags).toHaveLength(1);
    expect(rowTags[0]).toHaveTextContent('Graph incomplete');
    expect(rowTags[0]).toHaveAttribute(
      'aria-label',
      'Indexed, but the knowledge graph is incomplete for this document; rebuild the graph to retry (no embedding cost).'
    );

    // Opening the warned document shows the same tag in the details card.
    await act(async () => {
      fireEvent.click(screen.getByText('Refund Policy'));
    });
    expect(screen.getAllByTestId('rag-document-warning')).toHaveLength(2);

    // A document without a warning has no tag in the details.
    await act(async () => {
      fireEvent.click(screen.getByText('Shipping Policy'));
    });
    expect(screen.getAllByTestId('rag-document-warning')).toHaveLength(1);
  });

  it('rebuilds the graph of a flagged document only after a confirmation that names the cost, then shows it running', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    let current: unknown[] = [{ ...document1, warning: 'graph_incomplete' }];
    global.fetch = mockFetch({
      documents: () => current,
      record: (method, url) => {
        calls.push({ method, url });
        if (url.endsWith('/rebuild-graph')) current = [{ ...document1, warning: 'graph_incomplete', graphRebuildRunning: true }];
      },
    }) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Refund Policy')).toBeInTheDocument();
    const rebuildCalls = () => calls.filter((call) => call.url.endsWith('/rebuild-graph'));

    // Declined: nothing is sent.
    fireEvent.click(screen.getAllByTestId('rag-rebuild-graph')[0]);
    let confirmDialog = await findConfirmDialog('no embedding cost occurs');
    expect(confirmDialog.textContent).toContain('Entity extraction tokens will be charged to your usage.');
    fireEvent.click(within(confirmDialog).getByText('Cancel'));
    expect(rebuildCalls()).toHaveLength(0);
    await waitFor(() => expect(
      screen.queryAllByRole('dialog').some((element) => element.className.includes('ant-modal-confirm'))
    ).toBe(false));

    // Accepted: the rebuild route is called for the document, and the row shows the running state.
    fireEvent.click(screen.getAllByTestId('rag-rebuild-graph')[0]);
    confirmDialog = await findConfirmDialog('no embedding cost occurs');
    await act(async () => {
      fireEvent.click(within(confirmDialog).getByText('Rebuild graph', { selector: 'span' }));
    });

    await waitFor(() => expect(rebuildCalls()).toHaveLength(1));
    expect(rebuildCalls()[0].method).toBe('POST');
    expect(rebuildCalls()[0].url.endsWith('/api/admin/rag/documents/doc-1/rebuild-graph')).toBe(true);
    expect(onNotice).toHaveBeenCalledWith('Rebuilding the knowledge graph of Refund Policy. The document stays searchable.');
    await waitFor(() => expect(screen.getByTestId('rag-rebuild-graph')).toBeDisabled());
    expect(screen.getByTestId('rag-rebuild-graph')).toHaveTextContent('Rebuilding graph');
  });

  it('offers the rebuild in the details of the open document too, and not for a document without the warning', async () => {
    global.fetch = mockFetch({
      documents: [
        { ...document1, warning: 'graph_incomplete' },
        { ...document1, id: 'doc-2', title: 'Shipping Policy', fileName: 'shipping.txt', warning: null },
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Shipping Policy')).toBeInTheDocument();
    expect(screen.getAllByTestId('rag-rebuild-graph')).toHaveLength(1);
    await act(async () => {
      fireEvent.click(screen.getByText('Refund Policy'));
    });
    expect(screen.getAllByTestId('rag-rebuild-graph')).toHaveLength(2);
    await act(async () => {
      fireEvent.click(screen.getByText('Shipping Policy'));
    });
    expect(screen.getAllByTestId('rag-rebuild-graph')).toHaveLength(1);
  });

  it('shows the answer of the server when the graph rebuild is refused', async () => {
    global.fetch = mockFetch({
      documents: [{ ...document1, warning: 'graph_incomplete' }],
      rebuildAnswer: { code: 'rag_graph_store_unavailable', message: 'This tenant has no knowledge graph store, so there is no graph to rebuild.' },
    }) as unknown as typeof fetch;
    const onError = vi.fn();

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={onError} />
      </AuthProvider>
    );

    expect(await screen.findByText('Refund Policy')).toBeInTheDocument();
    fireEvent.click(screen.getAllByTestId('rag-rebuild-graph')[0]);
    const confirmDialog = await findConfirmDialog('no embedding cost occurs');
    await act(async () => {
      fireEvent.click(within(confirmDialog).getByText('Rebuild graph', { selector: 'span' }));
    });

    await waitFor(() => expect(onError).toHaveBeenCalledWith('This tenant has no knowledge graph store, so there is no graph to rebuild.'));
  });

  it('shows no warning tag when no document carries a warning', async () => {
    global.fetch = mockFetch({ documents: [document1] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Refund Policy')).toBeInTheDocument();
    expect(screen.queryByTestId('rag-document-warning')).not.toBeInTheDocument();
  });

  it('offers chunking policies, re-previews with the chosen policy and sends its id on upload', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [],
      policies: [
        { id: 'policy-1', name: 'No chunking', chunking: null },
        {
          id: 'policy-2',
          name: 'Small chunks',
          chunking: {
            strategy: 'RecursiveCharacter',
            maxTokensPerChunk: 200,
            overlapTokens: 20,
            semanticBreakpointPercentile: 0.85,
          },
        },
      ],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const file = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/File/i), { target: { files: [file] } });
    });
    await screen.findByText('Chunk 1');
    openAdvanced();

    // The selector is an antd Select: open it and pick the option. Policies without a chunking default are not offered.
    const selector = await screen.findByRole('combobox', { name: 'Chunking policy' });
    fireEvent.mouseDown(selector);
    await screen.findByText('Small chunks', { selector: '.ant-select-item-option-content' });
    expect(screen.queryByText('No chunking', { selector: '.ant-select-item-option-content' })).not.toBeInTheDocument();
    await act(async () => {
      fireEvent.click(screen.getByText('Small chunks', { selector: '.ant-select-item-option-content' }));
    });

    await waitFor(() => expect(
      calls.filter((call) => call.url.includes('/documents/preview'))
    ).toHaveLength(2));
    expect(calls.filter((call) => call.url.includes('/documents/preview')).at(-1)?.body)
      .toMatchObject({ policyId: 'policy-2', maxTokensPerChunk: '200' });

    await screen.findByText('Chunk 1');
    await act(async () => {
      fireEvent.click(buttonByLabel(/Index document/i));
    });
    await waitFor(() => expect(calls.some((call) => call.url.includes('/documents/upload'))).toBe(true));
    expect(calls.find((call) => call.url.includes('/documents/upload'))?.body)
      .toMatchObject({ policyId: 'policy-2', maxTokensPerChunk: '200' });
  });

  it('requests a fresh preview and warns the admin when the save reports PreviewExpired', async () => {
    let previewCalls = 0;
    let uploadAttempted = false;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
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
      if (method === 'GET' && url.endsWith('/api/admin/rag/collections')) {
        return jsonResponse([collection]);
      }
      if (method === 'GET' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents$/)) {
        return jsonResponse([]);
      }
      if (method === 'POST' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents\/preview$/)) {
        previewCalls += 1;
        return jsonResponse(documentPreview);
      }
      if (method === 'POST' && url.match(/\/api\/admin\/rag\/collections\/[^/]+\/documents\/upload$/)) {
        uploadAttempted = true;
        return jsonResponse({ message: 'PreviewExpired' }, false);
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    }) as unknown as typeof fetch;

    let lastError: string | null = null;
    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={(message) => { lastError = message; }} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const file = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.change(screen.getByLabelText(/File/i), { target: { files: [file] } });
    });
    await screen.findByText('Chunk 1');
    expect(previewCalls).toBe(1);

    await act(async () => {
      fireEvent.click(buttonByLabel(/Index document/i));
    });

    await waitFor(() => expect(uploadAttempted).toBe(true));
    await waitFor(() => expect(previewCalls).toBe(2));
    expect(lastError).toContain('out of date');
  });

  it('has one button to add documents, and Cancel closes it', async () => {
    global.fetch = mockFetch({ documents: [document1] }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    expect(screen.getByText('Select a document')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Import$/ })).not.toBeInTheDocument();
    expect(screen.queryByPlaceholderText('E.g.: Refund Policy 2026')).not.toBeInTheDocument();

    openAddDocuments();
    // What is missing is said beside the save button; once it is complete the note appears.
    expect(screen.getByText('Required: Title, A file or pasted content').closest('.lari-form-footer')).not.toBeNull();
    fireEvent.change(screen.getByPlaceholderText('E.g.: Refund Policy 2026'), { target: { value: 'Refund Policy' } });
    fireEvent.change(screen.getByRole('textbox', { name: /Or paste the content/i }), { target: { value: 'Refunds take 5 days.' } });
    expect(screen.getByText(/split and embedded automatically/i)).toBeInTheDocument();

    fireEvent.click(buttonByLabel(/^Cancel$/));
    await waitFor(() => expect(screen.queryByPlaceholderText('E.g.: Refund Policy 2026')).not.toBeInTheDocument());
  });

  it('lists each document with its file and keeps seed markers out of the screen', async () => {
    global.fetch = mockFetch({
      collections: [{ ...collection, description: 'Customer support knowledge base. [fixture:rag-seed]' }],
      documents: [{ ...document1, title: 'Refund Policy [fixture:doc]', tags: ['finance', 'fixture'] }],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    expect(screen.getByText('Customer support knowledge base.', { selector: '.lari-admin-card__description' })).toBeInTheDocument();
    expect(screen.queryByText(/fixture/i)).not.toBeInTheDocument();
    expect(await screen.findAllByText('Refund Policy')).toHaveLength(1);
    expect(screen.getByText('refund-policy.txt · TXT')).toBeInTheDocument();
    expect(screen.getByText('4 chunks')).toBeInTheDocument();
  });

  it('saves the bookkeeping tags of seed data back unchanged although they are not shown', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [{ ...document1, tags: ['finance', 'fixture'] }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    fireEvent.click((await screen.findAllByText('Refund Policy'))[0]);
    expect(screen.getByText('Saving re-indexes 4 chunks.')).toBeInTheDocument();
    await act(async () => {
      fireEvent.click(buttonByLabel(/^Re-index$/));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'PUT')).toBe(true));
    expect(calls.find((call) => call.method === 'PUT')?.body).toMatchObject({ tags: ['finance', 'fixture'] });
  });

  it('keeps the Search button enabled and says what is missing when the question is empty', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch({
      documents: [document1],
      record: (method, url) => calls.push({ method, url }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    const searchButton = buttonByLabel(/^Search$/);
    expect(searchButton).not.toBeDisabled();
    fireEvent.click(searchButton);
    expect(await screen.findByText('Type a question first to test the search.')).toBeInTheDocument();
    expect(calls.some((call) => call.url.includes('/search'))).toBe(false);
  });

  it('accepts a dropped file in the drop zone and ignores one the list of types does not allow', async () => {
    const onError = vi.fn();
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={onError} />
      </AuthProvider>
    );

    await screen.findByRole('heading', { name: 'Support Docs' });
    openAddDocuments();
    const zone = document.querySelector('.rag-dropzone .ant-upload-btn') as HTMLElement;
    expect(zone).not.toBeNull();
    expect(screen.getByText('Drop files here, or click to choose')).toBeInTheDocument();

    const blocked = new File(['MZ'], 'setup.exe', { type: 'application/octet-stream' });
    await act(async () => {
      fireEvent.drop(zone, { dataTransfer: { files: [blocked], items: [], types: ['Files'] } });
    });
    expect(calls.some((call) => call.url.includes('/documents/preview'))).toBe(false);
    expect(onError).toHaveBeenCalledWith(expect.stringContaining('setup.exe is not a supported file type'));

    const dropped = new File(['# Refund Policy\n\nContent'], 'refund.md', { type: 'text/markdown' });
    await act(async () => {
      fireEvent.drop(zone, { dataTransfer: { files: [dropped], items: [], types: ['Files'] } });
    });
    await waitFor(() => expect(calls.some((call) => call.url.includes('/documents/preview'))).toBe(true));
    expect(await screen.findByText('Chunk 1')).toBeInTheDocument();
    openAdvanced();
    expect(screen.getByLabelText('Max tokens per chunk')).toBeInTheDocument();
  });

  it('switches source downloads on for the tenant, off until someone does', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    const toggle = await screen.findByRole('switch');
    expect(toggle).not.toBeChecked();
    fireEvent.click(toggle);

    await waitFor(() => expect(calls).toContainEqual({
      method: 'PUT', url: expect.stringContaining('/api/admin/rag/source-settings'), body: { allowSourceDownload: true },
    }));
    await waitFor(() => expect(toggle).toBeChecked());
  });

  it('makes a stored document reference only as soon as the choice changes', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch({
      documents: [{ ...document1, hasSourceFile: false, sourceAccess: 'FollowTenant' }],
      record: (method, url, body) => calls.push({ method, url, body }),
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <RagAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click((await screen.findAllByText('Refund Policy'))[0]);
    expect(await screen.findByText(/No original file is stored for this document/)).toBeInTheDocument();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Source download' }));
    fireEvent.click(await screen.findByText('Reference only (never downloadable)', { selector: '.ant-select-item-option-content' }));

    await waitFor(() => expect(calls).toContainEqual({
      method: 'PUT',
      url: expect.stringContaining('/api/admin/rag/documents/doc-1/source-access'),
      body: { sourceAccess: 'ReferenceOnly' },
    }));
    expect(calls.filter((call) => call.method === 'PUT')).toHaveLength(1);
  });

  it('offers the embedding modules in a plain select (no search box) with the informational model note', async () => {
    global.fetch = mockFetch({ collections: [] }) as unknown as typeof fetch;
    const modules = [{ name: 'openrouter', displayName: 'OpenRouter', category: 'ModelProvider', isEnabled: true }];

    render(
      <AuthProvider>
        <RagAdminPanel modules={modules as never} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByRole('button', { name: /Create collection/i }));
    openAdvanced();
    const select = screen.getByLabelText('Service that reads the documents');
    expect(select).toHaveAttribute('readonly');
    expect(select.closest('.ant-select')).not.toHaveClass('ant-select-show-search');
    expect(screen.getByText('Server default')).toBeInTheDocument();
    expect(screen.getByText('Empty uses the model configured on the service.')).toBeInTheDocument();
  });
});
