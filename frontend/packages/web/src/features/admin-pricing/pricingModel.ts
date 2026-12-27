/**
 * Shapes and helpers of the Pricing screen: the single view of which price is in force for each model
 * (`GET /api/admin/pricing/overview`) and the override mutations (`/api/admin/pricing/overrides`).
 */

import { showsInReais } from '../../utils/reais';
import { DISPLAY_LOCALE, currencyMinorDigits, formatDisplayCurrency, formatNumber } from '../../utils/formatting';
import { readableActor } from '../../utils/labels';
import { msg, t } from '../../i18n';

export type PriceSource = 'override' | 'host-config' | 'provider' | 'catalog' | 'unknown';

export interface PriceTier {
  minimumPromptTokens: number;
  prices: Record<string, number>;
}

/** One price list of a model: its source, currency, every price keyed by price unit, and long-context tiers. */
export interface PriceView {
  source: PriceSource;
  currency: string;
  prices: Record<string, number>;
  tiers?: PriceTier[] | null;
}

export interface OverrideInfo {
  id: string;
  kind: string;
  note?: string | null;
  updatedAt: string;
  updatedBy: string;
  /** The display name of the person who set it, when the server could resolve it (the user belongs to the viewer's tenant). */
  updatedByName?: string | null;
  currency: string;
  /** The identity the override is stored under. It may differ from the row's own when the row is an alias or vendor-prefixed sibling the override also prices. */
  provider?: string;
  modelName?: string;
}

export interface PricingRow {
  key: string;
  provider: string;
  modelId: string;
  displayName: string;
  kind: string;
  currency: string;
  /** The price in force. */
  effective: PriceView;
  /** The price without an override (what an override replaces); null when no table prices the model. */
  table: PriceView | null;
  override: OverrideInfo | null;
  isVerified: boolean;
  unverifiedReason?: string | null;
  catalogEntry: boolean;
  asOf?: string | null;
  ageDays?: number | null;
  isStale: boolean;
  sourceUrl?: string | null;
  usedByAgents: string[];
  /** Generation calls of the last 90 days recorded with no price for this model (their cost is unknown); 0 or absent when none. */
  unpricedGenerationCalls?: number;
  /** The configuration key of a Host config price, when there is one. */
  configKey?: string | null;
}

export interface PricingOverview {
  overridesScope: string;
  catalog: {
    asOf: string;
    oldestAsOf: string;
    oldestAgeDays: number;
    staleAfterDays: number;
    isStale: boolean;
    disclaimer?: string;
  };
  units: string[];
  kinds: string[];
  /** The units each kind can be priced by (what its cost formula reads); the server is the source of truth. */
  unitsByKind?: Record<string, string[]>;
  items: PricingRow[];
}

export const UNIT = {
  input: 'per_1m_input_tokens',
  output: 'per_1m_output_tokens',
  cacheRead: 'per_1m_cache_read_tokens',
  cacheWrite: 'per_1m_cache_write_tokens',
  cacheWrite1h: 'per_1m_cache_write_1h_tokens',
} as const;

export interface UnitInfo {
  unit: string;
  label: string;
  group: 'tokens' | 'units';
}

/** Every price dimension of the catalog schema, in the order the dialog shows them. */
export const UNITS: readonly UnitInfo[] = [
  { unit: 'per_1m_input_tokens', label: msg('Input per 1M tokens'), group: 'tokens' },
  { unit: 'per_1m_output_tokens', label: msg('Output per 1M tokens'), group: 'tokens' },
  { unit: 'per_1m_cache_read_tokens', label: msg('Cached input per 1M tokens'), group: 'tokens' },
  { unit: 'per_1m_cache_write_tokens', label: msg('Cache write per 1M tokens (5 min)'), group: 'tokens' },
  { unit: 'per_1m_cache_write_1h_tokens', label: msg('Cache write per 1M tokens (1 hour)'), group: 'tokens' },
  { unit: 'per_1m_audio_input_tokens', label: msg('Audio input per 1M tokens'), group: 'tokens' },
  { unit: 'per_1m_audio_output_tokens', label: msg('Audio output per 1M tokens'), group: 'tokens' },
  { unit: 'per_1m_image_input_tokens', label: msg('Image input per 1M tokens'), group: 'tokens' },
  { unit: 'per_1m_image_output_tokens', label: msg('Image output per 1M tokens'), group: 'tokens' },
  { unit: 'per_image', label: msg('Per image'), group: 'units' },
  { unit: 'per_input_image', label: msg('Per input image'), group: 'units' },
  { unit: 'per_megapixel', label: msg('Per megapixel'), group: 'units' },
  { unit: 'per_input_megapixel', label: msg('Per input megapixel'), group: 'units' },
  { unit: 'per_1k_characters', label: msg('Per 1K characters'), group: 'units' },
  { unit: 'per_second', label: msg('Per second'), group: 'units' },
  { unit: 'per_minute', label: msg('Per minute'), group: 'units' },
  { unit: 'per_hour', label: msg('Per hour'), group: 'units' },
  { unit: 'per_request', label: msg('Per request'), group: 'units' },
];

