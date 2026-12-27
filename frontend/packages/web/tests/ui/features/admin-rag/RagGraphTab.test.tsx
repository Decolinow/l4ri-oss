import React from 'react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import RagAdminSection from '../../../../dist/features/admin-rag/RagAdminSection.js';

vi.setConfig({ testTimeout: 60000 });

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch }),
}));
// The other two tabs are not under test and mount many requests of their own.
vi.mock('../../../../dist/features/admin-rag/RagAdminPanel.js', () => ({ default: () => <div>Collections panel</div> }));
vi.mock('../../../../dist/features/admin-rag/RagPoliciesPanel.js', () => ({ default: () => <div>Policies panel</div> }));

const COLLECTION = '11111111-1111-4111-8111-111111111111';
const OTHER_COLLECTION = '22222222-2222-4222-8222-222222222222';
const DOCUMENT = '33333333-3333-4333-8333-333333333333';
const UNINDEXED = '44444444-4444-4444-8444-444444444444';

const response = (payload: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers(),
  json: async () => payload,
}) as unknown as Response;

const entity = (id: string, name: string, mentions = 3) => ({ id, name, type: 'Concept', normalizedName: name.toLowerCase(), mentions });

const collectionView = (overrides: Record<string, unknown> = {}) => ({
  collection: { id: COLLECTION, name: 'Help center', vectorStoreName: 'default-help', embeddingDimensions: 3, embeddingModuleName: 'google-gemini', embeddingModel: 'gemini-embedding-2' },
  graphAvailable: true,
  extractionEnabled: true,
  summary: { documents: 2, chunks: 12, entities: 5, relationships: 9 },
  documents: {
    total: 2, offset: 0, limit: 25,
    items: [
      { id: DOCUMENT, title: 'Returns policy', status: 'Ready', chunkCount: 120, entityCount: 4, graphIndexed: true },
      { id: UNINDEXED, title: 'Broken upload', status: 'Failed', chunkCount: 0, entityCount: 0, graphIndexed: false },
    ],
  },
  ...overrides,
});

const chunkItems = (from: number, count: number) => Array.from({ length: count }, (_, i) => ({
  index: from + i, graphChunkId: `${DOCUMENT}-${from + i}`, vectorPointId: `point-${from + i}`, found: true,
  sectionPath: 'Returns > Window', excerpt: `Excerpt of chunk ${from + i}`, entityCount: 1,
}));

const documentView = (overrides: Record<string, unknown> = {}) => ({
  document: { id: DOCUMENT, title: 'Returns policy', collectionId: COLLECTION, status: 'Ready', indexed: true, chunkCount: 120 },
  graphAvailable: true,
  graphIndexed: true,
  chunks: { total: 120, offset: 0, limit: 50, items: chunkItems(0, 50) },
  entities: [entity('e-returns', 'Returns window', 6), entity('e-refund', 'Refund', 2)],
  ...overrides,
});

const chunkDetail = (overrides: Record<string, unknown> = {}) => ({
  index: 3, graphAvailable: true, text: 'Items can be returned within thirty days.', sectionPath: 'Returns > Window',
  pageStart: 2, pageEnd: 2, charStart: 1200, charEnd: 1750,
  embedding: {
    vectorStoreName: 'default-help', pointId: 'point-3', dimensions: 3, distance: 'Cosine',
    embeddingModuleName: 'google-gemini', embeddingModel: 'gemini-embedding-2',
    payloadKeys: ['documentId', 'content'], found: true, vector: null,
  },
  entities: [entity('e-returns', 'Returns window', 6)],
  previous: { index: 2, excerpt: 'before' }, next: { index: 4, excerpt: 'after' },
  related: [{ index: 7, documentId: DOCUMENT, excerpt: 'related text', sharedEntities: 2 }],
  ...overrides,
});

interface Setup {
  collection?: unknown;
  document?: unknown;
  chunk?: unknown;
}

