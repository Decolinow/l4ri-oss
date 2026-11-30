import React from 'react';
import { beforeEach, describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import RagGraphEntities from '../../../../dist/features/admin-rag/RagGraphEntities.js';
import { buildRagEntityModel } from '../../../../dist/features/admin-rag/ragGraphModel.js';

vi.setConfig({ testTimeout: 30000 });

const mockApi = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mockApi.apiFetch }),
}));

const response = (payload: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers(),
  json: async () => payload,
}) as unknown as Response;

const entity = (id: string, name: string, type = 'Person', mentions = 1) => ({ id, name, type, normalizedName: name.toLowerCase(), mentions });

const summary = { entities: 3, relationships: 5, documents: 2, chunks: 3, entityTypes: [{ type: 'Person', count: 2 }, { type: 'Organization', count: 1 }] };
const detail = {
  entity: entity('e-ada', 'Ada', 'Person', 2),
  neighbors: [{ entity: entity('e-acme', 'Acme', 'Organization', 2), sharedChunks: 2 }, { entity: entity('e-paris', 'Paris', 'Location', 1), sharedChunks: 1 }],
  totalNeighbors: 2,
  sources: [{ documentId: 'd1', documentTitle: 'Doc A', chunkId: 'd1-0', chunkIndex: 0, excerpt: 'Ada works at Acme' }],
  totalSources: 1,
};

function setup(summaryPayload: unknown) {
  const calls: string[] = [];
  mockApi.apiFetch.mockImplementation(async (url: string) => {
    calls.push(url);
    if (url === '/api/admin/graph/summary') return response(summaryPayload);
    if (url.startsWith('/api/admin/graph/entities?')) return response({ items: [entity('e-ada', 'Ada', 'Person', 2), entity('e-acme', 'Acme', 'Organization', 2)], hasMore: false });
    if (url === '/api/admin/graph/entities/e-ada') return response(detail);
    if (url === '/api/admin/graph/entities/e-acme') return response({ ...detail, entity: entity('e-acme', 'Acme', 'Organization', 2), neighbors: [] , totalNeighbors: 0 });
    return response({}, 404);
  });
  return calls;
}

beforeEach(() => vi.clearAllMocks());

