import { render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { KnowledgeScopeField } from '../../../../src/features/admin-rag/KnowledgeScopeField';

const host = vi.hoisted(() => ({ source: undefined as unknown }));
const apiFetch = vi.hoisted(() => vi.fn());

vi.mock('../../../../src/app/AuthContext', () => ({ useAuth: () => ({ apiFetch }) }));
vi.mock('../../../../src/app/frontend/frontendHostContext', () => ({
  useFrontendHost: () => ({ context: {}, registry: { getKnowledgeScopeSource: () => host.source } }),
}));

describe('KnowledgeScopeField help', () => {
  it('says what the chosen scope does to a collection, and keeps the plain help elsewhere', async () => {
    host.source = {
      label: 'Brand', sharedLabel: 'All brands', hint: 'Plain help',
      collectionHint: (value: string, label: string) => (value ? `Only ${label}` : 'Every brand'),
      load: async () => [{ value: 'b1', label: 'Aurora' }],
    };
    const { rerender } = render(<KnowledgeScopeField forCollection value="" onChange={() => undefined} />);
    expect(screen.getByText('Every brand')).toBeInTheDocument();
    rerender(<KnowledgeScopeField forCollection value="b1" onChange={() => undefined} />);
    expect(await screen.findByText('Only Aurora')).toBeInTheDocument();
    rerender(<KnowledgeScopeField value="b1" onChange={() => undefined} />);
    expect(screen.getByText('Plain help')).toBeInTheDocument();
  });
});