const TOKEN_TIER_UNITS: readonly string[] = [UNIT.input, UNIT.output, UNIT.cacheRead, UNIT.cacheWrite, UNIT.cacheWrite1h];
export const TIER_UNITS = UNITS.filter((info) => TOKEN_TIER_UNITS.includes(info.unit));

const COLUMN_UNITS: ReadonlySet<string> = new Set([UNIT.input, UNIT.output, UNIT.cacheRead, UNIT.cacheWrite]);

export const MAX_TOKEN_PRICE = 10_000;
export const MAX_UNIT_PRICE = 100_000;
export const MAX_DECIMALS = 6;

export const SOURCE_LABELS: Readonly<Record<PriceSource, string>> = {
  override: msg('Override'),
  'host-config': msg('Server config'),
  provider: msg('Provider'),
  catalog: msg('Catalog'),
  unknown: msg('Unknown'),
};

export const SOURCE_HINTS: Readonly<Record<PriceSource, string>> = {
  override: msg('A price an administrator set on this screen. It replaces every table price.'),
  'host-config': msg('A price set in the server configuration. Read-only here; an override on this screen takes precedence.'),
  provider: msg('The provider\'s own price table (live or seeded data).'),
  catalog: msg('The public list price bundled with Lari.'),
  unknown: msg('No price anywhere: usage is recorded with an unknown cost and budgets cannot count it.'),
};

export const KIND_LABELS: Readonly<Record<string, string>> = {
  chat: msg('Chat'), embedding: msg('Embedding'), image: msg('Image'), speech: msg('Speech'), transcription: msg('Transcription'),
  video: msg('Video'), avatar: msg('Avatar'), music: msg('Music'), voice: msg('Voice'), other: msg('Other'),
};

export const kindLabel = (kind: string) => t(KIND_LABELS[kind] ?? kind);

/** The indefinite article that goes with a word: "an" before a vowel sound ("an image", "an audio"), "a" otherwise ("a text"). */
const capitalize = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);

export const articleFor = (word: string): 'a' | 'an' => (/^(?:[aeio]|u(?![ns]i|ni|ti))/i.test(word.trim()) ? 'an' : 'a');

/** A kind inside a sentence, with its article and lower-case: "an image", "a video". */
export const kindWithArticle = (kind: string): string => {
  const label = kindLabel(kind).toLowerCase();
  // A language without this article choice translates the pattern to "{label}" alone.
  return t('{article} {label}', { article: articleFor(label), label });
};

export const unitLabel = (unit: string) => {
  const label = UNITS.find((info) => info.unit === unit)?.label;
  return label ? t(label) : unit.replace(/_/g, ' ');
};

export const isTokenKind = (kind: string) => kind === 'chat' || kind === 'embedding';

const DURATION_UNITS = ['per_second', 'per_minute', 'per_hour'];

/**
 * How each kind is billed, mirroring the server (`PricingKindUnits`): the units of one billing basis (per image, per
 * 1K characters, per second/minute/hour or per token) and the additive units (per request, per input image or megapixel). A price list
 * holds the units of one basis at most; the basis the call has a quantity for is billed and the additive units are added.
 */