function setup({ collection = collectionView(), document = documentView(), chunk = chunkDetail() }: Setup = {}) {
  const calls: string[] = [];
  mockApi.apiFetch.mockImplementation(async (url: string) => {
    calls.push(url);
    if (url === '/api/admin/rag/collections') {
      return response([
        { id: COLLECTION, tenantId: 't', name: 'Help center', description: '', vectorStoreName: 'default-help', embeddingDimensions: 3, isEnabled: true, createdAt: '', updatedAt: '', queryLogEnabled: true },
        { id: OTHER_COLLECTION, tenantId: 't', name: 'Other', description: '', vectorStoreName: 'other', embeddingDimensions: 3, isEnabled: true, createdAt: '', updatedAt: '', queryLogEnabled: true },
      ]);
    }
    if (url.startsWith(`/api/admin/rag/collections/${COLLECTION}/graph`)) return response(collection);
    if (url.startsWith(`/api/admin/rag/documents/${DOCUMENT}/graph`)) {
      const offset = Number(new URL(url, 'http://x').searchParams.get('chunkOffset'));
      const payload = document as ReturnType<typeof documentView>;
      return response(offset > 0 ? { ...payload, chunks: { ...payload.chunks, offset, items: chunkItems(offset, 50) } } : payload);
    }
    if (url.startsWith(`/api/admin/rag/documents/${UNINDEXED}/graph`)) {
      return response(documentView({
        document: { id: UNINDEXED, title: 'Broken upload', collectionId: COLLECTION, status: 'Failed', indexed: false, chunkCount: 0 },
        graphIndexed: false, chunks: { total: 0, offset: 0, limit: 50, items: [] }, entities: [],
      }));
    }
    if (url.startsWith(`/api/admin/rag/documents/${DOCUMENT}/chunks/3`)) {
      const withVector = url.includes('includeVector=true');
      const payload = chunk as ReturnType<typeof chunkDetail>;
      return response(withVector ? { ...payload, embedding: { ...payload.embedding, vector: [0.25, 0.5, 0.75] } } : payload);
    }
    return response({}, 404);
  });
  return calls;
}

function renderSection(search: string, props: Partial<React.ComponentProps<typeof RagAdminSection>> = {}) {
  window.history.pushState(null, '', `/admin/rag${search}`);
  return render(<RagAdminSection graphEnabled onNotice={() => undefined} onError={() => undefined} {...props} />);
}

beforeEach(() => vi.clearAllMocks());
afterEach(() => window.history.pushState(null, '', '/'));

