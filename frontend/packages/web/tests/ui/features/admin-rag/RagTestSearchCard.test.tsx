import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { RagTestSearchCard } from '../../../../src/features/admin-rag/RagTestSearchCard';
import type { RagCollection } from '../../../../src/types';

const requestJson = vi.hoisted(() => vi.fn());

vi.mock('../../../../src/hooks/useApiRequest', () => ({ useApiRequest: () => requestJson }));
vi.mock('../../../../src/hooks/useFormatters', () => ({ useAdminFormatters: () => ({ locale: 'en' }) }));
vi.mock('../../../../src/features/admin-rag/ragAgents', () => ({ useListedAgents: () => [], agentsUsing: () => [] }));

const collection = { id: 'c1', name: 'Manual' } as unknown as RagCollection;

describe('RagTestSearchCard', () => {
  it('tags only the ways that found a passage, together, with one technical details block', async () => {
    requestJson.mockResolvedValue({
      settings: { origin: 'standard', hyDEAvailable: false, hybridSearch: { vectorEnabled: true, keywordEnabled: true, graphEnabled: true, maxResults: 5 } },
      summary: { degradations: [] },
      results: [{ content: 'Passage', score: 0.5, metadata: { title: 'Doc' }, sources: [{ source: 'keyword', rank: 1, score: 0.5 }] }],
    });
    const { container } = render(<RagTestSearchCard collection={collection} tags={[]} onError={() => undefined} />);
    fireEvent.change(screen.getByPlaceholderText('Ask a question'), { target: { value: 'how?' } });
    fireEvent.click(screen.getByRole('button', { name: /Search/ }));

    expect(await screen.findByText('Passage')).toBeInTheDocument();
    const tags = container.querySelector('.rag-results__sources');
    expect(tags).toHaveTextContent('By exact word');
    expect(tags).not.toHaveTextContent('By meaning');
    expect(screen.getAllByText('Technical details')).toHaveLength(1);
  });
});