const KIND_BASES: Readonly<Record<string, readonly (readonly string[])[]>> = {
  chat: [[UNIT.input, UNIT.output, UNIT.cacheRead, UNIT.cacheWrite, UNIT.cacheWrite1h]],
  embedding: [[UNIT.input]],
  image: [['per_image'], ['per_megapixel'], ['per_1m_input_tokens', 'per_1m_image_input_tokens', 'per_1m_image_output_tokens', 'per_1m_output_tokens']],
  speech: [['per_1k_characters'], DURATION_UNITS, ['per_1m_input_tokens', 'per_1m_audio_output_tokens', 'per_1m_output_tokens']],
  transcription: [DURATION_UNITS, ['per_1m_audio_input_tokens', 'per_1m_input_tokens', 'per_1m_output_tokens']],
  video: [DURATION_UNITS],
  avatar: [DURATION_UNITS],
  music: [DURATION_UNITS],
  voice: [],
  other: [['per_image'], ['per_1k_characters'], DURATION_UNITS],
};

const KIND_ADDITIVE: Readonly<Record<string, readonly string[]>> = {
  image: ['per_input_image', 'per_input_megapixel', 'per_request'],
  speech: ['per_request'],
  transcription: ['per_request'],
  video: ['per_input_image', 'per_request'],
  avatar: ['per_request'],
  music: ['per_request'],
  voice: ['per_request'],
  other: ['per_input_image', 'per_request'],
};

type UnitsByKind = Readonly<Record<string, readonly string[]>> | null | undefined;

/** The units a kind can be priced by when the server did not say (a copy of the server rules). */
export const DEFAULT_UNITS_BY_KIND: Readonly<Record<string, readonly string[]>> = Object.fromEntries(
  Object.keys(KIND_BASES).map((kind) => [kind, [...KIND_BASES[kind].flat(), ...(KIND_ADDITIVE[kind] ?? [])]]),
);

/**
 * The units of a kind that can be priced: exactly those its cost formula reads, so a price entered here changes the cost.
 * `unitsByKind` (from the overview) wins over the built-in copy of the rules.
 */
export function unitsForKind(kind: string, unitsByKind?: UnitsByKind): readonly UnitInfo[] {
  const usable = new Set(unitsByKind?.[kind] ?? DEFAULT_UNITS_BY_KIND[kind] ?? UNITS.map((info) => info.unit));
  return UNITS.filter((info) => usable.has(info.unit));
}

/** The prices of a list that the kind cannot use (shown as not overridable, never copied into an override). */
export function unusableUnits(kind: string, prices: Record<string, number>, unitsByKind?: UnitsByKind): string[] {
  const usable = new Set(unitsForKind(kind, unitsByKind).map((info) => info.unit));
  return Object.keys(prices).filter((unit) => !usable.has(unit));
}

/**
 * The prices of a table list a kind can use: units the kind cannot read are dropped and, when the list has prices of
 * several billing bases (a catalog row with both per image and per token), only the first basis (the one the cost formula
 * bills first) is kept, so a draft started from the table price is valid as it stands.
 */
export function usablePrices(kind: string, prices: Record<string, number>, unitsByKind?: UnitsByKind): Record<string, number> {
  const usable = new Set(unitsForKind(kind, unitsByKind).map((info) => info.unit));
  const kept = Object.fromEntries(Object.entries(prices).filter(([unit]) => usable.has(unit)));
  if (isTokenKind(kind)) return kept;
  const firstBasis = (KIND_BASES[kind] ?? []).find((basis) => basis.some((unit) => kept[unit] !== undefined));
  const additive = KIND_ADDITIVE[kind] ?? [];
  return Object.fromEntries(Object.entries(kept).filter(([unit]) => additive.includes(unit) || (firstBasis?.includes(unit) ?? false)));
}

