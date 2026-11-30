import React from 'react';
import { act, renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../dist/app/AuthContext.js';
import { useRagDocumentPreview } from '../../../dist/hooks/useRagDocumentPreview.js';
import type { ChunkingOptions, RagDocumentPreview } from '../../../dist/types/index.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, status: ok ? 200 : 400, headers: new Headers(), json: async () => body } as Response;
}

const options: ChunkingOptions = {
  strategy: 'MarkdownAware',
  maxTokensPerChunk: 500,
  overlapTokens: 0,
  semanticBreakpointPercentile: 0.85,
};

const preview: RagDocumentPreview = {
  previewId: 'preview-1',
  tenantId: 'default',
  fileName: 'refund.md',
  contentType: 'text/markdown',
  fileSizeBytes: 10,
  extractedCharacterCount: 100,
  estimatedTokenCount: 25,
  contentTruncated: false,
  chunkCount: 1,
  chunks: [{ index: 0, content: 'Refund policy content.', tokenCount: 10, sectionPath: null, isTruncated: false }],
  suggestions: {
    suggestedTitle: 'Refund Policy',
    suggestedKeywords: ['refund'],
    suggestedDescription: null,
    descriptionSource: 'none',
    llmAvailable: false,
  },
  warnings: [],
  expiresAt: '2026-01-01T00:15:00Z',
};

function wrapper({ children }: { children: React.ReactNode }) {
  return <AuthProvider>{children}</AuthProvider>;
}

describe('useRagDocumentPreview', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('starts empty', () => {
    const { result } = renderHook(() => useRagDocumentPreview(), { wrapper });
    expect(result.current.status).toBe('empty');
    expect(result.current.preview).toBeNull();
  });

  it('transitions to ready with the preview payload on success', async () => {
    global.fetch = vi.fn(async () => jsonResponse(preview)) as unknown as typeof fetch;
    const { result } = renderHook(() => useRagDocumentPreview(), { wrapper });
    const file = new File(['content'], 'refund.md', { type: 'text/markdown' });

    await act(async () => {
      await result.current.requestPreview('col-1', file, options);
    });

    await waitFor(() => expect(result.current.status).toBe('ready'));
    expect(result.current.preview?.previewId).toBe('preview-1');
  });

  it('transitions to error with a readable message on failure', async () => {
    global.fetch = vi.fn(async () =>
      jsonResponse({ message: 'The document has no extractable content.' }, false)
    ) as unknown as typeof fetch;
    const { result } = renderHook(() => useRagDocumentPreview(), { wrapper });
    const file = new File([''], 'empty.txt', { type: 'text/plain' });

    await act(async () => {
      await result.current.requestPreview('col-1', file, options);
    });

    await waitFor(() => expect(result.current.status).toBe('error'));
    expect(result.current.error).toContain('no extractable content');
  });

  it('invalidate resets back to empty', async () => {
    global.fetch = vi.fn(async () => jsonResponse(preview)) as unknown as typeof fetch;
    const { result } = renderHook(() => useRagDocumentPreview(), { wrapper });
    const file = new File(['content'], 'refund.md', { type: 'text/markdown' });

    await act(async () => {
      await result.current.requestPreview('col-1', file, options);
    });
    await waitFor(() => expect(result.current.status).toBe('ready'));

    act(() => result.current.invalidate());

    expect(result.current.status).toBe('empty');
    expect(result.current.preview).toBeNull();
  });

  it('markStale moves a ready preview to stale without clearing it', async () => {
    global.fetch = vi.fn(async () => jsonResponse(preview)) as unknown as typeof fetch;
    const { result } = renderHook(() => useRagDocumentPreview(), { wrapper });
    const file = new File(['content'], 'refund.md', { type: 'text/markdown' });

    await act(async () => {
      await result.current.requestPreview('col-1', file, options);
    });
    await waitFor(() => expect(result.current.status).toBe('ready'));

    act(() => result.current.markStale());

    expect(result.current.status).toBe('stale');
  });

  it('drops a stale response once a newer request has been issued', async () => {
    let resolveFirst!: (value: Response) => void;
    const firstResponse = new Promise<Response>((resolve) => { resolveFirst = resolve; });
    let callCount = 0;
    global.fetch = vi.fn(async () => {
      callCount += 1;
      return callCount === 1 ? firstResponse : jsonResponse({ ...preview, previewId: 'preview-2' });
    }) as unknown as typeof fetch;

    const { result } = renderHook(() => useRagDocumentPreview(), { wrapper });
    const file1 = new File(['a'], 'a.md', { type: 'text/markdown' });
    const file2 = new File(['b'], 'b.md', { type: 'text/markdown' });

    let firstCall: Promise<void>;
    act(() => {
      firstCall = result.current.requestPreview('col-1', file1, options);
    });

    await act(async () => {
      await result.current.requestPreview('col-1', file2, options);
    });
    await waitFor(() => expect(result.current.status).toBe('ready'));
    expect(result.current.preview?.previewId).toBe('preview-2');

    await act(async () => {
      resolveFirst(jsonResponse({ ...preview, previewId: 'preview-1' }));
      await firstCall;
    });

    expect(result.current.preview?.previewId).toBe('preview-2');
  });
});
