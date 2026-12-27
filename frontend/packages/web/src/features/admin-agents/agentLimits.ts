import { msg, t } from '../../i18n';
import type { AgentDraft } from './agentDraft';

/** The ceilings the server validates an agent against, and the run limits used when an agent sets none. */
export interface AgentLimits {
  maxNameLength: number;
  maxDescriptionLength: number;
  maxSystemPromptLength: number;
  maxOutputTokens: number;
  maxIterations: number;
  maxToolCalls: number;
  defaultMaxToolCalls?: number;
  /** The organization's run limits, which an agent cannot exceed; absent on an older server. */
  organization?: Partial<Record<'maxToolCalls' | 'maxRunSeconds' | 'maxRunCostUsd' | 'maxDelegationDepth' | 'maxToolSeconds', number | null>>;
}

/** The answer of <c>GET api/admin/agent-limits</c>, or null when it is not one (an older server). */
export function asAgentLimits(value: unknown): AgentLimits | null {
  const limits = value as Partial<AgentLimits> | null;
  return limits && typeof limits.maxNameLength === 'number' && typeof limits.maxToolCalls === 'number'
    ? (limits as AgentLimits)
    : null;
}

export type AgentFieldProblems = Partial<Record<
  'name' | 'description' | 'systemPrompt' | 'temperature' | 'topP' | 'topK' | 'maxOutputTokens' | 'maxIterations' | 'maxToolCalls',
  string
>>;

const wholeBetween = (value: number | null, max: number | undefined) =>
  value === null || value === undefined || (Number.isInteger(value) && value >= 1 && (max === undefined || value <= max));

/**
 * What is out of range in the draft, per field. A value is never changed for the person: it stays as typed and the field says
 * why it cannot be saved. A stored value that is left untouched is not judged, as on the server.
 */
export function agentFieldProblems(
  draft: AgentDraft,
  stored: AgentDraft,
  limits: AgentLimits | null,
  isCliAgent: boolean,
): AgentFieldProblems {
  const problems: AgentFieldProblems = {};
  const changed = (key: keyof AgentDraft) => draft[key] !== stored[key];
  const tooLong = (key: 'name' | 'description' | 'systemPrompt', max: number | undefined) => {
    if (max !== undefined && changed(key) && draft[key].trim().length > max) {
      problems[key] = t('At most {max} characters; this has {count}.', { max, count: draft[key].trim().length });
    }
  };
  tooLong('name', limits?.maxNameLength);
  tooLong('description', limits?.maxDescriptionLength);
  tooLong('systemPrompt', limits?.maxSystemPromptLength);

  if (draft.temperature !== null && (draft.temperature < 0 || draft.temperature > 2)) {
    problems.temperature = t('Use a value from 0 to 2.');
  }
  if (draft.topP !== null && (draft.topP <= 0 || draft.topP > 1)) {
    problems.topP = t('Use a value above 0, up to 1.');
  }
  if (!wholeBetween(draft.topK, undefined)) problems.topK = t('Use a whole number of 1 or more.');

  const whole = (key: 'maxOutputTokens' | 'maxIterations' | 'maxToolCalls', max: number | undefined) => {
    if (changed(key) && !wholeBetween(draft[key], max)) {
      problems[key] = max === undefined
        ? t('Use a whole number of 1 or more.')
        : t('Use a whole number from 1 to {max}.', { max });
    }
  };
  whole('maxOutputTokens', limits?.maxOutputTokens);
  if (!isCliAgent) {
    whole('maxIterations', limits?.maxIterations);
    whole('maxToolCalls', limits?.maxToolCalls);
  }
  return problems;
}

/** The server's fixed refusals (its own words) and what the person reads for each. */
const REFUSALS = new Map<string, ReturnType<typeof msg>>([
  ['Name and description are required.', msg('Name and description are required.')],
  ['Select a configured provider.', msg('Select a configured provider.')],
  ['This provider is not enabled for your tenant.', msg('This provider is not enabled for your organization.')],
  ['Select or enter a model.', msg('Select or enter a model.')],
  ['One or more tools do not exist.', msg('One or more tools do not exist.')],
  ['One or more collections do not exist or are disabled.', msg('One or more collections do not exist or are disabled.')],
  ['One or more delegation agents do not exist in this tenant.', msg('One or more delegation agents do not exist.')],
  ['One or more delegation agents do not exist in this tenant, or the agent was referenced as its own delegation target.', msg('One or more delegation agents do not exist, or the agent delegates to itself.')],
  ['One or more access profiles do not exist.', msg('One or more access profiles do not exist.')],
]);

/** A fixed refusal of the server in the person's language; any other message is returned unchanged. */
export const refusalMessage = (message: string): string => {
  const shown = REFUSALS.get(message);
  return shown ? t(shown) : message;
};