/** Why a media price list mixes two ways of billing the same quantity, or null. */
export function basisProblem(kind: string, prices: Record<string, number>): string | null {
  if (isTokenKind(kind)) return null;
  const used = (KIND_BASES[kind] ?? []).filter((basis) => basis.some((unit) => prices[unit] !== undefined));
  if (used.length > 1) {
    const groups = used.map((basis) => basis.filter((unit) => prices[unit] !== undefined).map(unitLabel).join(' / '));
    return capitalize(t('{kind} price uses one billing basis: keep either {groups}.', { kind: kindWithArticle(kind), groups: groups.join(` ${t('or')} `) }));
  }

  if (used.length === 1 && used[0] === DURATION_UNITS && DURATION_UNITS.filter((unit) => prices[unit] !== undefined).length > 1) {
    return t('Price the duration with one unit only (per second, per minute or per hour).');
  }

  return null;
}

export interface MediaPreview {
  /** What the preview prices, for example "1 image" or "10 s of video". */
  description: string;
  cost: number;
}

const DURATION_SECONDS: Readonly<Record<string, number>> = { per_second: 1, per_minute: 60, per_hour: 3600 };
const DURATION_PREVIEW: Readonly<Record<string, string>> = {
  speech: msg('1 minute of speech'),
  transcription: msg('1 minute of audio'),
  video: msg('10 s of video'),
  avatar: msg('10 s of avatar video'),
  music: msg('10 s of music'),
  other: msg('10 s of media'),
};
const PREVIEW_TOKENS = 1_000;

function firstPrice(prices: Record<string, number>, chain: readonly string[]): number | undefined {
  const unit = chain.find((candidate) => prices[candidate] !== undefined);
  return unit === undefined ? undefined : prices[unit];
}

/**
 * The cost of a typical call of a media kind under a price list, with the formula the server bills: 1 image, 1,000
 * characters, 1 minute of speech or audio, 10 s of video or avatar, a per-token model at 1,000 input and 1,000 output
 * tokens; a per-request price is added. Null when the list has no unit the kind can bill by (the cost would be unknown).
 */
export function mediaPreview(kind: string, prices: Record<string, number>): MediaPreview | null {
  if (isTokenKind(kind) || !(kind in KIND_BASES)) return null;
  let description: string | null = null;
  let cost = 0;
  for (const basis of KIND_BASES[kind]) {
    if (!basis.some((unit) => prices[unit] !== undefined)) continue;
    if (basis.includes('per_image')) {
      description = t('1 image');
      cost = prices.per_image;
    } else if (basis.includes('per_megapixel')) {
      description = t('1 megapixel of images');
      cost = prices.per_megapixel;
    } else if (basis.includes('per_1k_characters')) {
      description = t('1,000 characters');
      cost = prices.per_1k_characters;
    } else if (basis === DURATION_UNITS) {
      const unit = DURATION_UNITS.find((candidate) => prices[candidate] !== undefined)!;
      const seconds = kind === 'speech' || kind === 'transcription' ? 60 : 10;
      description = t(DURATION_PREVIEW[kind]);
      cost = (prices[unit] * seconds) / DURATION_SECONDS[unit];
    } else {
      const input = firstPrice(prices, kind === 'transcription' ? ['per_1m_audio_input_tokens', UNIT.input] : [UNIT.input, 'per_1m_image_input_tokens']);
      const output = firstPrice(
        prices,
        kind === 'image' ? ['per_1m_image_output_tokens', UNIT.output] : kind === 'speech' ? ['per_1m_audio_output_tokens', UNIT.output] : [UNIT.output],
      );
      if (input === undefined || output === undefined) continue;
      description = t('1,000 input + 1,000 output tokens');
      cost = ((input + output) * PREVIEW_TOKENS) / 1_000_000;
    }

    break;
  }

  if (prices.per_request !== undefined) {
    description = description === null ? t('1 request') : t('{description} + 1 request', { description });
    cost += prices.per_request;
  }

  return description === null ? null : { description, cost: Math.round(cost * 1e8) / 1e8 };
}

/** The prices without a column of their own (audio tokens, one-hour cache writes, per image, per second, ...). */
export function otherPrices(view: PriceView): [string, number][] {
  return Object.entries(view.prices).filter(([unit]) => !COLUMN_UNITS.has(unit));
}

