import React, { useState } from 'react';
import { Button, Collapse, Input } from 'antd';
import { LoadingOutlined as Loader2, SaveOutlined as Save } from '@ant-design/icons';
import { msg, t } from '../../i18n';
import { useApiRequest } from '../../hooks/useApiRequest';
import { ApiRequestError } from '../../services/http/apiError';
import {
  LariAlert,
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormGrid as FormGrid,
  LariFormToggleField,
  LariModal as Modal,
  describeMissingFields,
} from '../../design-system/components';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { HybridSearchConfig, RagCollection, defaultHybridSearchConfig } from '../../types';
import type { ChatClientOption } from '../admin/ChatClientSelect';
import { KnowledgeScopeField } from './KnowledgeScopeField';
import { HybridSearchConfigFields } from './HybridSearchConfigFields';
import { RagEmbeddingModuleSelect } from './RagEmbeddingModuleSelect';
import { loadSearchSettings } from './ragSearchSettings';
import { stripFixtureMarkers } from './ragDisplay';

const Database = lariIcons.knowledge;

/** The refusal the server raises when the embedding module or model of a collection with documents is changed. */
const EMBEDDING_CHANGE_GUARD = msg('The embedding module or model cannot be changed while the collection has documents. Delete the documents or create a new collection and re-index.');

const FALLBACK_DIMENSIONS = 1536;

/** Where the switch starts when the server does not say what is in force: exact words stay on, as the standard settings have them. */
const fallbackSearch: HybridSearchConfig = { ...defaultHybridSearchConfig, keywordEnabled: true };