describe('RagGraphEntities (the Entities mode of the RAG Graph tab)', () => {
  test('explains how the graph fills when it has no entities, with a docs link', async () => {
    setup({ entities: 0, relationships: 0, documents: 0, chunks: 0, entityTypes: [] });
    render(<RagGraphEntities onError={() => undefined} />);

    expect(await screen.findByText('The graph is empty')).toBeInTheDocument();
    expect(screen.getByText('Rag:EntityExtraction')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /entity extraction/i })).toHaveAttribute('href', expect.stringContaining('docs/rag'));
  });

  test('shows the counts, searches entities and opens one with neighbors and sources', async () => {
    const calls = setup(summary);
    render(<RagGraphEntities onError={() => undefined} />);

    expect(await screen.findByText('Entities')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Person (2)' })).toBeInTheDocument();
    expect(await screen.findByText('Ada')).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText('Search entities by name'), { target: { value: 'ad' } });
    fireEvent.keyDown(screen.getByLabelText('Search entities by name'), { key: 'Enter', code: 'Enter', charCode: 13 });
    await waitFor(() => expect(calls.some((url) => url.includes('q=ad'))).toBe(true));

    fireEvent.click(screen.getByText('Ada'));
    expect(await screen.findByRole('group', { name: 'Neighbors of Ada' })).toBeInTheDocument();
    expect(screen.getByText('Doc A')).toBeInTheDocument();
    // The table alternative lists every neighbor the picture draws.
    const neighbors = screen.getAllByRole('button', { name: 'Open Acme' });
    expect(neighbors.length).toBeGreaterThanOrEqual(1);
    expect(screen.getAllByText('Shared chunks').length).toBeGreaterThan(0);
  });

  test('a neighbor in the picture opens that entity from its detail panel', async () => {
    const calls = setup(summary);
    render(<RagGraphEntities onError={() => undefined} />);
    fireEvent.click(await screen.findByText('Ada'));
    const group = await screen.findByRole('group', { name: 'Neighbors of Ada' });

    fireEvent.click(within(group).getByRole('button', { name: /^Acme,/ }));
    fireEvent.click(await screen.findByRole('button', { name: 'Open this entity' }));

    await waitFor(() => expect(calls).toContain('/api/admin/graph/entities/e-acme'));
  });

  test('shows an error state when the graph cannot be read', async () => {
    mockApi.apiFetch.mockResolvedValue(response({ message: 'The active graph store does not support exploration.' }, 501));
    render(<RagGraphEntities onError={() => undefined} />);
    expect(await screen.findByRole('button', { name: /retry/i })).toBeInTheDocument();
  });

  test('clearing the search box searches again with no query, and Load more pages through the submitted query only', async () => {
    const calls: string[] = [];
    mockApi.apiFetch.mockImplementation(async (url: string) => {
      calls.push(url);
      if (url === '/api/admin/graph/summary') return response(summary);
      if (url.startsWith('/api/admin/graph/entities?')) return response({ items: [entity('e-ada', 'Ada')], hasMore: true });
      return response({}, 404);
    });
    render(<RagGraphEntities onError={() => undefined} />);
    await screen.findByText('Ada');

    const box = screen.getByLabelText('Search entities by name');
    fireEvent.change(box, { target: { value: 'ad' } });
    fireEvent.keyDown(box, { key: 'Enter', code: 'Enter', charCode: 13 });
    await waitFor(() => expect(calls.some((url) => url.includes('q=ad'))).toBe(true));

    // Text typed after the search is not part of it: paging keeps q=ad.
    fireEvent.change(box, { target: { value: 'zzz' } });
    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    await waitFor(() => expect(calls.some((url) => url.includes('offset=1'))).toBe(true));
    const page = calls.find((url) => url.includes('offset=1'))!;
    expect(page).toContain('q=ad');
    expect(page).not.toContain('zzz');

    const before = calls.length;
    fireEvent.click(screen.getByLabelText('close-circle'));
    await waitFor(() => expect(calls.length).toBeGreaterThan(before));
    const cleared = calls[calls.length - 1];
    expect(cleared).toContain('/api/admin/graph/entities?');
    expect(cleared).not.toContain('q=');
  });

  test('an older entity response that returns late does not replace the one that was opened last', async () => {
    const releases: Record<string, (value: Response) => void> = {};
    mockApi.apiFetch.mockImplementation(async (url: string) => {
      if (url === '/api/admin/graph/summary') return response(summary);
      if (url.startsWith('/api/admin/graph/entities?')) return response({ items: [entity('e-ada', 'Ada'), entity('e-acme', 'Acme', 'Organization')], hasMore: false });
      if (url === '/api/admin/graph/entities/e-ada') return new Promise<Response>((resolve) => { releases.ada = resolve; });
      if (url === '/api/admin/graph/entities/e-acme') return response({ ...detail, entity: entity('e-acme', 'Acme', 'Organization', 2), neighbors: [], totalNeighbors: 0, sources: [] });
      return response({}, 404);
    });
    render(<RagGraphEntities onError={() => undefined} />);

    fireEvent.click(await screen.findByText('Ada'));
    await waitFor(() => expect(releases.ada).toBeDefined());
    fireEvent.click(screen.getByText('Acme'));
    expect(await screen.findByText('Id')).toBeInTheDocument();
    releases.ada(response(detail));
    await new Promise((resolve) => setTimeout(resolve, 50));
    // The card still shows Acme (its id), not the late Ada response.
    expect(screen.getByText('e-acme')).toBeInTheDocument();
    expect(screen.queryByText('e-ada')).not.toBeInTheDocument();
  });
});