/** Formats a price with the digits a small per-unit price needs (at least the currency's own, at most six). */
export function formatPrice(amount: number, currency: string | null | undefined, locale: string): string {
  const code = currency?.trim();
  const minor = currencyMinorDigits(code);
  const digits = { minimumFractionDigits: minor, maximumFractionDigits: Math.max(minor, 6) };
  try {
    return code ? formatDisplayCurrency(amount, code, digits) : new Intl.NumberFormat(locale, digits).format(amount);
  } catch {
    return `${code ?? ''} ${new Intl.NumberFormat(locale, digits).format(amount)}`.trim();
  }
}

/** A price as the table shows it: in reais when there is a rate for the dollar, else in its own currency. */
export function shownPrice(amount: number, currency: string | null | undefined, locale: string, usdToBrl: number | null): string {
  return showsInReais(currency, usdToBrl) ? formatPrice(amount * usdToBrl, 'BRL', locale) : formatPrice(amount, currency, locale);
}

/** The unit a price list is mainly billed by: the first unit of the kind's first billing basis that has a price. */
function primaryUnit(kind: string | undefined, prices: Record<string, number>): string | undefined {
  if (kind && KIND_BASES[kind]) {
    const basis = KIND_BASES[kind].find((candidate) => candidate.some((unit) => prices[unit] !== undefined));
    return basis?.find((unit) => prices[unit] !== undefined);
  }

  return UNIT.input in prices ? UNIT.input : Object.keys(prices)[0];
}

/** How far the override is from the table price, in percent (positive: dearer); null when there is nothing to compare. */
export function differencePercent(table: PriceView | null, effective: PriceView, unit?: string, kind?: string): number | null {
  if (!table) return null;
  const key = unit ?? primaryUnit(kind, effective.prices);
  // Two lists billed by different units (per image against per token, per second against per minute) are not comparable.
  if (!unit && key !== primaryUnit(kind, table.prices)) return null;
  if (key === undefined) return null;
  const before = table.prices[key];
  const after = effective.prices[key];
  if (before === undefined || after === undefined || before === 0) return null;
  return ((after - before) / before) * 100;
}

export function formatDifference(percent: number | null, locale: string): string {
  if (percent === null) return '—';
  const text = new Intl.NumberFormat(locale, { maximumFractionDigits: 1 }).format(Math.abs(percent));
  return `${percent > 0 ? '+' : percent < 0 ? '-' : ''}${text}%`;
}

/**
 * The cost of one call under a price list: input and output tokens at the rates in force for that prompt size (the
 * long-context tier whose threshold the prompt reaches replaces the base rates, like the cost calculator does).
 * Null when the list has no input price. Output is free when the list has no output price (an embedding).
 */
export function previewCost(view: Pick<PriceView, 'prices' | 'tiers'>, inputTokens: number, outputTokens: number): number | null {
  const tier = (view.tiers ?? [])
    .filter((candidate) => candidate.minimumPromptTokens <= inputTokens)
    .sort((left, right) => right.minimumPromptTokens - left.minimumPromptTokens)[0];
  const input = tier?.prices[UNIT.input] ?? view.prices[UNIT.input];
  if (input === undefined) return null;
  const output = tier?.prices[UNIT.output] ?? view.prices[UNIT.output] ?? 0;
  return (inputTokens / 1_000_000) * input + (outputTokens / 1_000_000) * output;
}

export interface PricingFilters {
  provider?: string;
  kind?: string;
  source?: PriceSource;
  verification?: 'verified' | 'unverified';
  freshness?: 'stale' | 'current';
  /** Only models an agent of your tenant uses. */
  usedByAgents?: boolean;
  /** Only models with no price anywhere (their cost is unknown). */
  noPrice?: boolean;
}

export function filterRows(rows: readonly PricingRow[], filters: PricingFilters): PricingRow[] {
  return rows.filter((row) => (!filters.provider || row.provider === filters.provider)
    && (!filters.kind || row.kind === filters.kind)
    && (!filters.source || row.effective.source === filters.source)
    && (!filters.verification || (filters.verification === 'verified') === row.isVerified)
    && (!filters.freshness || (filters.freshness === 'stale') === row.isStale)
    && (!filters.usedByAgents || row.usedByAgents.length > 0)
    && (!filters.noPrice || row.effective.source === 'unknown'));
}

