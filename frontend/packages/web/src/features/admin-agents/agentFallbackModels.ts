import type { AdminAgent, AdminFallbackModel } from '../../types';
import { t } from '../../i18n';

/** The most reserve models the API accepts for one agent. */
export const MAX_FALLBACK_MODELS = 3;

/** The select value of "the agent's own provider": the select treats an empty value as its placeholder. */
export const OWN_PROVIDER_OPTION = '__own-provider__';

export function toProviderOption(chatClientName: string): string {
  return chatClientName ? chatClientName : OWN_PROVIDER_OPTION;
}

export function fromProviderOption(value: string): string {
  return value === OWN_PROVIDER_OPTION ? '' : value;
}

const same = (left: string, right: string) => left.trim().toLowerCase() === right.trim().toLowerCase();

/** The reserve models as the editor holds them (a copy, so editing never touches the stored agent). */
export function fallbackModelsOf(agent: Pick<AdminAgent, 'fallbackModels'> | undefined): AdminFallbackModel[] {
  return (agent?.fallbackModels ?? []).map((reserve) => ({
    modelId: reserve.modelId,
    chatClientName: reserve.chatClientName ?? '',
  }));
}

/**
 * Why a list cannot be saved, or null. Mirrors the server rules that can be checked without the catalog: every row names a
 * model, none repeats the main model or another row.
 */
export function validateFallbackModels(
  rows: AdminFallbackModel[],
  primary: { chatClientName: string; modelId: string },
): string | null {
  const seen = new Set<string>();
  if (primary.modelId.trim()) seen.add(`${primary.chatClientName.trim().toLowerCase()}\n${primary.modelId.trim().toLowerCase()}`);
  for (const row of rows) {
    if (!row.modelId.trim()) return t('Choose a model for every reserve model, or remove the empty row.');
    const provider = (row.chatClientName || primary.chatClientName).trim().toLowerCase();
    const key = `${provider}\n${row.modelId.trim().toLowerCase()}`;
    if (seen.has(key)) return t('Reserve model {model} repeats the main model or another reserve model.', { model: row.modelId.trim() });
    seen.add(key);
  }
  return null;
}

/** The request member: always the full list for a native agent (an empty list turns the fallback off); nothing sent for a CLI agent. */
export function buildFallbackModelFields(
  rows: AdminFallbackModel[],
  stored: AdminAgent | undefined,
  isCliAgent: boolean,
): { fallbackModels?: AdminFallbackModel[] } {
  if (isCliAgent) return stored?.fallbackModels?.length ? { fallbackModels: [] } : {};
  return {
    fallbackModels: rows.map((row) => ({
      modelId: row.modelId.trim(),
      chatClientName: same(row.chatClientName, '') ? '' : row.chatClientName.trim(),
    })),
  };
}
