import { useCallback, useEffect, useRef, useState } from 'react';
import { useApiRequest } from './useApiRequest';
import {
  ChunkingOptions,
  RagDescriptionSource,
  RagDescriptionSuggestionResponse,
  RagDocumentPreview,
} from '../types';
import { t } from '../i18n';

export type RagDocumentPreviewStatus =
  | 'empty'
  | 'parsing'
  | 'ready'
  | 'stale'
  | 'error';

export type RagDescriptionStatus = 'idle' | 'generating' | 'ready' | 'error';

export interface RagDescriptionMeta {
  confidence: number;
  evidence: string[];
  model: string;
}

/**
 * Owns the preview request lifecycle for the RAG upload editor:
 * request
 * cancellation on file/option changes, and dropping a response that arrives
 * after a newer request has superseded it, so a slow first preview can never
 * overwrite the form with stale chunks/suggestions. Also owns the separate
 * "Generate description with LLM" action — its own status never
 * blocks indexing, and a failure never invalidates the rest of the preview.
 */
export function useRagDocumentPreview() {
  const requestJson = useApiRequest();
  const [preview, setPreview] = useState<RagDocumentPreview | null>(null);
  const [status, setStatus] = useState<RagDocumentPreviewStatus>('empty');
  const [error, setError] = useState<string | null>(null);
  const [descriptionStatus, setDescriptionStatus] = useState<RagDescriptionStatus>('idle');
  const [descriptionError, setDescriptionError] = useState<string | null>(null);
  const [descriptionMeta, setDescriptionMeta] = useState<RagDescriptionMeta | null>(null);
  const abortControllerRef = useRef<AbortController | null>(null);
  const requestTokenRef = useRef(0);

  useEffect(() => () => abortControllerRef.current?.abort(), []);

  const requestPreview = useCallback(async (
    collectionId: string,
    file: File,
    options: ChunkingOptions,
    policyId?: string
  ) => {
    abortControllerRef.current?.abort();
    const controller = new AbortController();
    abortControllerRef.current = controller;
    const token = ++requestTokenRef.current;

    setStatus('parsing');
    setError(null);
    setDescriptionStatus('idle');
    setDescriptionError(null);
    setDescriptionMeta(null);

    try {
      const body = new FormData();
      body.append('file', file);
      if (policyId) {
        body.append('policyId', policyId);
      }
      body.append('strategy', options.strategy);
      body.append('maxTokensPerChunk', String(options.maxTokensPerChunk));
      body.append('overlapTokens', String(options.overlapTokens));
      body.append(
        'semanticBreakpointPercentile',
        String(options.semanticBreakpointPercentile)
      );
      const data = await requestJson(
        `/api/admin/rag/collections/${collectionId}/documents/preview`,
        { method: 'POST', body, signal: controller.signal }
      ) as RagDocumentPreview;

      if (requestTokenRef.current !== token) {
        // A newer request/invalidation already took over; discard this reply.
        return;
      }
      setPreview(data);
      setStatus('ready');
    } catch (requestError) {
      if (controller.signal.aborted || requestTokenRef.current !== token) {
        return;
      }
      setStatus('error');
      setError(
        requestError instanceof Error
          ? requestError.message
          : t('Failed to preview the document.')
      );
    }
  }, [requestJson]);

  const invalidate = useCallback(() => {
    abortControllerRef.current?.abort();
    requestTokenRef.current += 1;
    setPreview(null);
    setStatus('empty');
    setError(null);
    setDescriptionStatus('idle');
    setDescriptionError(null);
    setDescriptionMeta(null);
  }, []);

  const markStale = useCallback(() => {
    abortControllerRef.current?.abort();
    requestTokenRef.current += 1;
    setStatus((current) => (current === 'ready' ? 'stale' : current));
  }, []);

  const generateDescription = useCallback(async (
    maxCharacters?: number,
    language?: string
  ) => {
    const previewId = preview?.previewId;
    if (!previewId) return;

    setDescriptionStatus('generating');
    setDescriptionError(null);

    try {
      const data = await requestJson(
        `/api/admin/rag/previews/${previewId}/description`,
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ maxCharacters, language }),
        }
      ) as RagDescriptionSuggestionResponse;

      setPreview((current) => (current && current.previewId === data.previewId
        ? {
            ...current,
            suggestions: {
              ...current.suggestions,
              suggestedDescription: data.description,
              descriptionSource: data.source as RagDescriptionSource,
            },
          }
        : current));
      setDescriptionMeta({
        confidence: data.confidence,
        evidence: data.evidence,
        model: data.model,
      });
      setDescriptionStatus('ready');
    } catch (requestError) {
      setDescriptionStatus('error');
      setDescriptionError(
        requestError instanceof Error
          ? requestError.message
          : t('Failed to generate a description.')
      );
    }
  }, [preview?.previewId, requestJson]);

  const discardDescription = useCallback(() => {
    setDescriptionStatus('idle');
    setDescriptionError(null);
    setDescriptionMeta(null);
    setPreview((current) => (current
      ? {
          ...current,
          suggestions: {
            ...current.suggestions,
            suggestedDescription: null,
            descriptionSource: 'none',
          },
        }
      : current));
  }, []);

  return {
    preview,
    status,
    error,
    requestPreview,
    invalidate,
    markStale,
    descriptionStatus,
    descriptionError,
    descriptionMeta,
    generateDescription,
    discardDescription,
  };
}
