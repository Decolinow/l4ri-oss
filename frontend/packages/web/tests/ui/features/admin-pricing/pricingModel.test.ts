import { describe, expect, it } from 'vitest';
import {
  articleFor,
  buildRequest,
  differencePercent,
  draftFromRow,
  emptyDraft,
  filterRows,
  kindWithArticle,
  mediaPreview,
  previewCost,
  summarize,
  unitsForKind,
  unusableUnits,
  usablePrices,
  type PricingRow,
} from '../../../../dist/features/admin-pricing/pricingModel.js';

function row(overrides: Partial<PricingRow> = {}): PricingRow {
  return {
    key: 'a/m', provider: 'a', modelId: 'm', displayName: 'M', kind: 'chat', currency: 'USD',
    effective: { source: 'catalog', currency: 'USD', prices: { per_1m_input_tokens: 4, per_1m_output_tokens: 20 } },
    table: { source: 'catalog', currency: 'USD', prices: { per_1m_input_tokens: 4, per_1m_output_tokens: 20 } },
    override: null, isVerified: true, catalogEntry: true, isStale: false, usedByAgents: [],
    ...overrides,
  };
}

describe('pricing model helpers', () => {
  it('computes the difference between the table price and the override', () => {
    const table = { source: 'catalog' as const, currency: 'USD', prices: { per_1m_input_tokens: 4 } };
    expect(differencePercent(table, { ...table, source: 'override', prices: { per_1m_input_tokens: 5 } })).toBe(25);
    expect(differencePercent(table, { ...table, source: 'override', prices: { per_1m_input_tokens: 3 } })).toBe(-25);
    expect(differencePercent(null, table)).toBeNull();
    expect(differencePercent({ ...table, prices: { per_1m_input_tokens: 0 } }, table)).toBeNull();
  });

  it('compares the primary billing unit of the kind, and omits the percentage when the units differ', () => {
    const image = { source: 'catalog' as const, currency: 'USD', prices: { per_image: 0.04 } };
    expect(differencePercent(image, { ...image, source: 'override', prices: { per_image: 0.05 } }, undefined, 'image')).toBeCloseTo(25);
    // An override billed per request against a table billed per image is not comparable.
    expect(differencePercent(image, { ...image, source: 'override', prices: { per_request: 0.05 } }, undefined, 'image')).toBeNull();
    // Per second against per minute is not comparable either.
    const perSecond = { source: 'catalog' as const, currency: 'USD', prices: { per_second: 0.1 } };
    expect(differencePercent(perSecond, { ...perSecond, source: 'override', prices: { per_minute: 6 } }, undefined, 'video')).toBeNull();
    expect(differencePercent(perSecond, { ...perSecond, source: 'override', prices: { per_second: 0.2 } }, undefined, 'video')).toBeCloseTo(100);
  });

  it('starts an edit from the identity the override is stored under', () => {
    const row = {
      key: 'a/b-2026', provider: 'anthropic', modelId: 'b-2026', displayName: 'b-2026', kind: 'chat', currency: 'USD',
      effective: { source: 'override' as const, currency: 'USD', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 2 } }, table: null,
      override: { id: 'ov', kind: 'chat', updatedAt: '2026-01-01', updatedBy: 'ana', currency: 'USD', provider: 'anthropic', modelName: 'b' },
      isVerified: true, catalogEntry: false, isStale: false, usedByAgents: [],
    };
    const draft = draftFromRow(row);
    expect(draft.provider).toBe('anthropic');
    expect(draft.modelName).toBe('b');
    expect(draftFromRow({ ...row, override: { ...row.override, provider: undefined, modelName: undefined } }).modelName).toBe('b-2026');
  });

  it('previews the cost of a call, applying the long-context tier the prompt reaches', () => {
    const view = {
      prices: { per_1m_input_tokens: 4, per_1m_output_tokens: 20 },
      tiers: [{ minimumPromptTokens: 200_000, prices: { per_1m_input_tokens: 8, per_1m_output_tokens: 40 } }],
    };
    expect(previewCost(view, 10_000, 2_000)).toBeCloseTo(0.08);
    expect(previewCost(view, 300_000, 1_000_000)).toBeCloseTo(42.4);
    expect(previewCost({ prices: {} }, 10_000, 2_000)).toBeNull();
    expect(previewCost({ prices: { per_1m_input_tokens: 1 } }, 10_000, 2_000)).toBeCloseTo(0.01);
  });

  it('filters to the models used by agents that have no price', () => {
    const rows = [
      row(),
      row({ key: 'a/u', modelId: 'u', usedByAgents: ['Support'], effective: { source: 'unknown', currency: 'USD', prices: {} }, table: null }),
      row({ key: 'a/x', modelId: 'x', effective: { source: 'unknown', currency: 'USD', prices: {} }, table: null }),
    ];
    expect(filterRows(rows, { usedByAgents: true, noPrice: true }).map((item) => item.modelId)).toEqual(['u']);
    expect(filterRows(rows, { noPrice: true })).toHaveLength(2);
    expect(summarize(rows)).toMatchObject({ models: 3, unknown: 2, usedWithoutPrice: 1 });
  });

  it('starts a draft from the price in force and validates it like the server', () => {
    const draft = draftFromRow(row());
    expect(draft.prices.per_1m_input_tokens).toBe('4');
    expect(buildRequest(draft).problem).toMatch(/note/i);

    const ready = { ...draft, note: 'negotiated' };
    expect(buildRequest(ready).body).toMatchObject({ provider: 'a', modelName: 'm', kind: 'chat', prices: { per_1m_input_tokens: 4, per_1m_output_tokens: 20 } });
    expect(buildRequest({ ...ready, prices: { ...ready.prices, per_1m_input_tokens: '-1' } }).problem).toMatch(/negative/);
    expect(buildRequest({ ...ready, prices: { ...ready.prices, per_1m_input_tokens: '1000000' } }).problem).toMatch(/at most/);
    expect(buildRequest({ ...ready, prices: { ...ready.prices, per_1m_input_tokens: '0.0000001' } }).problem).toMatch(/decimals/);
    expect(buildRequest({ ...ready, prices: { per_1m_input_tokens: '1' } }).problem).toMatch(/Output/);
    expect(buildRequest({ ...ready, currency: 'DOLLARS' }).problem).toMatch(/Currency/);
  });

  it('offers a kind only the units its cost formula reads, and the server list wins', () => {
    const units = (kind: string, byKind?: Record<string, string[]>) => unitsForKind(kind, byKind).map((info) => info.unit);
    expect(units('image')).toEqual(['per_1m_input_tokens', 'per_1m_output_tokens', 'per_1m_image_input_tokens', 'per_1m_image_output_tokens', 'per_image', 'per_input_image', 'per_megapixel', 'per_input_megapixel', 'per_request']);
    expect(units('video')).toEqual(['per_input_image', 'per_second', 'per_minute', 'per_hour', 'per_request']);
    expect(units('embedding')).toEqual(['per_1m_input_tokens']);
    expect(units('chat')).not.toContain('per_1m_audio_input_tokens');
    expect(units('image', { image: ['per_image'] })).toEqual(['per_image']);
    expect(unusableUnits('image', { per_image: 1, per_megapixel: 2, per_1m_cache_read_tokens: 3 })).toEqual(['per_1m_cache_read_tokens']);
    expect(unusableUnits('image', { per_second: 1 })).toEqual(['per_second']);
  });

  it('starts a media draft from the table price with usable units and one billing basis', () => {
    expect(usablePrices('image', { per_1m_input_tokens: 0.3, per_1m_output_tokens: 2.5, per_image: 0.039, per_1m_cache_read_tokens: 1 }))
      .toEqual({ per_image: 0.039 });
    const mixed = row({ kind: 'image', effective: { source: 'catalog', currency: 'USD', prices: { per_image: 0.04, per_megapixel: 2 } } });
    expect(draftFromRow(mixed).prices).toEqual({ per_image: '0.04' });
  });

  it('fails visibly on a unit the kind cannot use or on two ways of billing one quantity', () => {
    const media = { ...emptyDraft(), provider: 'fal', modelName: 'flux', kind: 'image', note: 'why' };
    expect(buildRequest({ ...media, prices: { per_image: '0.1', per_megapixel: '0.2' } }).problem).toMatch(/one billing basis/);
    expect(buildRequest({ ...media, prices: { per_megapixel: '0.2' } }).body?.prices).toEqual({ per_megapixel: 0.2 });
    expect(buildRequest({ ...media, prices: { per_second: '0.2' } }).problem).toMatch(/cannot be priced by "per second"/i);
    expect(buildRequest({ ...media, prices: { per_image: '0.1', per_1m_input_tokens: '1' } }).problem).toMatch(/one billing basis/);
    expect(buildRequest({ ...media, kind: 'video', prices: { per_second: '1', per_minute: '60' } }).problem).toMatch(/one unit only/);
    expect(buildRequest({ ...media, kind: 'video', prices: { per_second: '1', per_request: '0.1' } }).body?.prices).toEqual({ per_second: 1, per_request: 0.1 });
    expect(buildRequest({ ...media, kind: 'embedding', prices: { per_1m_input_tokens: '0.02', per_1m_output_tokens: '1' } }).problem).toMatch(/cannot be priced by "output per 1m tokens"/i);
  });

  it('previews the cost of a typical call of each media kind with the billing formula', () => {
    expect(mediaPreview('image', { per_image: 0.04 })).toEqual({ description: '1 image', cost: 0.04 });
    expect(mediaPreview('image', { per_megapixel: 0.025 })).toEqual({ description: '1 megapixel of images', cost: 0.025 });
    expect(mediaPreview('speech', { per_1k_characters: 0.3 })).toEqual({ description: '1,000 characters', cost: 0.3 });
    expect(mediaPreview('transcription', { per_minute: 0.006 })).toEqual({ description: '1 minute of audio', cost: 0.006 });
    expect(mediaPreview('video', { per_second: 0.5 })).toEqual({ description: '10 s of video', cost: 5 });
    expect(mediaPreview('avatar', { per_minute: 3 })).toEqual({ description: '10 s of avatar video', cost: 0.5 });
    expect(mediaPreview('image', { per_1m_input_tokens: 1, per_1m_image_output_tokens: 30 })).toEqual({ description: '1,000 input + 1,000 output tokens', cost: 0.031 });
    expect(mediaPreview('video', { per_second: 0.5, per_request: 0.1 })).toEqual({ description: '10 s of video + 1 request', cost: 5.1 });
    expect(mediaPreview('video', {})).toBeNull();
    expect(mediaPreview('chat', { per_1m_input_tokens: 1 })).toBeNull();
  });

  it('requires the right prices per kind and rejects unordered tiers', () => {
    const media = { ...emptyDraft(), provider: 'fal', modelName: 'flux', kind: 'image', note: 'why' };
    expect(buildRequest(media).problem).toMatch(/at least one/);
    expect(buildRequest({ ...media, prices: { per_image: '0.05' } }).body?.prices).toEqual({ per_image: 0.05 });

    const embedding = { ...media, kind: 'embedding', prices: { per_1m_input_tokens: '0.02' } };
    expect(buildRequest(embedding).body?.prices).toEqual({ per_1m_input_tokens: 0.02 });

    const chat = { ...media, kind: 'chat', prices: { per_1m_input_tokens: '1', per_1m_output_tokens: '2' } };
    const tier = (min: string) => ({ minimumPromptTokens: min, prices: { per_1m_input_tokens: '2', per_1m_output_tokens: '4' } });
    expect(buildRequest({ ...chat, tiers: [tier('200000')] }).body?.tiers).toHaveLength(1);
    expect(buildRequest({ ...chat, tiers: [tier('200000'), tier('100000')] }).problem).toMatch(/increasing/);
    expect(buildRequest({ ...chat, tiers: [{ minimumPromptTokens: '1000', prices: { per_1m_input_tokens: '2' } }] }).problem).toMatch(/tier/i);
  });
});

describe('article agreement for a kind inside a sentence', () => {
  it('says "an" before a vowel sound and "a" before a consonant', () => {
    expect(kindWithArticle('image')).toBe('an image');
    expect(kindWithArticle('audio')).toBe('an audio');
    expect(kindWithArticle('embedding')).toBe('an embedding');
    expect(kindWithArticle('avatar')).toBe('an avatar');
    expect(kindWithArticle('text')).toBe('a text');
    expect(kindWithArticle('video')).toBe('a video');
    expect(kindWithArticle('chat')).toBe('a chat');
    expect(kindWithArticle('speech')).toBe('a speech');
    expect(articleFor('unit')).toBe('a');
  });

  it('builds the one-billing-basis problem with the right article', () => {
    const media = { ...emptyDraft(), provider: 'fal', modelName: 'flux', kind: 'image', note: 'why' };
    expect(buildRequest({ ...media, prices: { per_image: '0.1', per_megapixel: '0.2' } }).problem).toMatch(/^An image price uses one billing basis/);
  });
});
