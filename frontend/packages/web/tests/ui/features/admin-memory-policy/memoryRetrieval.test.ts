import { describe, expect, it } from 'vitest';
import {
  STRATEGIES,
  strategyInfo,
  toRetrievalDraft,
  toRetrievalRequest,
  validateRetrieval,
} from '../../../../dist/features/admin-memory-policy/memoryRetrieval.js';

const stored = {
  strategy: 'ReciprocalRankFusion' as const,
  topKPerBackend: 30,
  finalTopK: 8,
  minScore: 0.25,
  recencyHalfLifeHours: 48,
  importanceWeight: 0.4,
  tierWeights: { vector: 0.7, fulltext: 0.2 },
  rrfK: 80,
  enableCrossEncoderRerank: true,
  rerankModelId: 'anthropic',
  rerankCandidates: 25,
  autoInjectIntoContext: true,
  autoInjectTokenBudget: 1500,
  autoInjectUsePreviousMessage: false,
};

describe('memory retrieval settings', () => {
  it('carries every stored field through the draft to the request, so a full-replace save wipes nothing', () => {
    const request = toRetrievalRequest(toRetrievalDraft(stored));
    expect(request).toEqual({ ...stored, tierWeights: { fulltext: 0.2, vector: 0.7 } });
  });

  it('sends null for the settings left empty, so the server fills in the default', () => {
    const request = toRetrievalRequest(toRetrievalDraft({ strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5 }));
    expect(request).toMatchObject({
      minScore: null, rrfK: null, rerankCandidates: null, rerankModelId: null, tierWeights: null,
      autoInjectTokenBudget: null, autoInjectUsePreviousMessage: true, enableCrossEncoderRerank: false,
    });
  });

  it('enables tier weights and the RRF k only for the strategies that use them', () => {
    const byKind = Object.fromEntries(STRATEGIES.map((strategy) => [strategy.value, strategy]));
    expect(byKind.ScoreMerge.usesTierWeights).toBe(false);
    expect(byKind.RecencyImportance.usesTierWeights).toBe(false);
    expect(byKind.GraphBoosted.usesTierWeights).toBe(false);
    expect(byKind.WeightedFusion.usesTierWeights).toBe(true);
    expect(byKind.ReciprocalRankFusion.usesTierWeights).toBe(true);
    expect(byKind.ReciprocalRankFusion.usesRrfK).toBe(true);
    expect(byKind.WeightedFusion.usesRrfK).toBe(false);
    expect(byKind.RecencyImportance.usesRecencyImportance).toBe(true);
    expect(strategyInfo('GraphBoosted').help).toMatch(/degrades to score merge/);
    expect(strategyInfo('GraphBoosted').help).toMatch(/no model call/i);
  });

  it('refuses the same values, with the same words, as the server', () => {
    const bad = toRetrievalDraft({ ...stored, topKPerBackend: 51, finalTopK: 21, minScore: 1.5, importanceWeight: 2, rrfK: 0, rerankCandidates: 51, autoInjectTokenBudget: 4001 });
    expect(validateRetrieval(bad)).toEqual({
      topKPerBackend: 'TopKPerBackend must be between 1 and 50.',
      finalTopK: 'FinalTopK must be between 1 and 20.',
      minScore: 'MinScore must be between 0 and 1 when provided.',
      importanceWeight: 'ImportanceWeight must be between 0 and 1.',
      rrfK: 'RrfK must be between 1 and 1000.',
      rerankCandidates: 'RerankCandidates must be between 1 and 50.',
      autoInjectTokenBudget: 'AutoInjectTokenBudget must be between 1 and 4000 tokens when provided.',
    });
    expect(validateRetrieval(toRetrievalDraft({ ...stored, recencyHalfLifeHours: -1 })).recencyHalfLifeHours).toBe('RecencyHalfLifeHours must not be negative.');
  });

  it('uses the limits the server reports', () => {
    const draft = toRetrievalDraft({ ...stored, finalTopK: 30 });
    expect(validateRetrieval(draft).finalTopK).toBe('FinalTopK must be between 1 and 20.');
    expect(validateRetrieval(draft, { limits: { maxFinalTopK: 40 } }).finalTopK).toBeUndefined();
  });

  it('checks the tier weights: range, and one positive weight among the active tiers', () => {
    const out = toRetrievalDraft({ ...stored, tierWeights: { vector: 1.2 } });
    expect(validateRetrieval(out).tierWeights).toBe("The TierWeights value of 'vector' must be between 0 and 1.");
    const zeroes = toRetrievalDraft({ ...stored, tierWeights: { vector: 0, fulltext: 0 } });
    expect(validateRetrieval(zeroes, { activeTiers: ['fulltext', 'vector'], requireTiers: true }).tierWeights).toBe('TierWeights must give at least one active tier a weight above 0.');
    // A tier without a weight takes its default, which is positive.
    expect(validateRetrieval(zeroes, { activeTiers: ['fulltext', 'vector', 'graph'], requireTiers: true }).tierWeights).toBeUndefined();
    // The server holds only a template to it: a tenant or agent policy is not refused for it.
    expect(validateRetrieval(zeroes, { activeTiers: ['fulltext', 'vector'] }).tierWeights).toBeUndefined();
  });

  it('names the registered chat clients when the rerank model is not one of them', () => {
    const draft = toRetrievalDraft({ ...stored, rerankModelId: 'nope' });
    expect(validateRetrieval(draft, { registeredClients: ['anthropic', 'openai'] }).rerankModelId)
      .toBe("RerankModelId 'nope' is not a registered chat client. Registered clients: anthropic, openai.");
    expect(validateRetrieval(draft, { registeredClients: null }).rerankModelId).toBeUndefined();
    expect(validateRetrieval(toRetrievalDraft({ ...stored, rerankModelId: 'ANTHROPIC' }), { registeredClients: ['anthropic'] }).rerankModelId).toBeUndefined();
  });

  it('validates a stored budget or rerank model even when its switch is off, so a hidden value cannot make the save fail', () => {
    const hidden = toRetrievalDraft({ ...stored, autoInjectIntoContext: false, autoInjectTokenBudget: 5000, enableCrossEncoderRerank: false, rerankModelId: 'nope' });
    const errors = validateRetrieval(hidden, { registeredClients: ['anthropic'] });
    expect(errors.autoInjectTokenBudget).toBe('AutoInjectTokenBudget must be between 1 and 4000 tokens when provided.');
    expect(errors.rerankModelId).toMatch(/is not a registered chat client/);
  });

  it('requires a tier for a template', () => {
    expect(validateRetrieval(toRetrievalDraft(stored), { activeTiers: [], requireTiers: true }).activeTiers).toBe('ActiveTiers must list at least one tier.');
    expect(validateRetrieval(toRetrievalDraft(stored), { activeTiers: ['FullText'], requireTiers: true }).activeTiers).toBeUndefined();
  });
});
