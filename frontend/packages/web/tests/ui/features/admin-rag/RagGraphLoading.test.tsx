import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { RagGraphLoading, RAG_GRAPH_SLOW_NOTICE_MS } from '../../../../dist/features/admin-rag/RagGraphLoading.js';

describe('RagGraphLoading', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('shows placeholders shaped like the finished view, not only a text', () => {
    const { container } = render(<RagGraphLoading />);

    expect(screen.getByTestId('rag-graph-loading')).toBeInTheDocument();
    expect(screen.getByText('Documents')).toBeInTheDocument();
    expect(container.querySelectorAll('.lari-skeleton')).toHaveLength(2);
    expect(container.querySelectorAll('.lari-skeleton__row').length).toBeGreaterThanOrEqual(10);
    expect(screen.getByText('Loading collection…')).toBeInTheDocument();
    expect(screen.queryByText(/Still loading/)).toBeNull();
  });

  it('says the wait is expected once it has lasted a few seconds', () => {
    render(<RagGraphLoading />);

    act(() => { vi.advanceTimersByTime(RAG_GRAPH_SLOW_NOTICE_MS + 50); });

    expect(screen.getByText(/Still loading\. The first load of a collection/)).toBeInTheDocument();
  });
});
