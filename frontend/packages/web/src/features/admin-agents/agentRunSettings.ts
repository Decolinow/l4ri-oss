import { t } from '../../i18n';
import type { AgentDraft } from './agentDraft';

/** The bounds the server validates the run limits against (TenantRunLimits). */
export const RUN_LIMIT_BOUNDS = {
  maxToolCalls: [1, 100],
  maxRunSeconds: [10, 3600],
  maxRunCostUsd: [0.01, 100],
  maxDelegationDepth: [0, 10],
  maxToolSeconds: [1, 600],
  maxParallelToolCalls: [1, 16],
  maxParallelDelegations: [1, 8],
  maxChildAgents: [0, 32],
  maxActiveSkills: [0, 32],
  modelCallRetries: [0, 5],
  maxSystemPromptLength: [1000, 500000],
} as const;

export type RunLimitKey = keyof typeof RUN_LIMIT_BOUNDS;
export type AgentRunKey = 'maxRunSeconds' | 'maxRunCostUsd' | 'maxDelegationDepth' | 'maxToolSeconds';

/** Why a run limit cannot be saved, or undefined. Empty is always accepted: it inherits. */
export function runLimitProblem(key: RunLimitKey, value: number | null): string | undefined {
  if (value === null) return undefined;
  const [min, max] = RUN_LIMIT_BOUNDS[key];
  const whole = key === 'maxRunCostUsd' || Number.isInteger(value);
  return whole && value >= min && value <= max ? undefined : t('Use a value from {min} to {max}.', { min, max });
}

/** Why a value is above the organization's limit, or undefined. */
export function ceilingProblem(value: number | null, ceiling: number | null | undefined): string | undefined {
  return value === null || ceiling === null || ceiling === undefined || value <= ceiling
    ? undefined
    : t('Above your organization\'s limit of {limit}.', { limit: ceiling });
}

/** What a save sends for the agent's own run limits: only what changed, and a Clear flag for an emptied one. */
export function buildRunLimitFields(
  draft: Pick<AgentDraft, AgentRunKey>,
  stored: Partial<Record<AgentRunKey, number | null>> | null,
): Record<string, number | true> {
  const body: Record<string, number | true> = {};
  const add = (key: AgentRunKey, clear: string) => {
    const value = draft[key];
    if (value === (stored?.[key] ?? null)) return;
    if (value === null) body[clear] = true;
    else body[key] = value;
  };
  add('maxRunSeconds', 'clearMaxRunSeconds');
  add('maxRunCostUsd', 'clearMaxRunCostUsd');
  add('maxDelegationDepth', 'clearMaxDelegationDepth');
  add('maxToolSeconds', 'clearMaxToolSeconds');
  return body;
}

/** The limits one agent puts on one tool; an empty value sets none. */
export interface ToolLimit { toolName: string; maxCalls: number | null; timeoutSeconds: number | null }

export const TOOL_LIMIT_BOUNDS = { maxCalls: [0, 100], timeoutSeconds: [1, 600] } as const;

/** Why a tool limit cannot be saved, or undefined. */
export function toolLimitProblem(key: keyof typeof TOOL_LIMIT_BOUNDS, value: number | null): string | undefined {
  if (value === null) return undefined;
  const [min, max] = TOOL_LIMIT_BOUNDS[key];
  return Number.isInteger(value) && value >= min && value <= max ? undefined : t('Use a value from {min} to {max}.', { min, max });
}

/** The tool limits of a save request: sent only when changed; an empty list removes them all. */
export function buildToolLimitFields(
  draft: ToolLimit[],
  stored: ToolLimit[] | null | undefined,
): { toolLimits?: ToolLimit[] } {
  const clean = (limits: ToolLimit[]) => limits
    .filter((limit) => limit.maxCalls !== null || limit.timeoutSeconds !== null)
    .map(({ toolName, maxCalls, timeoutSeconds }) => ({ toolName, maxCalls: maxCalls ?? null, timeoutSeconds: timeoutSeconds ?? null }));
  const next = clean(draft);
  return JSON.stringify(next) === JSON.stringify(clean(stored ?? [])) ? {} : { toolLimits: next };
}