describe('RagGraphEntities links with the RAG screen', () => {
  test('selecting an entity writes it through onSelectEntity and the address-driven entity opens its detail', async () => {
    const calls = setup(summary);
    const onSelectEntity = vi.fn();
    const { rerender } = render(<RagGraphEntities onError={() => undefined} onSelectEntity={onSelectEntity} />);

    fireEvent.click(await screen.findByText('Ada'));
    expect(onSelectEntity).toHaveBeenCalledWith('e-ada');
    // Nothing opens until the address says so.
    expect(calls).not.toContain('/api/admin/graph/entities/e-ada');

    rerender(<RagGraphEntities onError={() => undefined} onSelectEntity={onSelectEntity} entityId="e-ada" />);
    await waitFor(() => expect(calls).toContain('/api/admin/graph/entities/e-ada'));
    expect(await screen.findByRole('group', { name: 'Neighbors of Ada' })).toBeInTheDocument();

    // A new entity in the address opens too (a neighbor, the back button).
    rerender(<RagGraphEntities onError={() => undefined} onSelectEntity={onSelectEntity} entityId="e-acme" />);
    await waitFor(() => expect(calls).toContain('/api/admin/graph/entities/e-acme'));
  });

  test('opens the entity named in the address', async () => {
    const calls = setup(summary);
    render(<RagGraphEntities onError={() => undefined} entityId="e-ada" />);

    expect(await screen.findByRole('group', { name: 'Neighbors of Ada' })).toBeInTheDocument();
    expect(calls.filter((url) => url === '/api/admin/graph/entities/e-ada')).toHaveLength(1);
  });

  test('does not open an entity named in the address when the graph is empty', async () => {
    const calls = setup({ entities: 0, relationships: 0, documents: 0, chunks: 0, entityTypes: [] });
    render(<RagGraphEntities onError={() => undefined} entityId="e-ada" />);

    expect(await screen.findByText('The graph is empty')).toBeInTheDocument();
    expect(calls.some((url) => url.startsWith('/api/admin/graph/entities/'))).toBe(false);
  });

  test('links a source to the RAG tab', async () => {
    setup(summary);
    mockApi.apiFetch.mockImplementation(async (url: string) => {
      if (url === '/api/admin/graph/summary') return response(summary);
      if (url.startsWith('/api/admin/graph/entities?')) return response({ items: [entity('e-ada', 'Ada', 'Person', 2)], hasMore: false });
      if (url === '/api/admin/graph/entities/e-ada') {
        return response({
          ...detail,
          sources: [
            { documentId: 'd1', documentTitle: 'Doc A', chunkId: 'd1-3', chunkIndex: 3, excerpt: 'linked', collectionId: 'c1', vectorPointId: 'p3' },
            { documentId: 'd2', documentTitle: 'Doc B', chunkId: 'd2-0', chunkIndex: 0, excerpt: 'not in the catalog', collectionId: null, vectorPointId: null },
          ],
          totalSources: 2,
        });
      }
      return response({}, 404);
    });
    const onOpenRagDocument = vi.fn();
    render(<RagGraphEntities onError={() => undefined} onOpenRagDocument={onOpenRagDocument} />);

    fireEvent.click(await screen.findByText('Ada'));
    const links = await screen.findAllByText('Open in RAG');
    expect(links).toHaveLength(1);
    fireEvent.click(links[0]);

    expect(onOpenRagDocument).toHaveBeenCalledWith('c1', 'd1', 3);
  });
});

