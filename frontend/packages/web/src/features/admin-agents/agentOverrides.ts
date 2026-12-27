import type { AdminAgent } from '../../types';
import { msg, t, tn } from '../../i18n';

/**
 * Agents the host defines (the DefaultAgent, agents registered in code) can be edited per tenant. The edit is stored as an
 * override of the changed fields; "Reset to default" removes it. These helpers describe that state for the Agents screen.
 */

/** Editor names of the overridable fields, in the order the server reports them. */
export const OVERRIDE_FIELD_LABELS: Record<string, string> = {
  description: msg('Description'),
  systemPrompt: msg('System prompt'),
  executionKind: msg('Execution type'),
  executionProfileId: msg('Execution profile'),
  providerConnectionId: msg('Connection'),
  chatClientName: msg('Provider'),
  modelId: msg('Model'),
  temperature: msg('Temperature'),
  topP: msg('Top P'),
  topK: msg('Top K'),
  maxOutputTokens: msg('Token limit'),
  maxIterations: msg('Iteration limit'),
  maxToolCalls: msg('Tool call limit'),
  maxRunSeconds: msg('Time limit of one run'),
  maxToolSeconds: msg('Time limit of one tool call'),
  toolLimits: msg('Limits of single tools'),
  maxRunCostUsd: msg('Cost limit of one run'),
  maxDelegationDepth: msg('Delegation depth'),
  responseSchema: msg('Response schema'),
  isEnabled: msg('Active'),
  disabledChannels: msg('Channels'),
  replyLanguage: msg('Reply language'),
  reasoningEffort: msg('Reasoning effort'),
  reasoningOutput: msg('Reasoning output'),
  timeContext: msg('Time context'),
  allowCodeExecution: msg('Code execution'),
  taskBudgetTokens: msg('Task budget'),
  outcome: msg('Quality review'),
  allowSelfDelegation: msg('Copies of itself'),
  selfDelegationModels: msg('Models for copies'),
  allowDelegationContinuation: msg('Follow-ups to finished helpers'),
  allowProblemReports: msg('Problem reports'),
  allowPlans: msg('Work plans'),
  toolExposureMode: msg('Tool loading'),
  providerOptions: msg('Provider settings'),
  hooks: msg('Hooks'),
  toolNames: msg('Tools'),
  skillBindings: msg('Skills'),
  delegationTargetIds: msg('Delegation targets'),
  knowledgeBases: msg('Knowledge collections'),
  tags: msg('Tags'),
  ragPolicyId: msg('RAG policy'),
  memoryPolicyId: msg('Memory policy'),
  risk: msg('Risk level'),
  requiresApproval: msg('Requires approval'),
  requiredRoles: msg('Required roles'),
  requiredProfiles: msg('Required profiles'),
};

export const HOST_TAG_LABEL = msg('Defined by the server');
export const CUSTOMIZED_TAG_LABEL = msg('Customized');
export const RESET_LABEL = msg('Reset to default');
export const DELETE_HOST_REASON = msg('This agent is defined by the server and cannot be deleted. Disable it instead.');
export const NOT_CUSTOMIZED_REASON = msg('Nothing to reset: this agent matches the server configuration.');

/** An agent the host defines: shared by every tenant, with the host as the source of its defaults. */
export function isHostAgent(agent: Pick<AdminAgent, 'origin' | 'isShared'>): boolean {
  return agent.origin ? agent.origin === 'host' : agent.isShared === true;
}

/** A host agent the tenant has customized: the only state in which Reset to default does something. */
export function isCustomizedHostAgent(agent: AdminAgent): boolean {
  return isHostAgent(agent) && agent.isCustomized === true;
}

export function fieldLabel(field: string): string {
  return t(OVERRIDE_FIELD_LABELS[field] ?? field);
}

/** Labels of the customized fields, in the order the server lists them. */
export function customizedFieldLabels(agent: AdminAgent): string[] {
  return (agent.customizedFields ?? []).map(fieldLabel);
}

const MAX_VALUE_LENGTH = 90;

/** A short, readable form of a host value for a tooltip or a hint ("not set" for an empty one). */
export function describeHostValue(field: string, value: unknown): string {
  if (value === null || value === undefined || value === '') return t('not set');
  if (typeof value === 'boolean') return value ? t('yes') : t('no');
  if (field === 'toolNames' || field === 'tags' || field === 'requiredRoles' || field === 'requiredProfiles'
    || field === 'knowledgeBases') {
    const items = Array.isArray(value) ? value.map(String) : [];
    if (items.length === 0) return t('none');
    const joined = items.join(', ');
    if (joined.length <= MAX_VALUE_LENGTH) return joined;
    // A long list ("Host default: " and forty tool names) keeps the first few and the count.
    let shown = 0;
    let length = 0;
    while (shown < items.length - 1 && length + items[shown].length + 2 <= MAX_VALUE_LENGTH - 16) {
      length += items[shown].length + 2;
      shown += 1;
    }
    shown = Math.max(shown, 1);
    return t('{list} and {total} more', { list: items.slice(0, shown).join(', '), total: items.length - shown });
  }
  if (Array.isArray(value)) return value.length === 0 ? t('none') : tn(value.length, '{count} item', '{count} items');
  if (typeof value === 'object') return JSON.stringify(value);
  const text = String(value).replace(/\s+/g, ' ').trim();
  return text.length > MAX_VALUE_LENGTH ? `${text.slice(0, MAX_VALUE_LENGTH - 1)}…` : text;
}

/** The host value of one customized field, or `undefined` when the field is not customized. */
export function hostDefaultOf(agent: AdminAgent, field: string): { value: unknown } | undefined {
  const defaults = agent.hostDefault;
  if (!defaults || !Object.prototype.hasOwnProperty.call(defaults, field)) return undefined;
  return { value: defaults[field] };
}

/** The title of the "Reset to default" confirmation: it says what is lost, not just what the button is called. */
export function resetConfirmTitle(agent: AdminAgent): string {
  return t('Erase your changes to {name}?', { name: agent.name });
}

/** The confirmation text of "Reset to default": what is erased, and that runs in progress are not affected. */
export function resetConfirmText(agent: AdminAgent): string {
  const fields = customizedFieldLabels(agent);
  const listed = fields.length > 0 ? fields.join(', ') : t('all customized fields');
  return t('This erases your changes to {name} and returns it to the server configuration: {listed}. Runs in progress are not affected.', { name: agent.name, listed });
}

/**
 * The draft values that put one customized field back to the host value ("Reset this field"). Only fields of the editor
 * that hold a plain value are supported; a field that is not returns `null` and the editor offers no per-field reset.
 */
export function draftPatchForField(field: string, hostValue: unknown): Record<string, unknown> | null {
  switch (field) {
    case 'description':
    case 'systemPrompt':
    case 'modelId':
    case 'chatClientName':
      return { [field]: typeof hostValue === 'string' ? hostValue : '' };
    case 'temperature':
    case 'topP':
    case 'topK':
    case 'maxOutputTokens':
    case 'maxIterations':
      return { [field]: typeof hostValue === 'number' ? hostValue : null };
    case 'isEnabled':
    case 'requiresApproval':
      return { [field]: hostValue === true };
    case 'tags':
    case 'knowledgeBases':
    case 'requiredRoles':
    case 'requiredProfiles':
    case 'toolNames':
    case 'disabledChannels':
      return { [field]: Array.isArray(hostValue) ? hostValue.map(String) : [] };
    default:
      return null;
  }
}
