import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { RagSourcesView } from '../../../../dist/features/chat/RagSourcesView.js';

const sources = [
  { documentId: 'doc-open', title: 'Refund Policy' },
  { documentId: 'doc-closed', title: 'Internal Notes' },
];

function fetcherFor(downloadable: unknown[]) {
  return vi.fn(async (path: string, _init?: RequestInit) => (path.endsWith('/sources/lookup')
    ? new Response(JSON.stringify({ sources: downloadable }), { status: 200 })
    : new Response('file bytes', { status: 200 })));
}

const openList = () => fireEvent.click(screen.getByText('2 sources consulted'));

describe('RagSourcesView', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('cites every source by title and offers a download only where the server allows it', async () => {
    const fetcher = fetcherFor([{ documentId: 'doc-open', fileName: 'refund.pdf', sizeBytes: 10 }]);
    render(<RagSourcesView sources={sources} fetcher={fetcher} />);
    openList();

    expect(await screen.findByRole('button', { name: 'Download Refund Policy' })).toBeInTheDocument();
    expect(screen.getByText('Internal Notes')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Download Internal Notes' })).not.toBeInTheDocument();
    expect(JSON.parse(String(fetcher.mock.calls[0][1]?.body))).toEqual({ documentIds: ['doc-open', 'doc-closed'] });
  });

  it('downloads through the API route and saves the file under the server name', async () => {
    URL.createObjectURL = vi.fn(() => 'blob:source');
    URL.revokeObjectURL = vi.fn();
    const saved: string[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function click(this: HTMLAnchorElement) {
      saved.push(this.download);
    });
    const fetcher = fetcherFor([{ documentId: 'doc-open', fileName: 'refund.pdf', sizeBytes: 10 }]);
    render(<RagSourcesView sources={sources} fetcher={fetcher} />);
    openList();
    fireEvent.click(await screen.findByRole('button', { name: 'Download Refund Policy' }));

    await waitFor(() => expect(saved).toEqual(['refund.pdf']));
    expect(fetcher.mock.calls[1][0]).toBe('/api/lari/knowledge/documents/doc-open/source');
  });

  it('keeps the titles and offers nothing when the lookup fails or there is no fetcher', async () => {
    const failing = vi.fn(async () => new Response('', { status: 500 }));
    const view = render(<RagSourcesView sources={sources} fetcher={failing} />);
    openList();
    await waitFor(() => expect(failing).toHaveBeenCalled());
    expect(screen.getByText('Refund Policy')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Download/ })).not.toBeInTheDocument();
    view.unmount();

    render(<RagSourcesView sources={sources} />);
    openList();
    expect(screen.getByText('Internal Notes')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Download/ })).not.toBeInTheDocument();
  });
});
