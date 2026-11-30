import React from 'react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import RagAdminSection from '../../../../dist/features/admin-rag/RagAdminSection.js';

vi.setConfig({ testTimeout: 60000 });

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch }),
}));
vi.mock('../../../../dist/features/admin-rag/RagAdminPanel.js', () => ({
  default: ({ onSelectedCollectionChange }: { onSelectedCollectionChange?: (id: string) => void }) => {
    React.useEffect(() => { onSelectedCollectionChange?.('22222222-2222-4222-8222-222222222222'); }, [onSelectedCollectionChange]);
    return <div>Collections panel</div>;
  },
}));
vi.mock('../../../../dist/features/admin-rag/RagPoliciesPanel.js', () => ({ default: () => <div>Policies panel</div> }));

const FIRST = '11111111-1111-4111-8111-111111111111';
const SECOND = '22222222-2222-4222-8222-222222222222';
const DOCUMENT = '33333333-3333-4333-8333-333333333333';

const response = (payload: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers(),
  json: async () => payload,
}) as unknown as Response;

const collection = (id: string, name: string) => ({ id, tenantId: 't', name, description: '', vectorStoreName: name, embeddingDimensions: 3, isEnabled: true, createdAt: '', updatedAt: '', queryLogEnabled: true });
const graphOf = (id: string) => ({
  collection: { id, name: 'c', vectorStoreName: 'v', embeddingDimensions: 3 },
  graphAvailable: true, extractionEnabled: true, summary: { documents: 1, chunks: 2, entities: 1, relationships: 1 },
  documents: { total: 1, offset: 0, limit: 25, items: [{ id: DOCUMENT, title: 'Returns policy', status: 'Ready', chunkCount: 2, entityCount: 1, graphIndexed: true }] },
});
const documentGraph = {
  document: { id: DOCUMENT, title: 'Returns policy', collectionId: SECOND, status: 'Ready', indexed: true, chunkCount: 2 },
  graphAvailable: true, graphIndexed: true,
  chunks: { total: 2, offset: 0, limit: 50, items: [0, 1].map((index) => ({ index, graphChunkId: `${DOCUMENT}-${index}`, vectorPointId: `p-${index}`, found: true, sectionPath: null, excerpt: `Chunk ${index} text`, entityCount: 0 })) },
  entities: [],
};

function setup() {
  mockApi.apiFetch.mockImplementation(async (url: string) => {
    if (url === '/api/admin/rag/collections') return response([collection(FIRST, 'First'), collection(SECOND, 'Second')]);
    const match = url.match(/collections\/([^/]+)\/graph/);
    if (match) return response(graphOf(match[1]));
    if (url.includes(`documents/${DOCUMENT}/graph`)) return response(documentGraph);
    if (url === '/api/admin/graph/summary') return response({ entities: 1, relationships: 0, documents: 1, chunks: 2, entityTypes: [{ type: 'Person', count: 1 }] });
    if (url.startsWith('/api/admin/graph/entities?')) return response({ items: [{ id: 'e-ada', name: 'Ada', type: 'Person', normalizedName: 'ada', mentions: 2 }], hasMore: false });
    if (url === '/api/admin/graph/entities/e-ada') {
      return response({
        entity: { id: 'e-ada', name: 'Ada', type: 'Person', normalizedName: 'ada', mentions: 2 }, neighbors: [], totalNeighbors: 0,
        sources: [{ documentId: DOCUMENT, collectionId: SECOND, documentTitle: 'Returns policy', chunkId: `${DOCUMENT}-1`, chunkIndex: 1, excerpt: 'Ada returned it' }], totalSources: 1,
      });
    }
    return response({}, 404);
  });
}

function renderSection(search: string, props: Partial<React.ComponentProps<typeof RagAdminSection>> = {}) {
  window.history.pushState(null, '', `/admin/rag${search}`);
  return render(<RagAdminSection graphEnabled onNotice={() => undefined} onError={() => undefined} {...props} />);
}

beforeEach(() => { vi.clearAllMocks(); setup(); });
afterEach(() => window.history.pushState(null, '', '/'));