describe('RagGraphEntities sources table', () => {
  test('keeps the Excerpt column inside the card: the excerpt wraps instead of forcing a horizontal scroll', async () => {
    setup(summary);
    const longExcerpt = 'Ada Lovelace worked at Acme on the analytical engine notes and published a long translation with her own annotations. '.repeat(4);
    mockApi.apiFetch.mockImplementation(async (url: string) => {
      if (url === '/api/admin/graph/summary') return response(summary);
      if (url.startsWith('/api/admin/graph/entities?')) return response({ items: [entity('e-ada', 'Ada', 'Person', 2)], hasMore: false });
      if (url === '/api/admin/graph/entities/e-ada') return response({ ...detail, sources: [{ ...detail.sources[0], excerpt: longExcerpt }] });
      return response({}, 404);
    });
    const { container } = render(<RagGraphEntities onError={() => undefined} />);

    fireEvent.click(await screen.findByText('Ada'));
    const excerpt = await screen.findByText(longExcerpt.trim());
    expect(excerpt).toHaveClass('lari-cell-excerpt');
    expect(excerpt).not.toHaveClass('lari-cell-clamp--wide');
    expect(screen.getByRole('columnheader', { name: 'Excerpt' })).toBeInTheDocument();
    // The sources table is the one with the Excerpt column: it does not ask for max-content width (which scrolls sideways in a narrow card).
    const table = excerpt.closest('table') as HTMLTableElement;
    expect(table.style.minWidth).not.toBe('max-content');
    expect(container.querySelector('.ant-table-sticky-scroll')).toBeNull();
  });
});

describe('RagGraphEntities layout', () => {
  test('the type chips carry counts and filter the list', async () => {
    const calls = setup(summary);
    render(<RagGraphEntities onError={() => undefined} />);
    await screen.findByText('Ada');

    const chip = screen.getByRole('button', { name: 'Organization (1)' });
    expect(chip).toHaveAttribute('aria-pressed', 'false');
    fireEvent.click(chip);

    await waitFor(() => expect(calls.some((url) => url.includes('type=Organization'))).toBe(true));
    expect(screen.getByRole('button', { name: 'Organization (1)' })).toHaveAttribute('aria-pressed', 'true');
  });

  test('puts the search box and the type select in one row', async () => {
    setup(summary);
    const { container } = render(<RagGraphEntities onError={() => undefined} />);
    await screen.findByText('Ada');

    const row = container.querySelector('.graph-search-row') as HTMLElement;
    expect(row).not.toBeNull();
    expect(within(row).getByLabelText('Search entities by name')).toBeInTheDocument();
    expect(within(row).getByRole('combobox', { name: 'Filter by entity type' })).toBeInTheDocument();
  });

  test('keeps the empty state to one short line and moves the setting name to the technical details', async () => {
    setup({ entities: 0, relationships: 0, documents: 0, chunks: 0, entityTypes: [] });
    const { container } = render(<RagGraphEntities onError={() => undefined} />);

    await screen.findByText('The graph is empty');
    const line = screen.getByText(/Index documents with entity extraction/);
    expect((line.textContent ?? '').length).toBeLessThanOrEqual(56);
    expect(container.querySelector('details.lari-technical-details')?.textContent).toContain('Rag:EntityExtraction');
  });

  test('the result list scrolls in its own box instead of making the page long', async () => {
    setup(summary);
    const { container } = render(<RagGraphEntities onError={() => undefined} />);
    await screen.findByText('Ada');

    expect(container.querySelector('.ant-table-body')).not.toBeNull();
  });
});

describe('buildRagEntityModel', () => {
  test('puts the entity in the middle with one undirected edge per neighbour, weighted by the shared chunks', () => {
    const model = buildRagEntityModel({ ...detail, neighbors: [{ entity: entity('n1', 'N1', 'Person'), sharedChunks: 4 }, { entity: entity('n2', 'N2', ''), sharedChunks: 1 }], totalNeighbors: 2 });

    expect(model.nodes.map((node) => node.id)).toEqual(['e-ada', 'n1', 'n2']);
    expect(model.nodes[2].kind).toBe('Other');
    expect(model.edges.map((edge) => [edge.source, edge.target, edge.weight, edge.directed])).toEqual([['e-ada', 'n1', 4, false], ['e-ada', 'n2', 1, false]]);
  });

  test('an entity without neighbours is a single node', () => {
    const model = buildRagEntityModel({ ...detail, neighbors: [], totalNeighbors: 0 });
    expect(model.nodes).toHaveLength(1);
    expect(model.edges).toEqual([]);
  });
});
