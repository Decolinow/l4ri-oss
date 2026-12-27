import type {
  MemoryRankingLimits,
  MemoryRankingStrategyKind,
  MemoryTierKind,
  MemoryTierWeights,
} from '../../types';
import { msg, t } from '../../i18n';

/**
 * The retrieval settings of a memory policy (strategy, candidate counts, floor, tier weights, rerank, auto-inject), shared by the tenant
 * and agent ranking screen and by the template editor so both offer the same knobs and refuse the same values with the same message
 * as the server (MemoryConfigValidation).
 */

export type TierKey = 'fulltext' | 'vector' | 'graph';

export const TIER_KEYS: TierKey[] = ['fulltext', 'vector', 'graph'];

export const TIER_LABELS: Record<TierKey, string> = {
  fulltext: msg('Full text'),
  vector: msg('Vector'),
  graph: msg('Graph'),
};

/** The limits the server enforces; the ranking GET reports them in `limits`, these are the values it ships with. */
export const DEFAULT_LIMITS: Required<MemoryRankingLimits> = {
  maxTopKPerBackend: 50,
  maxFinalTopK: 20,
  maxRerankCandidates: 50,
  maxAutoInjectTokenBudget: 4000,
  minRrfK: 1,
  maxRrfK: 1000,
};

export const DEFAULT_RRF_K = 60;
export const DEFAULT_RERANK_CANDIDATES = 20;
export const DEFAULT_AUTO_INJECT_BUDGET = 1000;
/** The weight of each tier of the weighted fusion when the policy sets none. */
export const WEIGHTED_DEFAULTS: Record<TierKey, number> = { vector: 0.6, fulltext: 0.3, graph: 0.1 };
/** The weight of each tier of the reciprocal rank fusion when the policy sets none. */
export const RRF_DEFAULTS: Record<TierKey, number> = { vector: 1, fulltext: 1, graph: 1 };

export const resolveLimits = (limits?: MemoryRankingLimits | null): Required<MemoryRankingLimits> => ({
  maxTopKPerBackend: limits?.maxTopKPerBackend ?? DEFAULT_LIMITS.maxTopKPerBackend,
  maxFinalTopK: limits?.maxFinalTopK ?? DEFAULT_LIMITS.maxFinalTopK,
  maxRerankCandidates: limits?.maxRerankCandidates ?? DEFAULT_LIMITS.maxRerankCandidates,
  maxAutoInjectTokenBudget: limits?.maxAutoInjectTokenBudget ?? DEFAULT_LIMITS.maxAutoInjectTokenBudget,
  minRrfK: limits?.minRrfK ?? DEFAULT_LIMITS.minRrfK,
  maxRrfK: limits?.maxRrfK ?? DEFAULT_LIMITS.maxRrfK,
});

export interface StrategyInfo {
  value: MemoryRankingStrategyKind;
  /** The label in the strategy list. */
  label: string;
  requiresVector: boolean;
  requiresGraph: boolean;
  /** True when the strategy combines the tiers with the tier weights. */
  usesTierWeights: boolean;
  usesRrfK: boolean;
  /** True when the strategy applies the recency half-life and the importance weight. */
  usesRecencyImportance: boolean;
  help: string;
}