export interface PricingSummary {
  models: number;
  overridden: number;
  unknown: number;
  usedWithoutPrice: number;
}

export function summarize(rows: readonly PricingRow[]): PricingSummary {
  return {
    models: rows.length,
    overridden: rows.filter((row) => row.effective.source === 'override').length,
    unknown: rows.filter((row) => row.effective.source === 'unknown').length,
    usedWithoutPrice: rows.filter((row) => row.effective.source === 'unknown' && row.usedByAgents.length > 0).length,
  };
}

export interface TierDraft {
  minimumPromptTokens: string;
  prices: Record<string, string>;
}

export interface OverrideDraft {
  provider: string;
  modelName: string;
  kind: string;
  currency: string;
  note: string;
  /** Price per unit as typed; an empty string means "not priced". */
  prices: Record<string, string>;
  tiers: TierDraft[];
}

function toStrings(prices: Record<string, number>): Record<string, string> {
  return Object.fromEntries(Object.entries(prices).map(([unit, price]) => [unit, String(price)]));
}

/**
 * A draft that starts from the price now in force (or the stored override when one exists). Prices the kind's cost
 * formula cannot read are left out (the dialog lists them as not overridable), so the draft is valid as it stands.
 */
export function draftFromRow(row: PricingRow, unitsByKind?: UnitsByKind): OverrideDraft {
  return {
    // Editing keeps the identity the override is stored under, never the identity of a sibling row that shows it.
    provider: row.override?.provider ?? row.provider,
    modelName: row.override?.modelName ?? row.modelId,
    kind: row.kind,
    currency: row.effective.currency || row.currency || 'USD',
    note: row.override?.note ?? '',
    prices: toStrings(usablePrices(row.kind, row.effective.prices, unitsByKind)),
    tiers: (row.effective.tiers ?? []).map((tier) => ({
      minimumPromptTokens: String(tier.minimumPromptTokens),
      prices: toStrings(tier.prices),
    })),
  };
}

export const emptyDraft = (): OverrideDraft => ({
  provider: '', modelName: '', kind: 'chat', currency: 'USD', note: '', prices: {}, tiers: [],
});

function exceedsDecimals(value: number): boolean {
  return Math.abs(Math.round(value * 10 ** MAX_DECIMALS) / 10 ** MAX_DECIMALS - value) > 1e-12;
}

function validatePrices(prices: Record<string, string>, tier: boolean): { parsed: Record<string, number>; problem: string | null } {
  const parsed: Record<string, number> = {};
  for (const [unit, raw] of Object.entries(prices)) {
    if (raw.trim() === '') continue;
    const value = Number(raw);
    const name = unitLabel(unit);
    if (!Number.isFinite(value)) return { parsed, problem: t('{name}: enter a number.', { name }) };
    if (value < 0) return { parsed, problem: tier ? t('{name}: tier price must not be negative.', { name }) : t('{name}: price must not be negative.', { name }) };
    const max = unit.startsWith('per_1m_') ? MAX_TOKEN_PRICE : MAX_UNIT_PRICE;
    if (value > max) return { parsed, problem: tier
      ? t('{name}: tier price must be at most {max}.', { name, max: formatNumber(max, DISPLAY_LOCALE) })
      : t('{name}: price must be at most {max}.', { name, max: formatNumber(max, DISPLAY_LOCALE) }) };
    if (exceedsDecimals(value)) return { parsed, problem: t('{name}: at most {count} decimals.', { name, count: MAX_DECIMALS }) };
    parsed[unit] = value;
  }
  return { parsed, problem: null };
}

export interface BuiltRequest {
  body: {
    provider: string;
    modelName: string;
    kind: string;
    currency: string;
    note: string;
    prices: Record<string, number>;
    tiers?: { minimumPromptTokens: number; prices: Record<string, number> }[];
  } | null;
  /** The first problem to fix, or null when the draft can be saved. */
  problem: string | null;
}