export function RagCollectionEditor({
  collection,
  chatClients,
  onClose,
  onSaved,
  onError,
}: {
  /** Null to create one. */
  collection: RagCollection | null;
  chatClients: ChatClientOption[] | undefined;
  onClose: () => void;
  onSaved: (saved: RagCollection) => Promise<void>;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const [draft, setDraft] = useState({
    name: collection?.name ?? '',
    description: collection?.description ?? '',
    // Null: the size the chosen model returns.
    embeddingDimensions: collection?.embeddingDimensions ?? (null as number | null),
    embeddingModuleName: collection?.embeddingModuleName ?? null,
    embeddingModel: collection?.embeddingModel ?? '',
    isEnabled: collection?.isEnabled ?? true,
    queryLogEnabled: collection?.queryLogEnabled ?? true,
    scopeLabel: collection?.scopeLabel ?? '',
    customizeRetrieval: Boolean(collection?.hybridConfig),
    hybridConfig: collection?.hybridConfig || fallbackSearch,
  });
  const [isSaving, setIsSaving] = useState(false);
  const [isLoadingSearch, setIsLoadingSearch] = useState(false);
  const [hydeAvailable, setHydeAvailable] = useState<boolean | undefined>(undefined);
  const [refusal, setRefusal] = useState('');

  // Switching the own settings on starts from what is in force, so saving without touching anything changes nothing.
  const customize = async (customizeRetrieval: boolean) => {
    setDraft((current) => ({ ...current, customizeRetrieval }));
    if (!customizeRetrieval || !collection || collection.hybridConfig) return;
    setIsLoadingSearch(true);
    const settings = await loadSearchSettings(requestJson, collection.id);
    if (settings) {
      setDraft((current) => ({ ...current, hybridConfig: settings.hybridSearch }));
      setHydeAvailable(settings.hyDEAvailable);
    }
    setIsLoadingSearch(false);
  };

  // A wrong vector size is refused here, before the first document. Null stops the save.
  const checkDimensions = async (): Promise<number | null> => {
    let measured: number;
    try {
      const answer = await requestJson('/api/admin/rag/embedding-dimension', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          embeddingModuleName: draft.embeddingModuleName || null,
          embeddingModel: draft.embeddingModel.trim() || null,
        }),
      }) as { dimensions?: number };
      measured = Number(answer?.dimensions);
    } catch (error) {
      // A server that cannot test a model keeps the number as typed.
      if (error instanceof ApiRequestError && (error.status === 404 || error.status === 501)) {
        return draft.embeddingDimensions ?? FALLBACK_DIMENSIONS;
      }
      setRefusal(t('The embedding model did not answer, so the collection was not created. Check the model under Advanced and try again.'));
      return null;
    }

    if (!(measured > 0)) return draft.embeddingDimensions ?? FALLBACK_DIMENSIONS;
    if (draft.embeddingDimensions && draft.embeddingDimensions !== measured) {
      setRefusal(t('This model returns {actual} numbers, not {expected}. Leave Dimensions empty to use the size of the model.', { actual: measured, expected: draft.embeddingDimensions }));
      return null;
    }
    return measured;
  };

  const save = async () => {
    setIsSaving(true);
    setRefusal('');
    onError(null);
    try {
      const dimensions = collection ? collection.embeddingDimensions : await checkDimensions();
      if (dimensions === null) return;
      const saved = await requestJson(
        collection ? `/api/admin/rag/collections/${collection.id}` : '/api/admin/rag/collections',
        {
          method: collection ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            name: draft.name,
            description: draft.description,
            embeddingDimensions: dimensions,
            // The module and the model are chosen when the collection is created. An update leaves them out (the server keeps
            // them, and refuses a change while the collection has documents).
            ...(collection ? {} : {
              embeddingModuleName: draft.embeddingModuleName || null,
              embeddingModel: draft.embeddingModel.trim() || null,
            }),
            isEnabled: draft.isEnabled,
            hybridSearch: draft.customizeRetrieval ? draft.hybridConfig : null,
            // An omitted value keeps the stored settings, so switching them off has to be said.
            ...(collection && !draft.customizeRetrieval ? { clearHybridSearch: true } : {}),
            queryLogEnabled: draft.queryLogEnabled,
            // Blank removes the scope.
            scopeLabel: draft.scopeLabel,
          }),
        }
      ) as RagCollection;
      await onSaved(saved);
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save collection.'));
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <Modal
      title={collection ? t('Configure collection') : t('New collection')}
      subtitle={collection ? stripFixtureMarkers(collection.name) : t('A place for the documents your assistants answer from.')}
      icon={<Database aria-hidden className="lari-u-font-size-18px" />}
      onClose={onClose}
      footer={(
        <FormFooter onCancel={onClose} blockedReason={describeMissingFields([!draft.name.trim() && t('Name')])}>
          <Button
            type="primary"
            icon={isSaving ? <Loader2 aria-hidden className="spin lari-u-font-size-15px" /> : <Save aria-hidden className="lari-u-font-size-15px" />}
            disabled={isSaving || isLoadingSearch || !draft.name.trim()}
            onClick={() => { void save(); }}
          >
            {t('Save collection')}
          </Button>
        </FormFooter>
      )}
    >
      <FormGrid columns={2}>
        <FormField label={t('Name')} span={2} required>
          <Input autoFocus value={draft.name} onChange={(event) => setDraft({ ...draft, name: event.target.value })} />
        </FormField>
        <FormField label={t('Description')} span={2}>
          <Input.TextArea rows={4} value={draft.description} onChange={(event) => setDraft({ ...draft, description: event.target.value })} />
        </FormField>
        <KnowledgeScopeField forCollection value={draft.scopeLabel} onChange={(scopeLabel) => setDraft({ ...draft, scopeLabel })} />
      </FormGrid>
      {refusal && <LariAlert tone="error">{refusal}</LariAlert>}

      <Collapse
        ghost
        items={[{
          key: 'advanced',
          label: t('Advanced'),
          children: (
            <>
              <FormGrid columns={2}>
                <FormField
                  label={t('Service that reads the documents')}
                  hint={collection
                    ? t(EMBEDDING_CHANGE_GUARD)
                    : t('Reads the documents and the searches of this collection. Empty uses the server default.')}
                >
                  {collection ? (
                    <Input disabled aria-label={t('Service that reads the documents')} value={collection.embeddingModuleName || t('Server default')} />
                  ) : (
                    <RagEmbeddingModuleSelect
                      aria-label={t('Service that reads the documents')}
                      value={draft.embeddingModuleName}
                      options={chatClients}
                      // The size is only asked for a chosen service, so it does not outlive one.
                      onChange={(embeddingModuleName) => setDraft({
                        ...draft, embeddingModuleName, embeddingDimensions: embeddingModuleName ? draft.embeddingDimensions : null,
                      })}
                      placeholder={t('Service name, e.g. openrouter (empty: server default)')}
                    />
                  )}
                </FormField>
                <FormField
                  label={t('Model of the service')}
                  hint={collection ? undefined : t('Empty uses the model configured on the service.')}
                >
                  <Input
                    aria-label={t('Model of the service')}
                    disabled={Boolean(collection)}
                    placeholder={t('Default of the service')}
                    value={draft.embeddingModel}
                    onChange={(event) => setDraft({ ...draft, embeddingModel: event.target.value })}
                  />
                </FormField>
                {draft.embeddingModuleName && <FormField
                  label={t('Dimensions')}
                  hint={collection ? t('Fixed once the collection exists.') : t('Vector size. Empty uses the size the model returns.')}
                >
                  <Input
                    type="number"
                    min={1}
                    step={1}
                    aria-label={t('Dimensions')}
                    disabled={Boolean(collection)}
                    value={draft.embeddingDimensions ?? ''}
                    onChange={(event) => setDraft({ ...draft, embeddingDimensions: Number(event.target.value) || null })}
                  />
                </FormField>}
                <LariFormToggleField
                  label={t('Availability')}
                  optionLabel={t('Collection active')}
                  checked={draft.isEnabled}
                  onChange={(isEnabled) => setDraft({ ...draft, isEnabled })}
                />
                <LariFormToggleField
                  label={t('Query log')}
                  optionLabel={t('Record the query log')}
                  checked={draft.queryLogEnabled}
                  onChange={(queryLogEnabled) => setDraft({ ...draft, queryLogEnabled })}
                />
                <LariFormToggleField
                  label={t('Search settings')}
                  optionLabel={t('Use its own search settings')}
                  checked={draft.customizeRetrieval}
                  onChange={(next) => { void customize(next); }}
                />
              </FormGrid>
              {draft.customizeRetrieval && !isLoadingSearch && (
                <HybridSearchConfigFields
                  chatClients={chatClients}
                  hydeAvailable={hydeAvailable}
                  value={draft.hybridConfig}
                  onChange={(patch) => setDraft((current) => ({ ...current, hybridConfig: { ...current.hybridConfig, ...patch } }))}
                />
              )}
            </>
          ),
        }]}
      />
    </Modal>
  );
}
