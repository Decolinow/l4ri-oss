import React from 'react';
import { Input } from 'antd';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection,
} from '../../design-system/components/LariForm';
import { LariAlert, LariComboSelect } from '../../design-system/components';
import type { MemoryEmbeddingPolicyView } from '../../types';
import type { ChatClientOption } from '../admin/ChatClientSelect';
import { RagEmbeddingModuleSelect } from '../admin-rag/RagEmbeddingModuleSelect';
import {
  describeProfile,
  describeSource,
  validateEmbeddingDraft,
  type EmbeddingDraft,
} from './memoryEmbeddingApi';
import { t } from '../../i18n';

/**
 * The embedding section of the tenant memory policy: which embedding module, model and vector length the vector tier uses. An empty
 * field follows the host default. The embedding in use is shown with where it comes from; a change that does not match the vectors
 * already stored is refused by the server until every memory is embedded again, and this section offers that re-embedding.
 */
export function MemoryEmbeddingSection({
  draft,
  view,
  embeddingModules,
  guardMessage,
  hostDefaultWarning,
  busy,
  canStartReindex,
  onChange,
  onStartReindex,
}: {
  draft: EmbeddingDraft;
  /** What the server says about the stored choice and what is in effect. Null when it does not offer the section. */
  view: MemoryEmbeddingPolicyView | null;
  /** The model-provider modules enabled for the tenant (the embedding module is one of them); undefined when the list is not known: the name is typed. */
  embeddingModules: ChatClientOption[] | undefined;
  /** The message of the refusal (409) of the last save: the change needs a re-embedding. */
  guardMessage: string | null;
  hostDefaultWarning: string | null;
  busy: boolean;
  /** False while a run is active: only one run at a time. */
  canStartReindex: boolean;
  onChange: (patch: Partial<EmbeddingDraft>) => void;
  onStartReindex: () => void;
}) {
  const dimensionsError = validateEmbeddingDraft(draft);
  const effective = view?.effective;
  const pending = view?.pending;
  return (
    <LariFormSection
      title={t('Memory embedding')}
      description={t('The embedding model that turns memories into vectors for the semantic (vector) tier. An empty field follows the server default. Changing it after memories were stored needs a re-embedding of all of them, because vectors of two models cannot be compared.')}
    >
      <div className="memory-policy__stack">
        <FormGrid columns={2}>
          <FormField
            label={t('Embedding module')}
            hint={t('The model provider that embeds the memories and the searches. Empty uses the server default (Rag:DefaultEmbeddingModule).')}
          >
            <RagEmbeddingModuleSelect
              aria-label={t('Embedding module')}
              value={draft.module || null}
              options={embeddingModules}
              onChange={(module) => onChange({ module: module ?? '' })}
              placeholder={t('Module name, e.g. openai (empty: server default)')}
            />
          </FormField>
          <FormField
            label={t('Embedding model')}
            hint={t('Recorded with the vectors: naming another model counts as a different embedding and needs a re-embedding. Empty is the default model of the module.')}
          >
            <LariComboSelect
              aria-label={t('Embedding model')}
              value={draft.model}
              options={[]}
              placeholder={t('Module default')}
              emptyHint={t('There is no catalog of embedding models to choose from: type the model name, for example text-embedding-3-small.')}
              onChange={(model) => onChange({ model })}
            />
          </FormField>
          <FormField
            label={t('Dimensions')}
            error={dimensionsError ?? undefined}
            hint={t('The length of the vectors the model returns, from 1 to 8192. Empty follows the server setting Memory:EmbeddingDimensions.')}
          >
            <Input
              type="number"
              min={1}
              max={8192}
              aria-label={t('Embedding dimensions')}
              value={draft.dimensions}
              placeholder={t('Server default')}
              onChange={(event) => onChange({ dimensions: event.target.value })}
            />
          </FormField>
        </FormGrid>

        {effective ? (
          <p className="admin-card__meta" aria-label={t('Effective embedding')}>
            {t('In effect now: {profile}; from {source}.', { profile: describeProfile(effective), source: describeSource(effective.source) })}
            {view?.hasVectorData === false ? ` ${t('No vector has been written yet, so the first write records this embedding.')}` : ''}
          </p>
        ) : null}

        {hostDefaultWarning ? <LariAlert tone="warning" heading={t('The server default embedding changed')}>{hostDefaultWarning}</LariAlert> : null}

        {guardMessage ? (
          <LariAlert
            tone="error"
            heading={t('Saving this embedding was refused')}
            action={canStartReindex ? { label: t('Start the re-embedding'), onClick: onStartReindex, disabled: busy } : undefined}
          >
            {guardMessage} {t('The policy was not changed. Start the re-embedding to embed every memory again with the new model: the organization keeps searching with the current vectors until it completes.')}
          </LariAlert>
        ) : pending ? (
          <LariAlert
            tone="info"
            heading={t('A re-embedding is needed')}
            action={canStartReindex ? { label: t('Start the re-embedding'), onClick: onStartReindex, disabled: busy } : undefined}
          >
            {t('The policy asks for {requested}, but the memories are embedded with {current}. Until the re-embedding completes, searches keep using the current vectors.', { requested: describeProfile(pending), current: effective ? describeProfile(effective) : t('another model') })}
          </LariAlert>
        ) : null}
        {!canStartReindex && (guardMessage || pending) ? (
          <p className="admin-card__meta">{t('A re-embedding or backfill is already running; its progress is shown below.')}</p>
        ) : null}
      </div>
    </LariFormSection>
  );
}