export const STRATEGIES: StrategyInfo[] = [
  {
    value: 'ScoreMerge',
    label: msg('Score merge (default)'),
    requiresVector: false,
    requiresGraph: false,
    usesTierWeights: false,
    usesRrfK: false,
    usesRecencyImportance: false,
    help: msg('Keeps the best raw score of each memory across the tiers. Ignores the tier weights and the recency half-life; the importance weight puts important memories first. The scores of two tiers are on different scales, so prefer reciprocal rank fusion or weighted fusion when two tiers are active.'),
  },
  {
    value: 'RecencyImportance',
    label: msg('Recency + importance'),
    requiresVector: false,
    requiresGraph: false,
    usesTierWeights: false,
    usesRrfK: false,
    usesRecencyImportance: true,
    help: msg('Score merge, then boosts recent and important memories using the recency half-life and the importance weight below. Ignores the tier weights.'),
  },
  {
    value: 'WeightedFusion',
    label: msg('Weighted fusion'),
    requiresVector: true,
    requiresGraph: false,
    usesTierWeights: true,
    usesRrfK: false,
    usesRecencyImportance: false,
    help: msg('The weighted average of the score of a memory in every tier searched (0 in a tier that did not find it), with the tier weights (defaults: vector 0.6, full text 0.3, graph 0.1). A tier with weight 0 is left out.'),
  },
  {
    value: 'ReciprocalRankFusion',
    label: msg('Reciprocal rank fusion'),
    requiresVector: true,
    requiresGraph: false,
    usesTierWeights: true,
    usesRrfK: true,
    usesRecencyImportance: false,
    help: msg('Combines the rank of a memory in each tier, not its score: the sum over the tiers of weight / (k + rank). Uses the tier weights (default 1 each) and the RRF k below. A tier with weight 0 is left out.'),
  },
  {
    value: 'GraphBoosted',
    label: msg('Graph-boosted'),
    requiresVector: false,
    // It runs on the memory graph recall of the host, not on a graph storage module, so it is always on offer.
    requiresGraph: false,
    usesTierWeights: false,
    usesRrfK: false,
    usesRecencyImportance: false,
    help: msg('Score merge, plus a boost for the memories linked to the entities of the query through the memory graph recall. Needs the graph recall to be on in the server; when it is off the search degrades to score merge (logged, counted and shown in the audit). It adds no model call: only the graph lookup.'),
  },
];

export const strategyInfo = (kind: MemoryRankingStrategyKind): StrategyInfo =>
  STRATEGIES.find((strategy) => strategy.value === kind) ?? STRATEGIES[0];

/** The form state of the retrieval settings: text for the numbers, so a half-typed value is kept as typed. */
export interface RetrievalDraft {
  strategy: MemoryRankingStrategyKind;
  topKPerBackend: string;
  finalTopK: string;
  minScore: string;
  recencyHalfLifeHours: string;
  importanceWeight: string;
  tierWeights: Record<TierKey, string>;
  rrfK: string;
  enableRerank: boolean;
  rerankModelId: string;
  rerankCandidates: string;
  autoInjectIntoContext: boolean;
  autoInjectTokenBudget: string;
  autoInjectUsePreviousMessage: boolean;
}

/** The retrieval fields as the API carries them, in a policy and in a template. */
export interface RetrievalFields {
  strategy?: MemoryRankingStrategyKind;
  topKPerBackend?: number;
  finalTopK?: number;
  minScore?: number | null;
  recencyHalfLifeHours?: number;
  importanceWeight?: number;
  tierWeights?: MemoryTierWeights | null;
  rrfK?: number | null;
  enableCrossEncoderRerank?: boolean;
  rerankModelId?: string | null;
  rerankCandidates?: number | null;
  autoInjectIntoContext?: boolean;
  autoInjectTokenBudget?: number | null;
  autoInjectUsePreviousMessage?: boolean | null;
}

const text = (value: number | null | undefined): string => (value === null || value === undefined ? '' : String(value));

export const toRetrievalDraft = (source: RetrievalFields | null | undefined): RetrievalDraft => ({
  strategy: source?.strategy ?? 'ScoreMerge',
  topKPerBackend: source?.topKPerBackend !== undefined ? String(source.topKPerBackend) : '20',
  finalTopK: source?.finalTopK !== undefined ? String(source.finalTopK) : '5',
  minScore: text(source?.minScore),
  recencyHalfLifeHours: source?.recencyHalfLifeHours !== undefined ? String(source.recencyHalfLifeHours) : '0',
  importanceWeight: source?.importanceWeight !== undefined ? String(source.importanceWeight) : '0.1',
  tierWeights: {
    fulltext: text(source?.tierWeights?.fulltext),
    vector: text(source?.tierWeights?.vector),
    graph: text(source?.tierWeights?.graph),
  },
  rrfK: text(source?.rrfK),
  enableRerank: source?.enableCrossEncoderRerank ?? false,
  rerankModelId: source?.rerankModelId ?? '',
  rerankCandidates: text(source?.rerankCandidates),
  autoInjectIntoContext: source?.autoInjectIntoContext ?? false,
  autoInjectTokenBudget: text(source?.autoInjectTokenBudget),
  autoInjectUsePreviousMessage: source?.autoInjectUsePreviousMessage ?? true,
});

const isBlank = (value: string) => value.trim() === '';
const toNumber = (value: string) => (isBlank(value) ? NaN : Number(value));