describe('RagGraphTab', () => {
  test('is absent when no graph module is enabled', async () => {
    renderSection('', { graphEnabled: false });

    expect(await screen.findByText('Collections panel')).toBeInTheDocument();
    expect(screen.queryByText('Graph')).not.toBeInTheDocument();

    // An address that asks for the tab opens Collections instead.
    window.history.pushState(null, '', `/admin/rag?view=graph&collection=${COLLECTION}`);
    act(() => { window.dispatchEvent(new PopStateEvent('popstate')); });
    expect(await screen.findByText('Collections panel')).toBeInTheDocument();
  });

  test('shows the explorer empty state when the collection has no entities', async () => {
    setup({ collection: collectionView({ summary: { documents: 2, chunks: 12, entities: 0, relationships: 0 } }) });
    renderSection(`?view=graph&collection=${COLLECTION}`);

    expect(await screen.findByText('The graph is empty')).toBeInTheDocument();
    expect(screen.getByText('Rag:EntityExtraction')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /entity extraction/i })).toHaveAttribute('href', expect.stringContaining('docs/rag'));
    expect(screen.queryByText(/Entity extraction is off/)).not.toBeInTheDocument();
  });

  test('says that extraction is off when extractionEnabled is false', async () => {
    setup({ collection: collectionView({ extractionEnabled: false, summary: { documents: 2, chunks: 12, entities: 0, relationships: 0 } }) });
    renderSection(`?view=graph&collection=${COLLECTION}`);

    expect(await screen.findByText(/Entity extraction is off/)).toBeInTheDocument();
  });

  test('lists the documents and loads the graph of the selected one', async () => {
    const calls = setup();
    renderSection(`?view=graph&collection=${COLLECTION}`);

    expect(await screen.findByText('Returns policy')).toBeInTheDocument();
    expect(screen.getByText(/12 chunks, 5 entities and 9 relationships in the graph/)).toBeInTheDocument();

    fireEvent.click(screen.getByText('Returns policy'));

    expect(await screen.findByText('Excerpt of chunk 0')).toBeInTheDocument();
    expect(calls.some((url) => url.startsWith(`/api/admin/rag/documents/${DOCUMENT}/graph?chunkOffset=0&chunkLimit=50`))).toBe(true);
    expect(screen.getByRole('group', { name: 'Returns policy and its entities' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Returns window, Concept, 1 connection' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /^Concept/ })).toHaveAttribute('aria-pressed', 'true');
    expect(window.location.search).toBe(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}`);
  });

  test('a node opens its detail panel, which opens the entity in the graph explorer', async () => {
    setup();
    renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}`);

    fireEvent.click(await screen.findByRole('button', { name: 'Returns window, Concept, 1 connection' }));

    expect(await screen.findByRole('complementary', { name: 'Returns window' })).toBeInTheDocument();
    expect(screen.getByText('returns window')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Open Returns window in the graph explorer' }));
    await waitFor(() => expect(window.location.search).toBe('?view=graph&mode=entities&entity=e-returns'));
  });

  test('the list view shows the entities as a table with the same data', async () => {
    setup();
    renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}`);

    fireEvent.click(await screen.findByText('List'));

    // The Nodes / Edges switch is a segmented control, not a tablist: find it by text. A findByRole('tab') that
    // never matches would poll for the whole asyncUtilTimeout before a fallback ran.
    expect(await screen.findByText('Nodes (3)')).toBeInTheDocument();
    expect(screen.getByText('Returns window').closest('td')).not.toBeNull();
    expect(screen.getByText('Refund').closest('td')).not.toBeNull();
  });

  test('keeps the documents table inside its column, with no sideways scroll', async () => {
    setup();
    renderSection('?view=graph');
    const cell = await screen.findByRole('columnheader', { name: 'Document' });
    expect(cell.closest('table')!.getAttribute('style') ?? '').not.toContain('max-content');
  });

  test('pages the chunks', async () => {
    const calls = setup();
    renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}`);

    expect(await screen.findByText('Excerpt of chunk 49')).toBeInTheDocument();
    expect(screen.queryByText('Excerpt of chunk 50')).not.toBeInTheDocument();

    fireEvent.click(screen.getByText('Load more chunks (50 of 120)'));

    expect(await screen.findByText('Excerpt of chunk 50')).toBeInTheDocument();
    expect(screen.getByText('Excerpt of chunk 0')).toBeInTheDocument();
    expect(calls.some((url) => url.includes('chunkOffset=50'))).toBe(true);
    expect(screen.getByText('Load more chunks (100 of 120)')).toBeInTheDocument();
  });

  test('opens the chunk drawer with the embedding record', async () => {
    setup();
    renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}`);

    fireEvent.click(await screen.findByText('Excerpt of chunk 3'));

    expect(await screen.findByText('Items can be returned within thirty days.')).toBeInTheDocument();
    expect(screen.getByText('point-3')).toBeInTheDocument();
    expect(screen.getByText('Vector store')).toBeInTheDocument();
    expect(screen.getAllByText('default-help').length).toBeGreaterThan(0);
    expect(screen.getByText('Cosine')).toBeInTheDocument();
    expect(screen.getByText('gemini-embedding-2')).toBeInTheDocument();
    expect(screen.getByText('google-gemini')).toBeInTheDocument();
    expect(screen.getByText('content')).toBeInTheDocument();
    expect(screen.getByText('Previous chunk (2)')).toBeInTheDocument();
    expect(screen.getByText('Next chunk (4)')).toBeInTheDocument();
    expect(window.location.search).toContain('&chunk=3');

    // A neighbour opens in the same drawer and writes its own index.
    fireEvent.click(screen.getByText('Next chunk (4)'));
    expect(window.location.search).toContain('&chunk=4');
  });

  test('shows Not indexed and Not found in the vector store', async () => {
    setup({ document: documentView({ chunks: { total: 120, offset: 0, limit: 50, items: [{ ...chunkItems(0, 1)[0], found: false, excerpt: '' }] } }) });
    const { unmount } = renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}`);
    expect(await screen.findByText('Not found in the vector store')).toBeInTheDocument();
    unmount();

    setup();
    renderSection(`?view=graph&collection=${COLLECTION}&document=${UNINDEXED}`);
    expect(await screen.findByText('Not indexed', { selector: '.ant-alert-title, .ant-alert-message' })).toBeInTheDocument();
  });

  test('the drawer says Not found in the vector store for a chunk without a point', async () => {
    setup({ chunk: chunkDetail({ embedding: { ...chunkDetail().embedding, found: false, payloadKeys: [] } }) });
    renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}&chunk=3`);

    expect(await screen.findByText('Not found in the vector store')).toBeInTheDocument();
    expect(screen.queryByText('Show vector')).not.toBeInTheDocument();
  });

  test('the vector is requested only after the button', async () => {
    const calls = setup();
    renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}&chunk=3`);

    expect(await screen.findByText('Show vector')).toBeInTheDocument();
    expect(calls.some((url) => url.includes('includeVector'))).toBe(false);

    fireEvent.click(screen.getByText('Show vector'));

    expect(await screen.findByText('[0.25, 0.5, 0.75]')).toBeInTheDocument();
    expect(calls.filter((url) => url.includes('includeVector=true'))).toHaveLength(1);
  });

  test('opens the Entities mode on an entity', async () => {
    setup();
    renderSection(`?view=graph&collection=${COLLECTION}&document=${DOCUMENT}&chunk=3`);

    // The drawer lists the entity of the chunk (with its type) and the document lists it among its top entities.
    fireEvent.click(await screen.findByText('Returns window (Concept)'));

    await waitFor(() => expect(window.location.search).toBe('?view=graph&mode=entities&entity=e-returns'));
  });

  test('a collection that is not the default is selected from the address, and a missing one is reported', async () => {
    setup();
    renderSection(`?view=graph&collection=${OTHER_COLLECTION}`);

    await waitFor(() => expect(mockApi.apiFetch).toHaveBeenCalledWith(expect.stringContaining(`/collections/${OTHER_COLLECTION}/graph`), undefined));
    expect(await screen.findByText('This collection does not exist.')).toBeInTheDocument();
  });
});
