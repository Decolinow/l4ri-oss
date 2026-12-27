import React, { useCallback, useEffect, useState } from 'react';
import { Button, Collapse, Input, Slider, Typography, Upload as AntUpload } from 'antd';
import { DeleteOutlined as Trash2, FileTextOutlined as FileText, InboxOutlined as DropIcon, UploadOutlined as UploadIcon } from '@ant-design/icons';
import { t, tn } from '../../i18n';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { ApiRequestError } from '../../services/http/apiError';
import { useLariConfirm } from '../../design-system/hooks';
import { useRagDocumentPreview } from '../../hooks/useRagDocumentPreview';
import {
  LariAlert,
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormGrid as FormGrid,
  LariFormSelect as FormSelect,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  describeMissingFields,
} from '../../design-system/components';
import {
  ChunkingOptions,
  RagCollection,
  RagDocument,
  RagImportResult,
  RagImportSettings,
  RagPolicy,
  RagSourceAccess,
  defaultChunkingOptions,
} from '../../types';
import { formatBytes } from '../admin-status/storageFormat';
import { ChunkingOptionsFields } from './ChunkingOptionsFields';
import { RagChunkPreview } from './RagChunkPreview';
import { RagMetadataSuggestions } from './RagMetadataSuggestions';
import { RagSourceAccessField } from './RagSourceDownload';
import { RAG_DOCUMENT_EXTENSIONS, collectionTexts, hasAllowedExtension, visibleTags } from './ragDisplay';

/** The five importance levels under the slider. */
const IMPORTANCE_MARKS = { 1: '1', 2: '2', 3: '3', 4: '4', 5: '5' };

const emptyDraft = {
  title: '',
  description: '',
  tags: [] as string[],
  importance: 3,
  content: '',
  sourceAccess: 'FollowTenant' as RagSourceAccess,
};

