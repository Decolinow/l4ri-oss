import type { AdminAgent, AdminAgentOutcome } from '../../types';
import { msg, t } from '../../i18n';

/** The opt-in limits and abilities of an agent, as the editor holds them. */
export interface AdvancedDraft {
  /** Null sends no task budget. */
  taskBudgetTokens: number | null;
  allowCodeExecution: boolean;
  allowSelfDelegation: boolean;
  selfDelegationModels: string[];
  allowDelegationContinuation: boolean;
  allowProblemReports: boolean;
  allowPlans: boolean;
  /** Empty follows the server's setting. */
  toolExposureMode: '' | 'Deferred' | 'PermittedOnly';
  reviewEnabled: boolean;
  /** One criterion per line, "Name: what to check". */
  reviewCriteria: string;
  reviewMaxAttempts: number;
  reviewPassScore: number;
  reviewMaxCostUsd: number | null;
}

export const MIN_TASK_BUDGET_TOKENS = 20_000;
export const MAX_REVIEW_CRITERIA = 10;

export const emptyAdvanced: AdvancedDraft = {
  taskBudgetTokens: null,
  allowCodeExecution: false,
  allowSelfDelegation: false,
  selfDelegationModels: [],
  allowDelegationContinuation: false,
  allowProblemReports: false,
  allowPlans: false,
  toolExposureMode: '',
  reviewEnabled: false,
  reviewCriteria: '',
  reviewMaxAttempts: 3,
  reviewPassScore: 8,
  reviewMaxCostUsd: null,
};

export function advancedDraftFromAgent(agent: AdminAgent): AdvancedDraft {
  const outcome = agent.outcome;
  return {
    taskBudgetTokens: agent.taskBudgetTokens ?? null,
    allowCodeExecution: agent.allowCodeExecution ?? false,
    allowSelfDelegation: agent.allowSelfDelegation ?? false,
    selfDelegationModels: agent.selfDelegationModels ?? [],
    allowDelegationContinuation: agent.allowDelegationContinuation ?? false,
    allowProblemReports: agent.allowProblemReports ?? false,
    allowPlans: agent.allowPlans ?? false,
    toolExposureMode: (agent.toolExposureMode ?? '') as AdvancedDraft['toolExposureMode'],
    reviewEnabled: Boolean(outcome),
    reviewCriteria: (outcome?.criteria ?? [])
      .map((criterion) => (criterion.description ? `${criterion.name}: ${criterion.description}` : criterion.name))
      .join('\n'),
    reviewMaxAttempts: outcome?.maxAttempts ?? emptyAdvanced.reviewMaxAttempts,
    reviewPassScore: outcome?.passScore ?? emptyAdvanced.reviewPassScore,
    reviewMaxCostUsd: outcome?.maxCostUsd ?? null,
  };
}

export function parseCriteria(text: string): AdminAgentOutcome['criteria'] {
  return text.split('\n').map((line) => line.trim()).filter(Boolean).map((line) => {
    const colon = line.indexOf(':');
    return colon < 0
      ? { name: line, description: '' }
      : { name: line.slice(0, colon).trim(), description: line.slice(colon + 1).trim() };
  });
}

const PROBLEMS = {
  budget: msg('The task budget must be at least {min} tokens.'),
  criteria: msg('The quality review needs 1 to {max} criteria, one per line, each with a name.'),
};

/** Why these settings cannot be saved, or null. */
export function validateAdvanced(draft: AdvancedDraft): string | null {
  if (draft.taskBudgetTokens !== null && draft.taskBudgetTokens < MIN_TASK_BUDGET_TOKENS) {
    return t(PROBLEMS.budget, { min: MIN_TASK_BUDGET_TOKENS });
  }
  if (draft.reviewEnabled) {
    const criteria = parseCriteria(draft.reviewCriteria);
    if (criteria.length < 1 || criteria.length > MAX_REVIEW_CRITERIA || criteria.some((criterion) => !criterion.name)) {
      return t(PROBLEMS.criteria, { max: MAX_REVIEW_CRITERIA });
    }
  }
  return null;
}

const same = (left: unknown, right: unknown) => JSON.stringify(left) === JSON.stringify(right);

/**
 * The members of the save request for these settings: only what changed, so the server keeps the rest. A CLI agent has none.
 * The rubric keeps what the editor does not show (minimum score per criterion, reviewer model).
 */
export function buildAdvancedFields(
  draft: AdvancedDraft,
  stored: AdminAgent | undefined,
  isCliAgent: boolean,
): Record<string, unknown> {
  if (isCliAgent) return {};
  const before = stored ? advancedDraftFromAgent(stored) : emptyAdvanced;
  const fields: Record<string, unknown> = {};
  if (draft.taskBudgetTokens !== before.taskBudgetTokens) {
    if (draft.taskBudgetTokens === null) fields.clearTaskBudget = true;
    else fields.taskBudgetTokens = draft.taskBudgetTokens;
  }
  if (draft.allowCodeExecution !== before.allowCodeExecution) fields.allowCodeExecution = draft.allowCodeExecution;
  if (draft.allowSelfDelegation !== before.allowSelfDelegation) fields.allowSelfDelegation = draft.allowSelfDelegation;
  if (!same(draft.selfDelegationModels, before.selfDelegationModels)) fields.selfDelegationModels = draft.selfDelegationModels;
  if (draft.allowDelegationContinuation !== before.allowDelegationContinuation) fields.allowDelegationContinuation = draft.allowDelegationContinuation;
  if (draft.allowProblemReports !== before.allowProblemReports) fields.allowProblemReports = draft.allowProblemReports;
  if (draft.allowPlans !== before.allowPlans) fields.allowPlans = draft.allowPlans;
  if (draft.toolExposureMode !== before.toolExposureMode) {
    if (draft.toolExposureMode) fields.toolExposureMode = draft.toolExposureMode;
    else fields.clearToolExposureMode = true;
  }
  const review = (value: AdvancedDraft) => value.reviewEnabled
    ? {
      criteria: parseCriteria(value.reviewCriteria),
      maxAttempts: value.reviewMaxAttempts,
      passScore: value.reviewPassScore,
      maxCostUsd: value.reviewMaxCostUsd,
    }
    : null;
  const outcome = review(draft);
  if (!same(outcome, review(before))) {
    if (!outcome) fields.clearOutcome = true;
    else {
      const kept = stored?.outcome;
      fields.outcome = {
        ...(kept ? { minCriterionScore: kept.minCriterionScore, chatClientName: kept.chatClientName, modelId: kept.modelId } : {}),
        ...outcome,
      };
    }
  }
  return fields;
}

/** The server refuses a model outside the provider's catalog in English; the editor says it in the person's language. */
export function modelRefusalMessage(message: string): string {
  const refused = /^(?:The (copy|review) model|(Reserve model)|Model) '(.+)' is not in the catalog of provider '(.+)'\.$/.exec(message);
  if (!refused) return message;
  const [, kind, reserve, model, provider] = refused;
  if (kind === 'copy') return t('The copy model {model} is not in the catalog of provider {provider}.', { model, provider });
  if (kind === 'review') return t('The review model {model} is not in the catalog of provider {provider}.', { model, provider });
  if (reserve) return t('The reserve model {model} is not in the catalog of provider {provider}.', { model, provider });
  return t('The model {model} is not in the catalog of provider {provider}.', { model, provider });
}
