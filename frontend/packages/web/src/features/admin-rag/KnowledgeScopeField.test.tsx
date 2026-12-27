import { render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { KnowledgeScopeField } from './KnowledgeScopeField';

const host = vi.hoisted(() => ({ source: undefined as unknown }));
const apiFetch = vi.hoisted(() => vi.fn());

vi.mock('../../app/AuthContext', () => ({ useAuth: () => ({ apiFetch }) }));
vi.mock('../../app/frontend/frontendHostContext', () => ({
  useFrontendHost: () => ({ context: {}, registry: { getKnowledgeScopeSource: () => host.source } }),
}));

describe('KnowledgeScopeField', () => {
  beforeEach(() => { host.source = undefined; });

  it('draws nothing when no module offers scopes', () => {
    const { container } = render(<KnowledgeScopeField value="" onChange={() => undefined} />);
    expect(container).toBeEmptyDOMElement();
  });

  it('shows the name of the chosen scope', async () => {
    host.source = { label: 'Brand', sharedLabel: 'All brands', load: async () => [{ value: 'b1', label: 'Aurora' }] };
    render(<KnowledgeScopeField value="b1" onChange={() => undefined} />);
    await waitFor(() => expect(screen.getByText('Aurora')).toBeInTheDocument());
  });
});
