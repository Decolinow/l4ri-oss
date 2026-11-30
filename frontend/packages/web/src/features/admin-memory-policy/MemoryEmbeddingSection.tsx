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
      title="Memory embedding"
      description="The embedding model that turns memories into vectors for the semantic (vector) tier. An empty field follows the host default. Changing it after memories were stored needs a re-embedding of all of them, because vectors of two models cannot be compared."
    >
      <div className="memory-policy__stack">
        <FormGrid columns={2}>
          <FormField
            label="Embedding module"
            hint="The model provider that embeds the memories and the searches. Empty uses the host default (Rag:DefaultEmbeddingModule)."
          >
            <RagEmbeddingModuleSelect
              aria-label="Embedding module"
              value={draft.module || null}
              options={embeddingModules}
              onChange={(module) => onChange({ module: module ?? '' })}
              placeholder="Module name, e.g. openai (empty: host default)"
            />
          </FormField>
          <FormField
            label="Embedding model"
            hint="Recorded with the vectors: naming another model counts as a different embedding and needs a re-embedding. Empty is the default model of the module."
          >
            <LariComboSelect
              aria-label="Embedding model"
              value={draft.model}
              options={[]}
              placeholder="Module default"
              emptyHint="There is no catalog of embedding models to choose from: type the model name, for example text-embedding-3-small."
              onChange={(model) => onChange({ model })}
            />
          </FormField>
          <FormField
            label="Dimensions"
            error={dimensionsError ?? undefined}
            hint="The length of the vectors the model returns, from 1 to 8192. Empty follows the host setting Memory:EmbeddingDimensions."
          >
            <Input
              type="number"
              min={1}
              max={8192}
              aria-label="Embedding dimensions"
              value={draft.dimensions}
              placeholder="Host default"
              onChange={(event) => onChange({ dimensions: event.target.value })}
            />
          </FormField>
        </FormGrid>

        {effective ? (
          <p className="admin-card__meta" aria-label="Effective embedding">
            In effect now: {describeProfile(effective)}; from {describeSource(effective.source)}.
            {view?.hasVectorData === false ? ' No vector has been written yet, so the first write records this embedding.' : ''}
          </p>
        ) : null}

        {hostDefaultWarning ? <LariAlert tone="warning" heading="The host default embedding changed">{hostDefaultWarning}</LariAlert> : null}

        {guardMessage ? (
          <LariAlert
            tone="error"
            heading="Saving this embedding was refused"
            action={canStartReindex ? { label: 'Start the re-embedding', onClick: onStartReindex, disabled: busy } : undefined}
          >
            {guardMessage} The policy was not changed. Start the re-embedding to embed every memory again with the new model: the tenant keeps searching with the current vectors until it completes.
          </LariAlert>
        ) : pending ? (
          <LariAlert
            tone="info"
            heading="A re-embedding is needed"
            action={canStartReindex ? { label: 'Start the re-embedding', onClick: onStartReindex, disabled: busy } : undefined}
          >
            The policy asks for {describeProfile(pending)}, but the memories are embedded with {effective ? describeProfile(effective) : 'another model'}. Until the re-embedding completes, searches keep using the current vectors.
          </LariAlert>
        ) : null}
        {!canStartReindex && (guardMessage || pending) ? (
          <p className="admin-card__meta">A re-embedding or backfill is already running; its progress is shown below.</p>
        ) : null}
      </div>
    </LariFormSection>
  );
}
