import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, it, expect, vi } from 'vitest';
import { HybridSearchConfigFields, minScoreHint } from '../../../../dist/features/admin-rag/HybridSearchConfigFields.js';
import { defaultHybridSearchConfig } from '../../../../dist/types/index.js';

describe('HybridSearchConfigFields fusion strategy', () => {
  it('keeps reciprocal rank fusion as the default and offers graph + vector as an opt-in choice', async () => {
    expect(defaultHybridSearchConfig.fusionType).toBe('ReciprocalRankFusion');
    const onChange = vi.fn();
    render(<HybridSearchConfigFields value={defaultHybridSearchConfig} onChange={onChange} />);

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Fusion strategy' }));
    fireEvent.click(await screen.findByText('Graph + vector'));

    expect(onChange).toHaveBeenCalledWith({ fusionType: 'GraphVector' });
  });

  it('shows only the vector and graph weights for graph + vector', () => {
    render(
      <HybridSearchConfigFields
        value={{ ...defaultHybridSearchConfig, fusionType: 'GraphVector' }}
        onChange={vi.fn()}
      />,
    );

    expect(screen.getByText('Vector weight')).toBeTruthy();
    expect(screen.getByText('Graph weight')).toBeTruthy();
    expect(screen.queryByText('Keyword weight')).toBeNull();
    expect(screen.queryByText('RRF k')).toBeNull();
  });

  it('offers an optional relevance floor that is empty by default and reports null when cleared', () => {
    const onChange = vi.fn();
    const { rerender } = render(<HybridSearchConfigFields value={defaultHybridSearchConfig} onChange={onChange} />);

    const floor = screen.getByLabelText('Minimum score') as HTMLInputElement;
    expect(floor.value).toBe('');
    expect(floor.placeholder).toBe('No floor');
    expect(screen.getByText(/Optional; leave empty for no floor\./)).toBeTruthy();

    fireEvent.change(floor, { target: { value: '0.45' } });
    expect(onChange).toHaveBeenLastCalledWith({ minScore: 0.45 });

    rerender(<HybridSearchConfigFields value={{ ...defaultHybridSearchConfig, minScore: 0.45 }} onChange={onChange} />);
    expect((screen.getByLabelText('Minimum score') as HTMLInputElement).value).toBe('0.45');
    fireEvent.change(screen.getByLabelText('Minimum score'), { target: { value: '' } });
    expect(onChange).toHaveBeenLastCalledWith({ minScore: null });
  });

  it('describes the score scale of the ranking in use', () => {
    const base = defaultHybridSearchConfig;
    expect(minScoreHint(base)).toMatch(/Vector only: scores run from 0 to 1/);
    expect(minScoreHint({ ...base, keywordEnabled: true })).toMatch(/Reciprocal rank fusion.*at most about 0\.016 per source/);
    expect(minScoreHint({ ...base, keywordEnabled: true, rrfK: 19 })).toMatch(/about 0\.050 per source/);
    expect(minScoreHint({ ...base, keywordEnabled: true, fusionType: 'WeightedLinear' })).toMatch(/sum of the weights/);
    expect(minScoreHint({ ...base, graphEnabled: true, fusionType: 'GraphVector' })).toMatch(/about 1\.1/);
    expect(minScoreHint({ ...base, rerankerEnabled: true, rerankerKind: 'Heuristic' })).toMatch(/reranker's own score/);
  });

  it('explains the rerank model id as a registered chat client name', () => {
    render(
      <HybridSearchConfigFields
        value={{ ...defaultHybridSearchConfig, rerankerEnabled: true, rerankerKind: 'ChatModel' }}
        onChange={vi.fn()}
      />,
    );

    expect(screen.getByPlaceholderText('Chat client name, e.g. openai')).toBeTruthy();
    expect(screen.getByText(/registered chat client that reranks/)).toBeTruthy();
  });
});
