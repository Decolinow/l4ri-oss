import type { AgentProviderOption, ModuleParameterDefinition } from '../../types';

/**
 * Provider settings of one agent: the module parameter name mapped to the value this agent uses instead of the
 * provider's. Only changed values live here; a setting the agent leaves at the provider default has no entry.
 */
export type ProviderOptionValues = Record<string, string>;

export interface ProviderOptionsRequestFields {
  providerOptions?: ProviderOptionValues;
}

/** Reads the options response defensively: an older or unexpected body yields no options. */
export function readProviderOptions(body: unknown): AgentProviderOption[] {
  const options = (body as { options?: unknown } | null)?.options;
  return Array.isArray(options) ? (options as AgentProviderOption[]) : [];
}

/** The upper bound the form enforces: the declared maximum, lowered to the operator's value for a ceiling setting. */
function ceilingMax(option: AgentProviderOption): number | null {
  const limit = option.isCeiling && option.limit != null ? Number(option.limit) : NaN;
  const declared = option.max ?? null;
  if (!Number.isFinite(limit)) return declared;
  return declared === null ? limit : Math.min(declared, limit);
}

/** The module-parameter shape the shared typed control renders; the provider value is the placeholder and the "default". */
export function toParameterDefinition(option: AgentProviderOption): ModuleParameterDefinition {
  return {
    name: option.name,
    displayName: option.displayName,
    description: option.description ?? null,
    isRequired: false,
    isSecret: false,
    defaultValue: option.providerValue,
    value: option.providerValue,
    updatedAt: null,
    updatedBy: null,
    isHostPinned: option.isHostPinned,
    type: option.type,
    allowedValues: option.allowedValues ?? null,
    min: option.min ?? null,
    max: ceilingMax(option),
    unit: option.unit ?? null,
    optionsSource: option.optionsSource ?? null,
    allowCustomValue: option.allowCustomValue,
    validationPattern: option.validationPattern ?? null,
    formatHint: option.formatHint ?? null,
  };
}

/** The key of a value that applies to one model only. */
export const modelOptionKey = (name: string, model: string) => `${name}|${model}`;

/** Splits a stored key into the parameter name and the model it is limited to, if any. */
export function splitOptionKey(key: string): { name: string; model: string | null } {
  const at = key.indexOf('|');
  return at < 0 ? { name: key, model: null } : { name: key.slice(0, at), model: key.slice(at + 1) };
}

/** The models that have their own value for one setting. */
export function modelOverridesOf(values: ProviderOptionValues, name: string): { model: string; value: string }[] {
  return Object.entries(values).flatMap(([key, value]) => {
    const split = splitOptionKey(key);
    return split.model !== null && split.name.toLowerCase() === name.toLowerCase()
      ? [{ model: split.model, value }]
      : [];
  });
}

/** Case-insensitive key lookup: the server stores the descriptor's casing, a draft may hold another. */
function findKey(values: ProviderOptionValues, name: string): string | undefined {
  return Object.keys(values).find((key) => key.toLowerCase() === name.toLowerCase());
}

/**
 * Splits the draft values into those the provider still offers and the names that no longer apply (a setting of a
 * previous provider, or one the provider has since removed or stopped offering to agents).
 */
export function pruneProviderOptions(
  values: ProviderOptionValues,
  options: AgentProviderOption[],
): { kept: ProviderOptionValues; dropped: string[] } {
  const kept: ProviderOptionValues = {};
  const dropped: string[] = [];
  for (const [key, value] of Object.entries(values)) {
    const { name, model } = splitOptionKey(key);
    const option = options.find((candidate) => candidate.name.toLowerCase() === name.toLowerCase());
    if (option && !option.isHostPinned) kept[model === null ? option.name : modelOptionKey(option.name, model)] = value;
    else dropped.push(key);
  }
  return { kept, dropped };
}

/** Returns the values with one setting set; an empty value removes it (back to the provider default). */
export function setProviderOption(values: ProviderOptionValues, name: string, value: string): ProviderOptionValues {
  const next: ProviderOptionValues = { ...values };
  const existing = findKey(next, name);
  if (existing) delete next[existing];
  if (value.trim() !== '') next[name] = value;
  return next;
}

function sameValues(left: ProviderOptionValues, right: ProviderOptionValues): boolean {
  const leftKeys = Object.keys(left).sort();
  const rightKeys = Object.keys(right).sort();
  return leftKeys.length === rightKeys.length
    && leftKeys.every((key, index) => key === rightKeys[index] && left[key] === right[key]);
}

/**
 * The provider-settings member of the save request. With nothing changed nothing is sent, so the server keeps what it
 * stores (an omitted member keeps the stored map while the provider is unchanged). A changed map, including an empty
 * one that clears everything, is sent whole. A CLI agent has no provider settings.
 */
export function buildProviderOptionsFields(
  draft: ProviderOptionValues,
  stored: ProviderOptionValues | null | undefined,
  isCliAgent: boolean,
): ProviderOptionsRequestFields {
  if (isCliAgent) return {};
  return sameValues(draft, stored ?? {}) ? {} : { providerOptions: draft };
}
