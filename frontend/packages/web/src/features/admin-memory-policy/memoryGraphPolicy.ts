import type {
  MemoryGraphExtractionPolicy,
  MemoryGraphExtractionSwitch,
  MemoryGraphVerificationMode,
} from '../../types';
import type { AgentProvider, AgentProviderModel } from '../../types';
import type { MemoryGraphEffectiveTarget, MemoryGraphSettingSource } from './graph/memoryGraphTypes';
import { msg, t } from '../../i18n';

/** The form state of the "Memory graph extraction" section: text and choices, empty meaning "follow the host default". */
export interface GraphExtractionDraft {
  enabled: MemoryGraphExtractionSwitch;
  provider: string;
  model: string;
  verificationProvider: string;
  verificationModel: string;
  verificationMode: MemoryGraphVerificationMode | '';
  minConfidence: string;
}

export const EMPTY_GRAPH_DRAFT: GraphExtractionDraft = {
  enabled: 'inherit',
  provider: '',
  model: '',
  verificationProvider: '',
  verificationModel: '',
  verificationMode: '',
  minConfidence: '',
};

export const toGraphDraft = (policy: MemoryGraphExtractionPolicy | null | undefined): GraphExtractionDraft => ({
  enabled: policy?.enabled ?? 'inherit',
  provider: policy?.provider ?? '',
  model: policy?.model ?? '',
  verificationProvider: policy?.verificationProvider ?? '',
  verificationModel: policy?.verificationModel ?? '',
  verificationMode: policy?.verificationMode ?? '',
  minConfidence: policy?.minConfidence != null ? String(policy.minConfidence) : '',
});

const text = (value: string) => (value.trim() ? value.trim() : null);

/** The request body of the section: an empty field is sent as null, so it follows the host default again. */
export function toGraphRequest(draft: GraphExtractionDraft) {
  const confidence = draft.minConfidence.trim();
  return {
    enabled: draft.enabled,
    provider: text(draft.provider),
    model: text(draft.provider) ? text(draft.model) : null,
    verificationProvider: text(draft.verificationProvider),
    verificationModel: text(draft.verificationProvider) ? text(draft.verificationModel) : null,
    verificationMode: draft.verificationMode || null,
    minConfidence: confidence === '' || Number.isNaN(Number(confidence)) ? null : Number(confidence),
  };
}

/** The same provider written two ways (`google-gemini`, `Google Gemini`) is one provider. */
export const normalizeProviderName = (name: string) => name.toLowerCase().replace(/[^a-z0-9]/g, '');

export const findProvider = (providers: AgentProvider[], name: string): AgentProvider | undefined =>
  name.trim() ? providers.find((provider) => normalizeProviderName(provider.name) === normalizeProviderName(name)) : undefined;

export const modelOptions = (provider: AgentProvider | undefined) =>
  (provider?.models ?? []).map((model: AgentProviderModel) => ({
    value: model.id,
    label: model.name && model.name !== model.id ? `${model.name} (${model.id})` : model.id,
  }));

export const SOURCE_LABELS: Record<MemoryGraphSettingSource, string> = {
  policy: msg('memory policy'),
  host: msg('server setting'),
  'tenant-default': msg('default provider of the organization'),
};

/** "anthropic · claude-small (memory policy)": what serves a pass and where that choice comes from. */
export function describeTarget(target: MemoryGraphEffectiveTarget | null | undefined): string {
  if (!target) return t('not known');
  const name = [target.provider, target.model].filter((part) => part && part.trim()).join(' · ') || t('the provider default');
  return `${name} (${SOURCE_LABELS[target.source] ? t(SOURCE_LABELS[target.source]) : target.source})`;
}
