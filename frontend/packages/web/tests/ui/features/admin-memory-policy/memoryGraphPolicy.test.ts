import { describe, expect, it } from 'vitest';
import {
  EMPTY_GRAPH_DRAFT,
  describeTarget,
  findProvider,
  modelOptions,
  normalizeProviderName,
  toGraphDraft,
  toGraphRequest,
} from '../../../../dist/features/admin-memory-policy/memoryGraphPolicy.js';

const providers = [
  { name: 'Anthropic', models: [{ id: 'claude-small', name: 'Claude Small', supportedParameters: [] }, { id: 'claude-x', name: 'claude-x', supportedParameters: [] }] },
  { name: 'Google Gemini', models: [] },
];

describe('memoryGraphPolicy', () => {
  it('turns an absent policy into a draft that follows the host in every field', () => {
    expect(toGraphDraft(null)).toEqual(EMPTY_GRAPH_DRAFT);
    expect(toGraphDraft(undefined)).toEqual(EMPTY_GRAPH_DRAFT);
    expect(EMPTY_GRAPH_DRAFT.enabled).toBe('inherit');
  });

  it('round trips a stored policy through the draft and the request', () => {
    const stored = {
      enabled: 'off' as const, provider: 'anthropic', model: 'claude-small', verificationProvider: 'google', verificationModel: 'g',
      verificationMode: 'All' as const, minConfidence: 0.8,
    };

    expect(toGraphRequest(toGraphDraft(stored))).toEqual(stored);
  });

  it('sends an empty field as null so it follows the host default again', () => {
    expect(toGraphRequest(EMPTY_GRAPH_DRAFT)).toEqual({
      enabled: 'inherit', provider: null, model: null, verificationProvider: null, verificationModel: null, verificationMode: null, minConfidence: null,
    });
    expect(toGraphRequest({ ...EMPTY_GRAPH_DRAFT, provider: '  ', minConfidence: ' ' }).provider).toBeNull();
    expect(toGraphRequest({ ...EMPTY_GRAPH_DRAFT, minConfidence: 'abc' }).minConfidence).toBeNull();
  });

  it('never sends a model without its provider', () => {
    const request = toGraphRequest({ ...EMPTY_GRAPH_DRAFT, model: 'claude-small', verificationModel: 'x' });

    expect(request.model).toBeNull();
    expect(request.verificationModel).toBeNull();
  });

  it('keeps a confidence of zero', () => {
    expect(toGraphRequest({ ...EMPTY_GRAPH_DRAFT, minConfidence: '0' }).minConfidence).toBe(0);
  });

  it('treats the same provider written two ways as one provider', () => {
    expect(normalizeProviderName('google-gemini')).toBe(normalizeProviderName('Google Gemini'));
    expect(findProvider(providers, 'google-gemini')?.name).toBe('Google Gemini');
    expect(findProvider(providers, 'ANTHROPIC')?.name).toBe('Anthropic');
    expect(findProvider(providers, 'openai')).toBeUndefined();
    expect(findProvider(providers, '')).toBeUndefined();
  });

  it('labels a model by its name when it has one, like the agent editor', () => {
    expect(modelOptions(providers[0])).toEqual([
      { value: 'claude-small', label: 'Claude Small (claude-small)' },
      { value: 'claude-x', label: 'claude-x' },
    ]);
    expect(modelOptions(undefined)).toEqual([]);
  });

  it('describes what serves a pass and where the choice comes from', () => {
    expect(describeTarget({ provider: 'anthropic', model: 'claude-small', source: 'policy' })).toBe('anthropic · claude-small (memory policy)');
    expect(describeTarget({ provider: 'openai', model: null, source: 'host' })).toBe('openai (server setting)');
    expect(describeTarget({ provider: null, model: null, source: 'tenant-default' })).toBe('the provider default (default provider of the organization)');
    expect(describeTarget(null)).toBe('not known');
  });
});
