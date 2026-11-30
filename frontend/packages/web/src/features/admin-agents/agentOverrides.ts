import type { AdminAgent } from '../../types';

/**
 * Agents the host defines (the DefaultAgent, agents registered in code) can be edited per tenant. The edit is stored as an
 * override of the changed fields; "Reset to default" removes it. These helpers describe that state for the Agents screen.
 */

/** Editor names of the overridable fields, in the order the server reports them. */
export const OVERRIDE_FIELD_LABELS: Record<string, string> = {
  description: 'Description',
  systemPrompt: 'System prompt',
  executionKind: 'Execution type',
  executionProfileId: 'Execution profile',
  providerConnectionId: 'Connection',
  chatClientName: 'Provider',
  modelId: 'Model',
  temperature: 'Temperature',
  topP: 'Top P',
  topK: 'Top K',
  maxOutputTokens: 'Token limit',
  responseSchema: 'Response schema',
  isEnabled: 'Active',
  reasoningEffort: 'Reasoning effort',
  reasoningOutput: 'Reasoning output',
  providerOptions: 'Provider settings',
  hooks: 'Hooks',
  toolNames: 'Tools',
  skillBindings: 'Skills',
  delegationTargetIds: 'Delegation targets',
  knowledgeBases: 'Knowledge collections',
  tags: 'Tags',
  ragPolicyId: 'RAG policy',
  memoryPolicyId: 'Memory policy',
  risk: 'Risk level',
  requiresApproval: 'Requires approval',
  requiredRoles: 'Required roles',
  requiredProfiles: 'Required profiles',
};

export const HOST_TAG_LABEL = 'Defined by the host';
export const CUSTOMIZED_TAG_LABEL = 'Customized';
export const RESET_LABEL = 'Reset to default';
export const DELETE_HOST_REASON = 'This agent is defined by the host and cannot be deleted. Disable it instead.';
export const NOT_CUSTOMIZED_REASON = 'Nothing to reset: this agent matches the host configuration.';

/** An agent the host defines: shared by every tenant, with the host as the source of its defaults. */
export function isHostAgent(agent: Pick<AdminAgent, 'origin' | 'isShared'>): boolean {
  return agent.origin ? agent.origin === 'host' : agent.isShared === true;
}

/** A host agent the tenant has customized: the only state in which Reset to default does something. */
export function isCustomizedHostAgent(agent: AdminAgent): boolean {
  return isHostAgent(agent) && agent.isCustomized === true;
}

export function fieldLabel(field: string): string {
  return OVERRIDE_FIELD_LABELS[field] ?? field;
}

/** Labels of the customized fields, in the order the server lists them. */
export function customizedFieldLabels(agent: AdminAgent): string[] {
  return (agent.customizedFields ?? []).map(fieldLabel);
}

const MAX_VALUE_LENGTH = 90;

/** A short, readable form of a host value for a tooltip or a hint ("not set" for an empty one). */
export function describeHostValue(field: string, value: unknown): string {
  if (value === null || value === undefined || value === '') return 'not set';
  if (typeof value === 'boolean') return value ? 'yes' : 'no';
  if (field === 'toolNames' || field === 'tags' || field === 'requiredRoles' || field === 'requiredProfiles'
    || field === 'knowledgeBases') {
    const items = Array.isArray(value) ? value.map(String) : [];
    if (items.length === 0) return 'none';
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
    return `${items.slice(0, shown).join(', ')} and ${items.length - shown} more`;
  }
  if (Array.isArray(value)) return value.length === 0 ? 'none' : `${value.length} item${value.length === 1 ? '' : 's'}`;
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
  return `Erase your changes to ${agent.name}?`;
}

/** The confirmation text of "Reset to default": what is erased, and that runs in progress are not affected. */
export function resetConfirmText(agent: AdminAgent): string {
  const fields = customizedFieldLabels(agent);
  const listed = fields.length > 0 ? fields.join(', ') : 'all customized fields';
  return `This erases your changes to ${agent.name} and returns it to the host configuration: ${listed}. Runs in progress are not affected.`;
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
      return { [field]: typeof hostValue === 'number' ? hostValue : null };
    case 'isEnabled':
    case 'requiresApproval':
      return { [field]: hostValue === true };
    case 'tags':
    case 'knowledgeBases':
    case 'requiredRoles':
    case 'requiredProfiles':
    case 'toolNames':
      return { [field]: Array.isArray(hostValue) ? hostValue.map(String) : [] };
    default:
      return null;
  }
}