/** The one way documents enter a collection: one file (with its passages previewed), several files at once, or pasted text. */
export function RagAddDocumentsDialog({
  collection,
  documents,
  onClose,
  onAdded,
  onReload,
  onNotice,
  onError,
}: {
  collection: RagCollection;
  documents: RagDocument[];
  onClose: () => void;
  /** Called after something was sent: the saved document when there is one, and the files that did not become one. */
  onAdded: (saved: RagDocument | null, rejected: RagImportResult[]) => void;
  onReload: () => Promise<void>;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const { formatNumber } = useAdminFormatters();
  const preview = useRagDocumentPreview();
  const [files, setFiles] = useState<File[]>([]);
  const [draft, setDraft] = useState(emptyDraft);
  const [titleEdited, setTitleEdited] = useState(false);
  const [tagsEdited, setTagsEdited] = useState(false);
  const [options, setOptions] = useState<ChunkingOptions>(defaultChunkingOptions);
  const [policies, setPolicies] = useState<RagPolicy[]>([]);
  const [policyId, setPolicyId] = useState('');
  const [limits, setLimits] = useState<RagImportSettings | null>(null);
  const [isSaving, setIsSaving] = useState(false);

  const file = files.length === 1 ? files[0] : null;
  const several = files.length > 1;

  useEffect(() => {
    let active = true;
    const load = async () => {
      // Best effort: the policy selector is optional, so a failure leaves it hidden.
      const rules = await (requestJson('/api/admin/rag/policies') as Promise<RagPolicy[]>).catch(() => []);
      if (active && Array.isArray(rules)) setPolicies(rules.filter((policy) => Boolean(policy.chunking)));
      try {
        const data = await requestJson('/api/admin/rag/import-settings') as RagImportSettings;
        if (active) setLimits(data);
      } catch (error) {
        if (active) onError(error instanceof Error ? error.message : t('Failed to load import settings.'));
      }
    };
    void load();
    return () => { active = false; };
    // Loaded once per opening: a new error callback must not ask again.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [requestJson]);

  const requestPreview = useCallback((target: File, chunking: ChunkingOptions, policy: string) => {
    preview.requestPreview(collection.id, target, chunking, policy || undefined).catch(() => undefined);
  }, [collection.id, preview.requestPreview]);

  // One file alone is previewed as soon as it is chosen. Only a change of the files asks again; a change of the chunking
  // fields marks the preview stale instead.
  useEffect(() => {
    if (file) requestPreview(file, options, policyId);
    else preview.invalidate();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [files]);

  // Apply suggestions once, without ever overwriting a field already typed into.
  useEffect(() => {
    const suggestions = preview.preview?.suggestions;
    if (!suggestions || several) return;
    if (!titleEdited && !draft.title.trim() && suggestions.suggestedTitle) {
      setDraft((current) => ({ ...current, title: suggestions.suggestedTitle }));
    }
    if (!tagsEdited && draft.tags.length === 0 && suggestions.suggestedKeywords.length > 0) {
      setDraft((current) => ({ ...current, tags: suggestions.suggestedKeywords }));
    }
  }, [preview.preview, several, titleEdited, tagsEdited, draft.title, draft.tags]);

  const changeOptions = (patch: Partial<ChunkingOptions>) => {
    setOptions({ ...options, ...patch });
    if (file) preview.markStale();
  };

  // A policy fills the chunking fields (still editable), and the preview follows so it matches what will be indexed.
  const choosePolicy = (id: string) => {
    setPolicyId(id);
    const next = policies.find((policy) => policy.id === id)?.chunking ?? options;
    setOptions(next);
    if (file) requestPreview(file, next, id);
  };

  const addFile = (next: File) => {
    // A dropped file skips the file dialog's type filter, so the type is checked here as well.
    if (!hasAllowedExtension(next.name, RAG_DOCUMENT_EXTENSIONS)) {
      onError(t('{name} is not a supported file type. Use {types}.', { name: next.name, types: RAG_DOCUMENT_EXTENSIONS.join(' ') }));
      return;
    }
    setFiles((current) => [...current.filter((item) => item.name !== next.name), next]);
  };

  const appendChunking = (body: FormData) => {
    body.append('strategy', options.strategy);
    body.append('maxTokensPerChunk', String(options.maxTokensPerChunk));
    body.append('overlapTokens', String(options.overlapTokens));
    body.append('semanticBreakpointPercentile', String(options.semanticBreakpointPercentile));
  };

  const importSeveral = async () => {
    const body = new FormData();
    files.forEach((item) => body.append('files', item));
    if (policyId) body.append('policyId', policyId);
    if (draft.sourceAccess === 'ReferenceOnly') body.append('sourceAccess', draft.sourceAccess);
    appendChunking(body);
    const results = await requestJson(`/api/admin/rag/collections/${collection.id}/import`, { method: 'POST', body }) as RagImportResult[];
    const succeeded = results.filter((result) => result.succeeded).length;
    const failed = results.length - succeeded;
    onNotice(failed > 0
      ? t('Imported {succeeded} of {total} files ({failed} failed).', { succeeded, total: results.length, failed })
      : t('Imported {succeeded} of {total} files.', { succeeded, total: results.length }));
    onAdded(null, results.filter((result) => !result.succeeded));
  };

  // `replace` re-adds a document that the collection already holds (same content). The reviewed preview is consumed by the first
  // attempt, so a replace parses the file again with the same options.
  const submitOne = async (replace: boolean): Promise<RagDocument> => {
    const query = replace ? '?replace=true' : '';
    if (!file) {
      return await requestJson(`/api/admin/rag/collections/${collection.id}/documents${query}`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          title: draft.title,
          description: draft.description,
          tags: draft.tags,
          importance: draft.importance,
          fileName: `${draft.title}.txt`,
          contentType: 'text/plain',
          content: draft.content,
          // The same chunking as an upload, so the same text gives the same chunks either way.
          ...options,
          ...(policyId ? { policyId } : {}),
        }),
      }) as RagDocument;
    }

    const body = new FormData();
    body.append('file', file);
    body.append('title', draft.title);
    body.append('description', draft.description);
    body.append('tags', draft.tags.join(', '));
    body.append('importance', String(draft.importance));
    // Only the restriction is sent: replacing a document without it keeps the choice it already has.
    if (draft.sourceAccess === 'ReferenceOnly') body.append('sourceAccess', draft.sourceAccess);
    if (policyId) body.append('policyId', policyId);
    if (preview.preview && preview.status === 'ready') {
      // Reuse the reviewed preview, so indexing can never silently diverge from what was shown.
      if (!replace) body.append('previewId', preview.preview.previewId);
      appendChunking(body);
    }
    return await requestJson(`/api/admin/rag/collections/${collection.id}/documents/upload${query}`, { method: 'POST', body }) as RagDocument;
  };

  const addOne = async () => {
    let saved: RagDocument;
    try {
      saved = await submitOne(false);
    } catch (error) {
      // Same content already in this collection: nothing was indexed, and the draft stays as it is.
      if (!(error instanceof ApiRequestError) || error.code !== 'rag_document_duplicate') throw error;
      await onReload();
      // The document id in the server's sentence means nothing to a person.
      const duplicate = error.message.replace(/ \([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\)/i, '');
      const replace = await confirm(
        t('{duplicate} Nothing was indexed again. Replace it with this upload? The existing document keeps its id and is indexed again with the new title, tags and chunking.', { duplicate }),
        { title: t('Replace existing document?'), confirmLabel: t('Replace'), danger: false }
      );
      if (!replace) {
        onNotice(t('{duplicate} Nothing was indexed again.', { duplicate }));
        return;
      }
      saved = await submitOne(true);
    }
    onNotice(saved.status === 'Processing'
      ? t('{title} queued for indexing.', { title: saved.title })
      : tn(saved.chunkCount, '{title} indexed into {count} chunk.', '{title} indexed into {count} chunks.', { title: saved.title, count: saved.chunkCount }));
    onAdded(saved, []);
  };

  const submit = async () => {
    setIsSaving(true);
    onError(null);
    try {
      if (several) await importSeveral();
      else await addOne();
    } catch (error) {
      const message = error instanceof Error ? error.message : t('Failed to index document.');
      if ((message === 'PreviewExpired' || message === 'PreviewMismatch') && file) {
        onError(t('The preview is out of date. Requesting a new preview — review it before indexing again.'));
        requestPreview(file, options, policyId);
      } else {
        onError(message);
      }
    } finally {
      setIsSaving(false);
    }
  };

  const limit = limits?.maxUploadBatchSize || 10;
  // Some types can be added one at a time but not in a batch.
  const unsupported = several && limits ? files.find((item) => !hasAllowedExtension(item.name, limits.allowedExtensions)) : undefined;
  let blockedReason: string | undefined;
  if (several) {
    if (files.length > limit) blockedReason = t('Too many files: the limit is {limit}.', { limit });
    else if (unsupported) blockedReason = t('{name} can only be added on its own.', { name: unsupported.name });
  } else {
    blockedReason = describeMissingFields([
      !draft.title.trim() && t('Title'),
      !file && !draft.content.trim() && t('A file or pasted content'),
    ]) ?? (file && preview.status !== 'ready' ? t('Review the chunk preview before indexing.') : undefined);
  }

  const tagOptions = Array.from(new Set([
    ...documents.flatMap((document) => visibleTags(document.tags)),
    ...(preview.preview?.suggestions.suggestedKeywords || []),
    ...draft.tags,
  ].map((tag) => tag.trim()).filter(Boolean)))
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  return (
    <Modal
      title={t('Add documents')}
      subtitle={collectionTexts(collection.name, collection.description).title}
      icon={<UploadIcon aria-hidden className="lari-u-font-size-18px" />}
      onClose={onClose}
      wide
      footer={(
        <FormFooter onCancel={onClose} blockedReason={blockedReason}>
          <Button type="primary" loading={isSaving} disabled={isSaving || Boolean(blockedReason)} onClick={() => { void submit(); }}>
            {several ? tn(files.length, 'Add {count} file', 'Add {count} files', { count: files.length }) : t('Index document')}
          </Button>
        </FormFooter>
      )}
    >
      <FormGrid columns={1}>
        <FormField
          label={t('Files')}
          htmlFor="rag-add-files"
          hint={limits
            ? t('Up to {files} files · max {size} MB each · {types}', { files: limits.maxUploadBatchSize, size: limits.maxFileSizeMb, types: limits.allowedExtensions.join(' ') })
            : t('PDF, Word, Excel, Markdown, or plain text')}
        >
          <AntUpload.Dragger
            id="rag-add-files"
            className="rag-dropzone"
            multiple
            // The dialog still filters by type; a dropped file reaches addFile, which says why it was refused.
            accept={{ format: RAG_DOCUMENT_EXTENSIONS.join(','), filter: 'native' }}
            showUploadList={false}
            beforeUpload={(next: File) => {
              addFile(next);
              return false;
            }}
          >
            <p className="rag-dropzone__icon"><DropIcon aria-hidden /></p>
            <p className="rag-dropzone__title">{t('Drop files here, or click to choose')}</p>
          </AntUpload.Dragger>
        </FormField>
        {files.length > 0 && (
          <div className="rag-document-list">
            {files.map((item) => (
              <div key={item.name} className="rag-document">
                <span><FileText aria-hidden className="lari-u-font-size-16px" /></span>
                <div>
                  <strong>{item.name}</strong>
                  <small>{`${(/\.([A-Za-z0-9]+)$/.exec(item.name)?.[1] ?? '').toUpperCase()} · ${formatBytes(item.size, formatNumber)}`}</small>
                </div>
                <Button
                  type="text"
                  danger
                  aria-label={t('Remove {name}', { name: item.name })}
                  icon={<Trash2 aria-hidden className="lari-u-font-size-14px" />}
                  onClick={() => setFiles(files.filter((candidate) => candidate.name !== item.name))}
                />
              </div>
            ))}
          </div>
        )}
        {several && files.length > limit && <LariAlert tone="warning">{t('Too many files: the limit is {limit}.', { limit })}</LariAlert>}
        {files.length === 0 && (
          <FormField label={t('Or paste the content')}>
            <Input.TextArea rows={7} value={draft.content} onChange={(event) => setDraft({ ...draft, content: event.target.value })} />
          </FormField>
        )}
        {!several && (
          <>
            <FormField label={t('Title')}>
              <Input
                value={draft.title}
                placeholder={t('E.g.: Refund Policy 2026')}
                onChange={(event) => {
                  setDraft({ ...draft, title: event.target.value });
                  setTitleEdited(true);
                }}
              />
            </FormField>
            <FormField label={t('Description')}>
              <Input.TextArea
                rows={3}
                value={draft.description}
                placeholder={t('Context and scope of this source')}
                onChange={(event) => setDraft({ ...draft, description: event.target.value })}
              />
            </FormField>
            <FormField label={t('Tags')}>
              <MultiSelect
                aria-label={t('Document tags')}
                placeholder={t('Select or add tags')}
                searchPlaceholder={t('Search or add a tag')}
                allowCustomValues
                options={tagOptions}
                value={draft.tags}
                onChange={(tags) => {
                  setDraft({ ...draft, tags });
                  setTagsEdited(true);
                }}
              />
            </FormField>
            <FormField label={t('Importance · {importance}/5', { importance: draft.importance })} hint={t('How strongly this source is preferred when passages compete.')}>
              <Slider
                className="rag-importance"
                min={1}
                max={5}
                step={1}
                marks={IMPORTANCE_MARKS}
                value={draft.importance}
                ariaLabelForHandle={t('Importance')}
                onChange={(importance) => setDraft({ ...draft, importance })}
              />
            </FormField>
          </>
        )}
        {files.length > 0 && (
          <RagSourceAccessField
            value={draft.sourceAccess}
            hint={t('Reference-only documents are still cited by title.')}
            onChange={(sourceAccess) => setDraft({ ...draft, sourceAccess })}
          />
        )}
      </FormGrid>

      <Collapse
        ghost
        items={[{
          key: 'advanced',
          label: t('Advanced'),
          children: (
            <>
              {policies.length > 0 && (
                <FormField label={t('Chunking policy')}>
                  <FormSelect aria-label={t('Chunking policy')} value={policyId} onChange={(event) => choosePolicy(event.target.value)}>
                    <option value="">{t('No policy (default chunking)')}</option>
                    {policies.map((policy) => <option key={policy.id} value={policy.id}>{policy.name}</option>)}
                  </FormSelect>
                </FormField>
              )}
              <ChunkingOptionsFields value={options} onChange={changeOptions} />
            </>
          ),
        }]}
      />

      {several && (
        <Button onClick={() => requestPreview(files[0], options, policyId)}>{t('Preview the first file')}</Button>
      )}
      {files.length > 0 && (
        <RagChunkPreview
          preview={preview.preview}
          status={preview.status}
          error={preview.error}
          onRetry={() => requestPreview(files[0], options, policyId)}
        />
      )}
      {file && preview.preview && (
        <RagMetadataSuggestions
          suggestions={preview.preview.suggestions}
          onApplyTitle={(title) => {
            setDraft((current) => ({ ...current, title }));
            setTitleEdited(true);
          }}
          onApplyKeywords={(tags) => {
            setDraft((current) => ({ ...current, tags }));
            setTagsEdited(true);
          }}
          descriptionStatus={preview.descriptionStatus}
          descriptionError={preview.descriptionError}
          descriptionMeta={preview.descriptionMeta}
          onGenerateDescription={() => preview.generateDescription()}
          onApplyDescription={(description) => setDraft((current) => ({ ...current, description }))}
          onDiscardDescription={preview.discardDescription}
        />
      )}
      {!several && !blockedReason && <Typography.Text type="secondary">{t('The content will be split and embedded automatically.')}</Typography.Text>}
    </Modal>
  );
}