/** Validates a draft the way the server does and builds the request body. */
export function buildRequest(draft: OverrideDraft, unitsByKind?: UnitsByKind): BuiltRequest {
  const fail = (problem: string): BuiltRequest => ({ body: null, problem });
  if (!draft.provider.trim()) return fail(t('Provider is required.'));
  if (!draft.modelName.trim()) return fail(t('Model id is required.'));
  if (!/^[A-Za-z]{3}$/.test(draft.currency.trim())) return fail(t('Currency must be a three-letter code such as USD.'));
  if (!draft.note.trim()) return fail(t('Explain why the price is overridden (note).'));
  if (draft.note.trim().length > 500) return fail(t('The note must be at most 500 characters.'));

  const entered = Object.entries(draft.prices).filter(([, raw]) => raw.trim() !== '').map(([unit]) => unit);
  const unusable = unusableUnits(draft.kind, Object.fromEntries(entered.map((unit) => [unit, 0])), unitsByKind);
  if (unusable.length > 0) return fail(t('{kind} models cannot be priced by "{unit}": their cost does not use it.', { kind: kindLabel(draft.kind), unit: unitLabel(unusable[0]) }));
  const { parsed, problem } = validatePrices(draft.prices, false);
  if (problem) return fail(problem);
  if (Object.keys(parsed).length === 0) return fail(t('Enter at least one price.'));
  const basis = basisProblem(draft.kind, parsed);
  if (basis) return fail(basis);
  if (isTokenKind(draft.kind) && parsed[UNIT.input] === undefined) return fail(t('Input price per 1M tokens is required.'));
  if (draft.kind === 'chat' && parsed[UNIT.output] === undefined) return fail(t('Output price per 1M tokens is required.'));

  const tiers: { minimumPromptTokens: number; prices: Record<string, number> }[] = [];
  if (draft.kind === 'chat') {
    let previous = 0;
    for (const tier of draft.tiers) {
      const threshold = Number(tier.minimumPromptTokens);
      if (!Number.isInteger(threshold) || threshold <= previous) return fail(t('Tier thresholds must be whole numbers in increasing order.'));
      previous = threshold;
      const checked = validatePrices(tier.prices, true);
      if (checked.problem) return fail(checked.problem);
      if (checked.parsed[UNIT.input] === undefined || checked.parsed[UNIT.output] === undefined) {
        return fail(t('Each long-context tier needs an input and an output price.'));
      }
      tiers.push({ minimumPromptTokens: threshold, prices: checked.parsed });
    }
  }

  return {
    problem: null,
    body: {
      provider: draft.provider.trim(),
      modelName: draft.modelName.trim(),
      kind: draft.kind,
      currency: draft.currency.trim().toUpperCase(),
      note: draft.note.trim(),
      prices: parsed,
      ...(tiers.length > 0 ? { tiers } : {}),
    },
  };
}

/** The draft as a price list, for the before/after preview; units left empty or invalid are left out. */
export function draftAsView(draft: OverrideDraft): Pick<PriceView, 'prices' | 'tiers'> {
  const prices: Record<string, number> = {};
  for (const [unit, raw] of Object.entries(draft.prices)) {
    if (raw.trim() !== '' && Number.isFinite(Number(raw))) prices[unit] = Number(raw);
  }
  const tiers = draft.kind === 'chat'
    ? draft.tiers.flatMap((tier) => {
      const threshold = Number(tier.minimumPromptTokens);
      const tierPrices: Record<string, number> = {};
      for (const [unit, raw] of Object.entries(tier.prices)) {
        if (raw.trim() !== '' && Number.isFinite(Number(raw))) tierPrices[unit] = Number(raw);
      }
      return Number.isFinite(threshold) && threshold > 0 ? [{ minimumPromptTokens: threshold, prices: tierPrices }] : [];
    })
    : [];
  return { prices, tiers };
}

/**
 * Who set an override, for a person to read: the resolved display name, else the stored value unless it is a raw user id
 * (a GUID or a long hex id), which is replaced by "an administrator" because overrides are host-wide and the person may belong to another tenant.
 */
export function overrideAuthor(override: Pick<OverrideInfo, 'updatedBy' | 'updatedByName'>): string {
  const name = override.updatedByName?.trim();
  if (name) return name;
  return readableActor(override.updatedBy) || t('an administrator');
}