describe('RagAdminSection address contract', () => {
  test('reads and writes view, collection, document and chunk in the address', async () => {
    renderSection('?view=policies');
    expect(await screen.findByText('Policies panel')).toBeInTheDocument();

    // The default tab keeps the plain address.
    fireEvent.click(screen.getByText('Collections'));
    expect(await screen.findByText('Collections panel')).toBeInTheDocument();
    expect(window.location.pathname + window.location.search).toBe('/admin/rag');

    // The Graph tab opens on the collection the Collections tab had open, and writes it to the address.
    fireEvent.click(screen.getByText('Graph'));
    expect(await screen.findByText('Returns policy')).toBeInTheDocument();
    await waitFor(() => expect(window.location.search).toBe(`?view=graph&collection=${SECOND}`));

    fireEvent.click(screen.getByText('Returns policy'));
    await waitFor(() => expect(window.location.search).toBe(`?view=graph&collection=${SECOND}&document=${DOCUMENT}`));
    fireEvent.click(await screen.findByText('Chunk 1 text'));
    await waitFor(() => expect(window.location.search).toBe(`?view=graph&collection=${SECOND}&document=${DOCUMENT}&chunk=1`));

    // The back button restores what the address says.
    window.history.pushState(null, '', '/admin/rag?view=policies');
    act(() => { window.dispatchEvent(new PopStateEvent('popstate')); });
    expect(await screen.findByText('Policies panel')).toBeInTheDocument();
  });

  test('opens the document and chunk named in the address', async () => {
    renderSection(`?view=graph&collection=${FIRST}&document=${DOCUMENT}&chunk=1`);

    expect(await screen.findByText('Chunk 0 text')).toBeInTheDocument();
    expect(await screen.findByText('Chunk 1')).toBeInTheDocument(); // the drawer title
  });

  test('writes through the host router when one is given', async () => {
    const onNavigatePath = vi.fn();
    renderSection('?view=policies', { onNavigatePath });
    await screen.findByText('Policies panel');

    fireEvent.click(screen.getByText('Collections'));

    expect(onNavigatePath).toHaveBeenCalledWith('/admin/rag');
  });

  test('ignores a malformed parameter', async () => {
    renderSection('?view=nonsense');
    expect(await screen.findByText('Collections panel')).toBeInTheDocument();

    // A malformed collection falls back to the default one; a document or chunk without a valid collection or document is dropped.
    window.history.pushState(null, '', '/admin/rag?view=graph&collection=not-a-guid&document=also-not&chunk=-3');
    act(() => { window.dispatchEvent(new PopStateEvent('popstate')); });
    expect(await screen.findByText('Returns policy')).toBeInTheDocument();
    await waitFor(() => expect(window.location.search).toBe(`?view=graph&collection=${SECOND}`));
    expect(screen.queryByText('Chunk 0 text')).not.toBeInTheDocument();

    window.history.pushState(null, '', `/admin/rag?view=graph&collection=${FIRST}&document=${DOCUMENT}&chunk=abc`);
    act(() => { window.dispatchEvent(new PopStateEvent('popstate')); });
    expect(await screen.findByText('Chunk 0 text')).toBeInTheDocument();
    expect(screen.queryByText('Chunk 1')).not.toBeInTheDocument();
  });

  test('the Entities mode is addressable, selects an entity and opens one of its sources in the Documents mode', async () => {
    renderSection('?view=graph&mode=entities&entity=e-ada');

    // The entity of the address opens on load: its sources table is the proof.
    expect(await screen.findByText('Ada returned it')).toBeInTheDocument();

    fireEvent.click(await screen.findByRole('button', { name: /Open chunk 1 of Returns policy/ }));
    await waitFor(() => expect(window.location.search).toBe(`?view=graph&collection=${SECOND}&document=${DOCUMENT}&chunk=1`));
    expect(await screen.findByText('Chunk 0 text')).toBeInTheDocument();
  });

  test('the Documents and Entities switch writes the mode to the address', async () => {
    renderSection(`?view=graph&collection=${FIRST}`);
    expect(await screen.findByText('Returns policy')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('radio', { name: 'Entities' }));
    await waitFor(() => expect(window.location.search).toBe('?view=graph&mode=entities'));
    fireEvent.click(await screen.findByText('Ada'));
    await waitFor(() => expect(window.location.search).toBe('?view=graph&mode=entities&entity=e-ada'));

    // Back to Documents: the collection the tab had open is selected again.
    fireEvent.click(screen.getByRole('radio', { name: 'Documents' }));
    await waitFor(() => expect(window.location.search).toBe(`?view=graph&collection=${FIRST}`));
  });
});
