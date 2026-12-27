import { AgentDelegationMode } from '../../types';
import type { AgentProviderModel } from '../../types';
import { msg } from '../../i18n';

/** One choice of a select: the value the API takes and what the editor shows. */
export interface ReasoningChoice {
  value: string;
  label: string;
}

/** The value of the "not set" choice: the agent sends no reasoning request and the provider default applies. */
export const REASONING_UNSET = '';

/**
 * The select value of the "not set" entry. The select treats an empty value as its placeholder (not a pickable entry), so
 * the entry carries this value and is mapped back to `REASONING_UNSET` with `fromReasoningOption`.
 */
export const REASONING_NOT_SET_OPTION = '__not-set__';

export function fromReasoningOption(value: string): string {
  return value === REASONING_NOT_SET_OPTION ? REASONING_UNSET : value;
}

/** Every reasoning effort the API accepts, weakest first. */
export const REASONING_EFFORTS: ReasoningChoice[] = [
  { value: 'None', label: msg('Off (no reasoning)') },
  { value: 'Low', label: msg('Low') },
  { value: 'Medium', label: msg('Medium') },
  { value: 'High', label: msg('High') },
  { value: 'ExtraHigh', label: msg('Extra high') },
];

/** What the provider is asked to return of the reasoning. */
export const REASONING_OUTPUTS: ReasoningChoice[] = [
  { value: 'None', label: msg('Hidden (do not return the reasoning)') },
  { value: 'Summary', label: msg('Summary') },
  { value: 'Full', label: msg('Full') },
];

export const DELEGATION_MODES: Array<ReasoningChoice & { help: string }> = [
  {
    value: AgentDelegationMode.Explicit,
    label: msg('Selected agents only'),
    help: msg('The agent can delegate only to the agents selected under Delegation targets.'),
  },
  {
    value: AgentDelegationMode.AllVisibleAgents,
    label: msg('All visible agents'),
    help: msg('Also offers the newest enabled agents of the organization (up to the server limit) in addition to the selected ones. Access rules of each target still apply.'),
  },
  {
    value: AgentDelegationMode.FirstLevelAgents,
    label: msg('First-level agents'),
    help: msg('Replaces the selected list with the agents no other agent delegates to (the entry points of the organization). Falls back to the selected list when the server has no topology resolver.'),
  },
];

// The catalog reports efforts as `effort.<level>`; the API enum has no `max`, so that level is not offered.
const CATALOG_EFFORT_LEVELS: Array<[string, string]> = [
  ['effort.low', 'Low'],
  ['effort.medium', 'Medium'],
  ['effort.high', 'High'],
  ['effort.xhigh', 'ExtraHigh'],
];

/**
 * The reasoning efforts to offer for a model. Where the provider catalog declares per-model efforts (Anthropic reports
 * `effort.<level>` capabilities) only those levels are offered, plus "Off" unless the model declares it cannot disable
 * thinking. For any other model, or one without a catalog entry, the full enum is offered: the provider adapter maps
 * or ignores a level it does not know.
 */
export function reasoningEffortChoices(model: AgentProviderModel | undefined): { choices: ReasoningChoice[]; declared: boolean } {
  const capabilities = model?.capabilities;
  const declaredLevels = CATALOG_EFFORT_LEVELS
    .filter(([flag]) => capabilities?.[flag] === true)
    .map(([, value]) => value);
  if (declaredLevels.length === 0) return { choices: REASONING_EFFORTS, declared: false };
  const offered = REASONING_EFFORTS.filter((choice) =>
    declaredLevels.includes(choice.value) || (choice.value === 'None' && capabilities?.['thinking.disabled'] !== false));
  return { choices: offered, declared: true };
}

/** The reasoning part of the editor draft. An empty string means "not set". */
export interface ReasoningDraft {
  reasoningEffort: string;
  reasoningOutput: string;
}

export interface ReasoningRequestFields {
  reasoningEffort?: string;
  clearReasoningEffort?: true;
  reasoningOutput?: string;
  clearReasoningOutput?: true;
}

/**
 * The reasoning members of the save request. With nothing changed nothing is sent, so the server keeps what it stores
 * (an omitted member keeps the stored value). Choosing "not set" for a stored value sends the matching clear flag. A CLI
 * agent has no model reasoning request, so it sends none.
 */
export function buildReasoningFields(
  draft: ReasoningDraft,
  stored: { reasoningEffort?: string | null; reasoningOutput?: string | null } | undefined,
  isCliAgent: boolean,
): ReasoningRequestFields {
  if (isCliAgent) return {};
  const fields: ReasoningRequestFields = {};
  const storedEffort = stored?.reasoningEffort ?? '';
  const storedOutput = stored?.reasoningOutput ?? '';
  if (draft.reasoningEffort !== storedEffort) {
    if (draft.reasoningEffort) fields.reasoningEffort = draft.reasoningEffort;
    else fields.clearReasoningEffort = true;
  }
  if (draft.reasoningOutput !== storedOutput) {
    if (draft.reasoningOutput) fields.reasoningOutput = draft.reasoningOutput;
    else fields.clearReasoningOutput = true;
  }
  return fields;
}

/** The delegation mode of a stored agent, derived from the legacy flag for a server that does not send it. */
export function storedDelegationMode(agent: { delegationMode?: AgentDelegationMode | null; autoDelegateToAllAgents?: boolean }): AgentDelegationMode {
  if (agent.delegationMode) return agent.delegationMode;
  return agent.autoDelegateToAllAgents ? AgentDelegationMode.AllVisibleAgents : AgentDelegationMode.Explicit;
}
