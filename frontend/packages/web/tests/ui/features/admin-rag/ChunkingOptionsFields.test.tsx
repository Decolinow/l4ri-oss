import React from 'react';
import { describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { ChunkingOptionsFields } from '../../../../dist/features/admin-rag/ChunkingOptionsFields.js';
import { defaultChunkingOptions } from '../../../../dist/types/index.js';

describe('ChunkingOptionsFields layout', () => {
  test('the strategy has its own row; the chunk size and the overlap sit side by side', () => {
    render(<ChunkingOptionsFields value={defaultChunkingOptions} onChange={() => undefined} />);

    const field = (label: string) => screen.getByText(label).closest('.lari-form-field') as HTMLElement;
    expect(field('Chunking strategy')).toHaveClass('lari-form-field--span-2');
    expect(field('Max tokens per chunk')).not.toHaveClass('lari-form-field--span-2');
    expect(field('Overlap tokens')).not.toHaveClass('lari-form-field--span-2');
  });
});