/**
 * The request fields of a draft. The policy route replaces the whole policy, so every field is always sent: the ones left empty
 * go as null (or are omitted for the weights) and the server fills in the default.
 */
export function toRetrievalRequest(draft: RetrievalDraft): Required<Pick<RetrievalFields,
  'strategy' | 'topKPerBackend' | 'finalTopK' | 'minScore' | 'recencyHalfLifeHours' | 'importanceWeight' | 'tierWeights' | 'rrfK'
  | 'enableCrossEncoderRerank' | 'rerankModelId' | 'rerankCandidates' | 'autoInjectIntoContext' | 'autoInjectTokenBudget'
  | 'autoInjectUsePreviousMessage'>> {
  const tierWeights: MemoryTierWeights = {};
  for (const key of TIER_KEYS) {
    if (!isBlank(draft.tierWeights[key])) tierWeights[key] = Number(draft.tierWeights[key]);
  }
  return {
    strategy: draft.strategy,
    topKPerBackend: Number(draft.topKPerBackend),
    finalTopK: Number(draft.finalTopK),
    minScore: isBlank(draft.minScore) ? null : Number(draft.minScore),
    recencyHalfLifeHours: isBlank(draft.recencyHalfLifeHours) ? 0 : Number(draft.recencyHalfLifeHours),
    importanceWeight: isBlank(draft.importanceWeight) ? 0 : Number(draft.importanceWeight),
    tierWeights: Object.keys(tierWeights).length > 0 ? tierWeights : null,
    rrfK: isBlank(draft.rrfK) ? null : Number(draft.rrfK),
    enableCrossEncoderRerank: draft.enableRerank,
    rerankModelId: draft.rerankModelId.trim() ? draft.rerankModelId.trim() : null,
    rerankCandidates: isBlank(draft.rerankCandidates) ? null : Number(draft.rerankCandidates),
    autoInjectIntoContext: draft.autoInjectIntoContext,
    autoInjectTokenBudget: isBlank(draft.autoInjectTokenBudget) ? null : Number(draft.autoInjectTokenBudget),
    autoInjectUsePreviousMessage: draft.autoInjectUsePreviousMessage,
  };
}

export type RetrievalErrors = Partial<Record<
  'topKPerBackend' | 'finalTopK' | 'minScore' | 'recencyHalfLifeHours' | 'importanceWeight' | 'tierWeights' | 'rrfK'
  | 'rerankModelId' | 'rerankCandidates' | 'autoInjectTokenBudget' | 'activeTiers',
  string
>>;

const isInteger = (value: number) => Number.isInteger(value);

/**
 * Checks a draft with the rules, and the words, of the server (MemoryConfigValidation): a value refused here is refused there with the
 * same message, so the screen never lets through what the API would reject. Returns the message of each invalid field.
 */
export function validateRetrieval(
  draft: RetrievalDraft,
  options: {
    limits?: MemoryRankingLimits | null;
    /** The tiers the policy searches (a template lists them; a tenant or agent policy follows the enabled modules). */
    activeTiers?: MemoryTierKind[] | TierKey[];
    /** True for a template, which must list at least one tier. */
    requireTiers?: boolean;
    /** The names of the registered chat clients when the server reports them; null skips the check. */
    registeredClients?: string[] | null;
  } = {},
): RetrievalErrors {
  const limits = resolveLimits(options.limits);
  const errors: RetrievalErrors = {};

  if (options.requireTiers && (!options.activeTiers || options.activeTiers.length === 0)) {
    errors.activeTiers = t('ActiveTiers must list at least one tier.');
  }

  const topK = toNumber(draft.topKPerBackend);
  if (!isInteger(topK) || topK < 1 || topK > limits.maxTopKPerBackend) {
    errors.topKPerBackend = t('TopKPerBackend must be between 1 and {max}.', { max: limits.maxTopKPerBackend });
  }
  const finalTopK = toNumber(draft.finalTopK);
  if (!isInteger(finalTopK) || finalTopK < 1 || finalTopK > limits.maxFinalTopK) {
    errors.finalTopK = t('FinalTopK must be between 1 and {max}.', { max: limits.maxFinalTopK });
  }
  if (!isBlank(draft.minScore)) {
    const minScore = Number(draft.minScore);
    if (!Number.isFinite(minScore) || minScore < 0 || minScore > 1) errors.minScore = t('MinScore must be between 0 and 1 when provided.');
  }
  if (!isBlank(draft.recencyHalfLifeHours)) {
    const halfLife = Number(draft.recencyHalfLifeHours);
    if (!Number.isFinite(halfLife) || halfLife < 0) errors.recencyHalfLifeHours = t('RecencyHalfLifeHours must not be negative.');
  }
  if (!isBlank(draft.importanceWeight)) {
    const weight = Number(draft.importanceWeight);
    if (!Number.isFinite(weight) || weight < 0 || weight > 1) errors.importanceWeight = t('ImportanceWeight must be between 0 and 1.');
  }
  // Checked whatever the switch says: a stored value the form hides would still be refused by the server.
  if (!isBlank(draft.autoInjectTokenBudget)) {
    const budget = Number(draft.autoInjectTokenBudget);
    if (!isInteger(budget) || budget < 1 || budget > limits.maxAutoInjectTokenBudget) {
      errors.autoInjectTokenBudget = t('AutoInjectTokenBudget must be between 1 and {max} tokens when provided.', { max: limits.maxAutoInjectTokenBudget });
    }
  }
  if (!isBlank(draft.rrfK)) {
    const rrfK = Number(draft.rrfK);
    if (!isInteger(rrfK) || rrfK < limits.minRrfK || rrfK > limits.maxRrfK) {
      errors.rrfK = t('RrfK must be between {min} and {max}.', { min: limits.minRrfK, max: limits.maxRrfK });
    }
  }
  if (!isBlank(draft.rerankCandidates)) {
    const candidates = Number(draft.rerankCandidates);
    if (!isInteger(candidates) || candidates < 1 || candidates > limits.maxRerankCandidates) {
      errors.rerankCandidates = t('RerankCandidates must be between 1 and {max}.', { max: limits.maxRerankCandidates });
    }
  }

  for (const key of TIER_KEYS) {
    const raw = draft.tierWeights[key];
    if (isBlank(raw)) continue;
    const weight = Number(raw);
    if (!Number.isFinite(weight) || weight < 0 || weight > 1) {
      errors.tierWeights = t("The TierWeights value of '{key}' must be between 0 and 1.", { key });
      break;
    }
  }
  // The server checks this only for a template (which lists its tiers); a tenant or agent policy is not held to it.
  if (!errors.tierWeights && options.requireTiers && options.activeTiers && options.activeTiers.length > 0) {
    const given = TIER_KEYS.filter((key) => !isBlank(draft.tierWeights[key]));
    if (given.length > 0) {
      const active = options.activeTiers.map(tierKeyOf);
      // A tier without a weight takes its default, which is positive.
      const anyPositive = active.some((key) => isBlank(draft.tierWeights[key]) || Number(draft.tierWeights[key]) > 0);
      if (!anyPositive) errors.tierWeights = t('TierWeights must give at least one active tier a weight above 0.');
    }
  }

  if (draft.rerankModelId.trim() && options.registeredClients) {
    const wanted = draft.rerankModelId.trim();
    if (!options.registeredClients.some((name) => name.toLowerCase() === wanted.toLowerCase())) {
      const known = options.registeredClients.length === 0 ? t('none') : options.registeredClients.join(', ');
      errors.rerankModelId = t("RerankModelId '{name}' is not a registered chat client. Registered clients: {clients}.", { name: wanted, clients: known });
    }
  }

  return errors;
}

export const tierKeyOf = (tier: MemoryTierKind | TierKey): TierKey => {
  const lower = String(tier).toLowerCase();
  if (lower === 'vector') return 'vector';
  if (lower === 'graph') return 'graph';
  return 'fulltext';
};

/** The tier a weight error is about: the one named in the message, else the first. */
export const tierWeightErrorKey = (message: string | undefined): TierKey => {
  const named = /'(fulltext|vector|graph)'/.exec(message ?? '')?.[1];
  return (named as TierKey | undefined) ?? 'fulltext';
};

export const hasErrors = (errors: RetrievalErrors) => Object.keys(errors).length > 0;

/** A short description of the value in effect for a knob and where it comes from. */
export function describeEffective(value: number | string, source: 'policy' | 'default'): string {
  return source === 'policy' ? t('In effect: {value} (set in this policy)', { value }) : t('In effect: {value} (default)', { value });
}
