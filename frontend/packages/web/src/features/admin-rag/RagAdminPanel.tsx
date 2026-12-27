import { t, tn } from '../../i18n';
import { chatClientOptions } from '../admin/ChatClientSelect';
import type { ModuleStatus } from '../../types';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { usePolling } from '../../hooks/usePolling';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTestRows } from '../admin/useTestRows';
import { useLariConfirm } from '../../design-system/hooks';
import {
  LariAdminCard,
  LariDataTable as EntityTable,
  LariEmptyState as EmptyState,
  LariMultiSelect as MultiSelect,
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  describeMissingFields,
  LariFormGrid as FormGrid,
  LariCopyChip,
  LariTechnicalDetails,
} from '../../design-system/components';
import {
  RagCollection,
  RagCollectionKeeper,
  RagDocument,
  RagImportResult,
  RagSourceAccess,
} from '../../types';
import { RagSourceAccessField, RagSourceSettingsCard } from './RagSourceDownload';
import { GRAPH_REBUILD_CONFIRMATION, RagDocumentWarning } from './RagDocumentWarning';
import { RagAddDocumentsDialog } from './RagAddDocumentsDialog';
import { RagCollectionEditor } from './RagCollectionEditor';
import { RagDocumentsCard } from './RagDocumentsCard';
import { RagTestSearchCard } from './RagTestSearchCard';
import { agentsUsing, useListedAgents } from './ragAgents';
import { Button, Collapse, Flex, Input, Slider, Tag, Typography } from 'antd';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { isFixtureTag, collectionTexts, stripFixtureMarkers, visibleTags } from './ragDisplay';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LoadingOutlined as Loader2, PlusOutlined as Plus, SaveOutlined as Save, DeleteOutlined as Trash2 } from '@ant-design/icons';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';

const Database = lariIcons.knowledge;

/** How often the document list is refreshed while a document is Processing (background ingestion). */
const DOCUMENT_POLL_INTERVAL_MS = 3000;

/** The five importance levels under the slider. */
const IMPORTANCE_MARKS = { 1: '1', 2: '2', 3: '3', 4: '4', 5: '5' };

const emptyDocument = {
  title: '',
  description: '',
  tags: [] as string[],
  importance: 3,
  content: '',
  sourceAccess: 'FollowTenant' as RagSourceAccess,
};

export default function RagAdminPanel({
  modules,
  onNotice,
  onError,
  onSelectedCollectionChange,
}: {
  /** Used to offer the enabled model providers where a chat client is chosen. */
  modules?: ModuleStatus[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** Told which collection is open, so the Graph tab of the RAG screen opens on the same one. */
  onSelectedCollectionChange?: (collectionId: string) => void;
}) {
  const chatClients = chatClientOptions(modules);
  const { apiFetch } = useAuth();
  const [collections, setCollections] = useState<RagCollection[]>([]);
  const [keepers, setKeepers] = useState<ReadonlyMap<string, RagCollectionKeeper>>(new Map());
  const [documents, setDocuments] = useState<RagDocument[]>([]);
  const [selectedCollectionId, setSelectedCollectionId] = useState('');
  const [editingCollection, setEditingCollection] =
    useState<RagCollection | null>(null);
  const [showCollectionEditor, setShowCollectionEditor] = useState(false);
  const [editingDocument, setEditingDocument] =
    useState<RagDocument | null>(null);
  const [isAdding, setIsAdding] = useState(false);
  const [rejected, setRejected] = useState<RagImportResult[]>([]);
  // Documents and last change of each collection the person keeps.
  const [contents, setContents] = useState<ReadonlyMap<string, { count: number; changedAt: string }>>(new Map());
  // Bookkeeping tags of seed data stay out of the editor and are saved back unchanged.
  const [hiddenTags, setHiddenTags] = useState<string[]>([]);
  const [documentDraft, setDocumentDraft] = useState(emptyDocument);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { confirm } = useLariConfirm();
  const { formatDate } = useAdminFormatters();
  const agents = useListedAgents();

  const loadCollections = useCallback(async () => {
    const data = await requestJson('/api/admin/rag/collections') as RagCollection[];
    // A host without keepers, or an older server, answers nothing: every collection is then the person's to change.
    const kept = await (requestJson('/api/admin/rag/collections/keepers') as Promise<unknown>).catch(() => []);
    const keeperList = Array.isArray(kept) ? kept as RagCollectionKeeper[] : [];
    setKeepers(new Map(keeperList.map((keeper) => [keeper.collectionId, keeper])));
    setCollections(data);
  }, [requestJson]);

  const loadDocuments = useCallback(async (collectionId: string) => {
    if (!collectionId) {
      setDocuments([]);
      return;
    }
    const data = await requestJson(
      `/api/admin/rag/collections/${collectionId}/documents`
    ) as RagDocument[];
    setDocuments(data);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    loadCollections()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [loadCollections, loadFailure.attempt, loadFailure.fail]);

  // Test collections stay out of the list until tests are shown, like every other settings list.
  const collectionRows = useTestRows(collections, (collection) => [collection.name, collection.description]);

  // The stored selection can point at a collection that no longer exists
  // (deleted, or never set yet) — derive the effective selection instead of
  // reconciling it back into state from an effect.
  const effectiveSelectedCollectionId = selectedCollectionId
    && collections.some((collection) => collection.id === selectedCollectionId)
    ? selectedCollectionId
    : (collectionRows.visible.find((collection) => !keepers.has(collection.id)) ?? collectionRows.visible[0])?.id || '';

  // Best effort, and only for the collections the person keeps: the list says how much each holds and when it last changed.
  useEffect(() => {
    let active = true;
    const load = async () => {
      const entries = await Promise.all(collections.filter((collection) => !keepers.has(collection.id)).map(async (collection) => {
        const list = await (requestJson(`/api/admin/rag/collections/${collection.id}/documents`) as Promise<RagDocument[]>).catch(() => null);
        if (!Array.isArray(list)) return null;
        const changedAt = list.reduce((latest, document) => (document.updatedAt > latest ? document.updatedAt : latest), collection.updatedAt);
        return [collection.id, { count: list.length, changedAt }] as const;
      }));
      if (active) setContents(new Map(entries.filter((entry) => entry !== null)));
    };
    void load();
    return () => { active = false; };
  }, [collections, keepers, requestJson]);

  useEffect(() => {
    loadDocuments(effectiveSelectedCollectionId).catch((error) => onError(
      error instanceof Error ? error.message : t('Failed to load documents.')
    ));
    setIsAdding(false);
    setRejected([]);
    setEditingDocument(null);
    setDocumentDraft(emptyDocument);
  }, [loadDocuments, onError, effectiveSelectedCollectionId]);

  const selectedCollection = useMemo(
    () => collections.find((collection) =>
      collection.id === effectiveSelectedCollectionId) || null,
    [collections, effectiveSelectedCollectionId]
  );

  useEffect(() => {
    if (effectiveSelectedCollectionId) onSelectedCollectionChange?.(effectiveSelectedCollectionId);
  }, [effectiveSelectedCollectionId, onSelectedCollectionChange]);

  // Background ingestion: a Processing document is indexed by the recovery worker, so poll the list while any
  // document is Processing to show chunksDone / chunksTotal and the final Ready or Failed state.
  // The details card shows the list's current row of the open document, so a finished rebuild clears its warning there too.
  const detailDocument = editingDocument ? documents.find((document) => document.id === editingDocument.id) ?? editingDocument : null;

  // A graph rebuild runs in the background on a Ready document, so the list is refreshed while one runs as well.
  const hasProcessingDocument = documents.some((document) => document.status === 'Processing' || document.graphRebuildRunning === true);
  usePolling(
    () => loadDocuments(effectiveSelectedCollectionId).catch(() => undefined),
    hasProcessingDocument && effectiveSelectedCollectionId ? DOCUMENT_POLL_INTERVAL_MS : null,
    { restartOn: effectiveSelectedCollectionId },
  );

  const beginCollection = (collection?: RagCollection) => {
    setEditingCollection(collection || null);
    setShowCollectionEditor(true);
  };

  const collectionSaved = async (saved: RagCollection) => {
    await loadCollections();
    setSelectedCollectionId(saved.id);
    setShowCollectionEditor(false);
    onNotice(t('Collection {name} saved.', { name: saved.name }));
  };

  const deleteCollection = async (collection?: RagCollection) => {
    const target = collection || selectedCollection;
    if (!target) return;
    const held = await (requestJson(`/api/admin/rag/collections/${target.id}/documents`) as Promise<RagDocument[]>).catch(() => null);
    const users = agents ? agentsUsing(agents, target).map((agent) => agent.name) : [];
    const question = [
      t('Delete the collection {name} and all of its documents?', { name: stripFixtureMarkers(target.name) }),
      Array.isArray(held) && tn(held.length, '{count} document is removed.', '{count} documents are removed.', { count: held.length }),
      users.length > 0 && t('These agents can no longer use it: {names}.', { names: users.join(', ') }),
    ].filter(Boolean).join(' ');
    if (!(await confirm(question))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(
        `/api/admin/rag/collections/${target.id}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error(t('Could not delete the collection.'));
      if (target.id === selectedCollectionId) setSelectedCollectionId('');
      await loadCollections();
      onNotice(t('Collection and vector index deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete collection.'));
    } finally {
      setIsSaving(false);
    }
  };

  const beginDocument = (document?: RagDocument) => {
    setEditingDocument(document || null);
    setHiddenTags((document?.tags ?? []).filter(isFixtureTag));
    setDocumentDraft(document
      ? {
          title: document.title,
          description: document.description,
          tags: visibleTags(document.tags),
          importance: document.importance,
          content: '',
          sourceAccess: document.sourceAccess ?? 'FollowTenant',
        }
      : emptyDocument);
  };

  const ragTagOptions = Array.from(new Set([
    ...documents.flatMap((document) => visibleTags(document.tags)),
    ...documentDraft.tags,
  ].map((tag) => tag.trim()).filter(Boolean)))
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  const documentsAdded = async (saved: RagDocument | null, failed: RagImportResult[]) => {
    if (!selectedCollection) return;
    setIsAdding(false);
    setRejected(failed);
    await loadDocuments(selectedCollection.id);
    if (saved) beginDocument(saved);
    await loadCollections();
  };

  // Changing the title, description or tags indexes the document again.
  const saveDocument = async () => {
    if (!selectedCollection || !editingDocument) return;
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(`/api/admin/rag/documents/${editingDocument.id}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          title: documentDraft.title,
          description: documentDraft.description,
          tags: [...documentDraft.tags, ...hiddenTags],
          importance: documentDraft.importance,
          fileName: editingDocument.fileName || `${documentDraft.title}.txt`,
          contentType: editingDocument.contentType || 'text/plain',
          content: documentDraft.content || null,
        }),
      }) as RagDocument;
      await loadDocuments(selectedCollection.id);
      beginDocument(saved);
      onNotice(saved.status === 'Processing'
        ? t('{title} queued for indexing.', { title: saved.title })
        : tn(saved.chunkCount, '{title} indexed into {count} chunk.', '{title} indexed into {count} chunks.', { title: saved.title, count: saved.chunkCount }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to index document.'));
    } finally {
      setIsSaving(false);
    }
  };

  // Takes effect at once, without indexing the document again.
  const changeSourceAccess = async (document: RagDocument, sourceAccess: RagSourceAccess) => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(`/api/admin/rag/documents/${document.id}/source-access`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ sourceAccess }),
      }) as RagDocument;
      setDocuments((current) => current.map((item) => (item.id === saved.id ? saved : item)));
      setDocumentDraft((draft) => ({ ...draft, sourceAccess }));
      onNotice(sourceAccess === 'ReferenceOnly'
        ? t('{title} is now reference only.', { title: saved.title })
        : t('{title} now follows the organization setting.', { title: saved.title }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to change the source download choice.'));
    } finally {
      setIsSaving(false);
    }
  };

  const deleteDocument = async (document: RagDocument) => {
    if (!(await confirm(
      tn(document.chunkCount,
        'Delete the document "{title}"? Its {count} chunk and their vectors are removed from the collection, so the document can no longer be found by a search or an agent. This cannot be undone.',
        'Delete the document "{title}"? Its {count} chunks and their vectors are removed from the collection, so the document can no longer be found by a search or an agent. This cannot be undone.',
        { title: stripFixtureMarkers(document.title), count: document.chunkCount }),
      { title: t('Delete document'), confirmLabel: t('Delete document') },
    ))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(
        `/api/admin/rag/documents/${document.id}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error(t('Could not delete the document.'));
      await loadDocuments(document.collectionId);
      if (editingDocument?.id === document.id) beginDocument();
      onNotice(t('Document and chunks removed.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete document.'));
    } finally {
      setIsSaving(false);
    }
  };

  // A Failed document keeps its content: ask the server to index it again (the row returns to Processing).
  const retryDocument = async (document: RagDocument) => {
    onError(null);
    try {
      await requestJson(
        `/api/admin/rag/documents/${document.id}/retry`,
        { method: 'POST' }
      );
      await loadDocuments(document.collectionId);
      onNotice(t('{title} queued for another attempt.', { title: document.title }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to retry the document.'));
    }
  };

  // Re-extracts only the knowledge graph of a Ready document from its indexed chunks: no embedding cost, extraction tokens are charged.
  const rebuildGraph = async (document: RagDocument) => {
    if (!(await confirm(t(GRAPH_REBUILD_CONFIRMATION), {
      title: t('Rebuild the graph of {title}?', { title: document.title }),
      confirmLabel: t('Rebuild graph'),
      danger: false,
    }))) return;
    onError(null);
    try {
      await requestJson(
        `/api/admin/rag/documents/${document.id}/rebuild-graph`,
        { method: 'POST' }
      );
      await loadDocuments(document.collectionId);
      onNotice(t('Rebuilding the knowledge graph of {title}. The document stays searchable.', { title: document.title }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to rebuild the knowledge graph.'));
    }
  };

  const documentBlockedReason = describeMissingFields([!documentDraft.title.trim() && t('Title')]);

  if (isLoading) {
    return <LariPageSkeleton label={t('Loading knowledge base')} rows={6} card />;
  }

  const selectedKeeper = selectedCollection ? keepers.get(selectedCollection.id) : undefined;
  const titleOf = (collection: RagCollection) => {
    const keeper = keepers.get(collection.id);
    const title = collectionTexts(collection.name, collection.description).title;
    return keeper ? `${title} · ${keeper.name}` : title;
  };

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('RAG')} onRetry={loadFailure.retry} />;
  }

  const ownRows = collectionRows.visible.filter((collection) => !keepers.has(collection.id));
  const automaticRows = collectionRows.visible.filter((collection) => keepers.has(collection.id));
  const searchTextOf = (collection: RagCollection) => `${titleOf(collection)} ${stripFixtureMarkers(collection.name)} ${stripFixtureMarkers(collection.description)}`;
  const nameColumn = {
    header: t('Collection'),
    render: (collection: RagCollection) => (
      <div className="entity-table__title">
        <span className="entity-card__icon"><Database aria-hidden className="lari-u-font-size-16px" /></span>
        <div>
          <strong>{titleOf(collection)}</strong>
          <small>{collectionTexts(collection.name, collection.description).summary || t('No description')}</small>
        </div>
      </div>
    ),
  };

  return (
    <>
    {/* A setting of every collection: above the list, so it is not read as part of the open collection. */}
    <RagSourceSettingsCard onNotice={onNotice} onError={onError} />
    {collectionRows.testSwitch}
    <div className="rag-admin-layout">
      <Flex vertical gap="small">
        <EntityTable
          newLabel={t('New collection')}
          onNew={() => beginCollection()}
          items={ownRows}
          getKey={(collection) => collection.id}
          isActive={(collection) => collection.id === effectiveSelectedCollectionId}
          onSelect={(collection) => setSelectedCollectionId(collection.id)}
          onEdit={(collection) => beginCollection(collection)}
          onDelete={(collection) => deleteCollection(collection)}
          canEdit={(collection) => !keepers.has(collection.id)}
          canDelete={(collection) => !keepers.has(collection.id)}
          getRowLabel={titleOf}
          searchPlaceholder={t('Search collections…')}
          getSearchText={searchTextOf}
          emptyState={
            <EmptyState
              title={t('Organized knowledge, better answers')}
              description={t('Create collections and add documents with editorial context.')}
              action={{ label: t('Create collection'), onClick: () => beginCollection() }}
            />
          }
          columns={[
            nameColumn,
            {
              header: t('Documents'),
              render: (collection) => {
                const held = contents.get(collection.id);
                return held ? tn(held.count, '{count} document', '{count} documents', { count: held.count }) : '—';
              },
            },
            {
              header: t('Last change'),
              render: (collection) => formatDate(contents.get(collection.id)?.changedAt ?? collection.updatedAt, 'date'),
            },
            ...(agents ? [{
              header: t('Used by'),
              render: (collection: RagCollection) => agentsUsing(agents, collection).map((agent) => agent.name).join(', ') || '—',
            }] : []),
            {
              header: t('Status'),
              render: (collection) => (
                <LariStatusTag status={collection.isEnabled ? 'Enabled' : 'Disabled'} />
              ),
            },
          ]}
        />
        {automaticRows.length > 0 && (
          <Collapse
            ghost
            items={[{
              key: 'automatic',
              label: t('Automatic ({count})', { count: automaticRows.length }),
              children: (
                <EntityTable
                  canCreate={false}
                  items={automaticRows}
                  getKey={(collection) => collection.id}
                  isActive={(collection) => collection.id === effectiveSelectedCollectionId}
                  onSelect={(collection) => setSelectedCollectionId(collection.id)}
                  getRowLabel={titleOf}
                  searchPlaceholder={t('Search collections…')}
                  getSearchText={searchTextOf}
                  columns={[nameColumn]}
                />
              ),
            }]}
          />
        )}
      </Flex>

      {/* With no collection the list shows the one empty state; the workspace has nothing to say. */}
      <div className="rag-workspace" hidden={collections.length === 0}>
        {!selectedCollection ? (
          collections.length === 0 ? null : <EmptyState
            title={t('Organized knowledge, better answers')}
            description={t('Create collections and add documents with editorial context.')}
            action={{ label: t('Create collection'), onClick: () => beginCollection() }}
          />
        ) : (
          <>
            <LariAdminCard
              className="rag-collection-card"
              title={titleOf(selectedCollection)}
              description={collectionTexts(selectedCollection.name, selectedCollection.description).summary || t('No editorial description.')}
              actions={selectedKeeper ? (
                <Flex gap="small" wrap align="center">
                  <Tag>{t('Kept automatically')}</Tag>
                  <Typography.Text type="secondary">{t('Read only here: change or delete it where it belongs.')}</Typography.Text>
                  {selectedKeeper.path && <Button type="link" href={selectedKeeper.path}>{t('Open {name}', { name: selectedKeeper.name })}</Button>}
                </Flex>
              ) : (
                <Flex gap="small" wrap>
                  <Button type="primary" icon={<Plus aria-hidden className="lari-u-font-size-15px" />} onClick={() => setIsAdding(true)}>
                    {t('Add documents')}
                  </Button>
                  <Button aria-label={t('Configure {name}', { name: stripFixtureMarkers(selectedCollection.name) })} onClick={() => beginCollection(selectedCollection)}>
                    {t('Configure')}
                  </Button>
                </Flex>
              )}
            >
              <LariTechnicalDetails>
                <Flex gap="small" align="center" wrap>
                  <span>{t('Vector store')}</span>
                  <LariCopyChip value={selectedCollection.vectorStoreName} label={t('vector store name')} />
                </Flex>
              </LariTechnicalDetails>
            </LariAdminCard>

            <RagTestSearchCard
              key={`search-${selectedCollection.id}`}
              collection={selectedCollection}
              tags={ragTagOptions.map((option) => option.value)}
              onError={onError}
            />

            <div className="rag-workspace-grid">
              <RagDocumentsCard
                key={`documents-${selectedCollection.id}`}
                collectionId={selectedCollection.id}
                documents={documents}
                readOnly={Boolean(selectedKeeper)}
                activeDocumentId={editingDocument?.id}
                rejected={rejected}
                onDismissRejected={() => setRejected([])}
                onSelect={beginDocument}
                onRetry={(document) => { retryDocument(document).catch(() => undefined); }}
                onRebuildGraph={(document) => { rebuildGraph(document).catch(() => undefined); }}
                onReload={() => loadDocuments(selectedCollection.id)}
                onNotice={onNotice}
                onError={onError}
              />

              {selectedKeeper ? null : !editingDocument ? (
                <LariAdminCard className="rag-document-editor rag-document-editor--idle">
                  <EmptyState
                    title={t('Select a document')}
                    description={t('Choose a document to edit its title, description and tags.')}
                  />
                </LariAdminCard>
              ) : (
              <LariAdminCard
                className="rag-document-editor"
                title={stripFixtureMarkers(editingDocument.title)}
                description={t('Title, description, and tags also factor into relevance.')}
                actions={(
                  <Button
                    type="text"
                    danger
                    icon={<Trash2 aria-hidden className="lari-u-font-size-15px" />}
                    onClick={() => deleteDocument(editingDocument)}
                    aria-label={t('Delete {title}', { title: editingDocument.title })}
                  >
                    {t('Delete')}
                  </Button>
                )}
              >
                {detailDocument?.status === 'Ready' && detailDocument.warning && (
                  <div className="rag-document-warning-detail" role="status">
                    <RagDocumentWarning
                      warning={detailDocument.warning}
                      documentTitle={detailDocument.title}
                      rebuilding={detailDocument.graphRebuildRunning === true}
                      onRebuildGraph={() => { rebuildGraph(detailDocument).catch(() => undefined); }}
                    />
                  </div>
                )}
                <FormGrid columns={1}>
                  <FormField label={t('Title')}>
                    <Input
                      value={documentDraft.title}
                      onChange={(event) => setDocumentDraft({ ...documentDraft, title: event.target.value })}
                      placeholder={t('E.g.: Refund Policy 2026')}
                    />
                  </FormField>
                  <FormField label={t('Description')}>
                    <Input.TextArea
                      rows={3}
                      value={documentDraft.description}
                      onChange={(event) => setDocumentDraft({
                        ...documentDraft,
                        description: event.target.value,
                      })}
                      placeholder={t('Context and scope of this source')}
                    />
                  </FormField>
                  <FormField label={t('Tags')}>
                    <MultiSelect
                      aria-label={t('Document tags')}
                      placeholder={t('Select or add tags')}
                      searchPlaceholder={t('Search or add a tag')}
                      allowCustomValues
                      options={ragTagOptions}
                      value={documentDraft.tags}
                      onChange={(tags) => setDocumentDraft({ ...documentDraft, tags })}
                    />
                  </FormField>
                  <FormField label={t('Importance · {importance}/5', { importance: documentDraft.importance })} hint={t('How strongly this source is preferred when passages compete.')}>
                    <Slider
                      className="rag-importance"
                      min={1}
                      max={5}
                      step={1}
                      marks={IMPORTANCE_MARKS}
                      value={documentDraft.importance}
                      ariaLabelForHandle={t('Importance')}
                      onChange={(importance) => setDocumentDraft({
                        ...documentDraft,
                        importance,
                      })}
                    />
                  </FormField>
                </FormGrid>
                {detailDocument && (
                  <FormGrid columns={1}>
                    <RagSourceAccessField
                      value={detailDocument.sourceAccess ?? 'FollowTenant'}
                      disabled={isSaving}
                      hint={detailDocument.hasSourceFile === false
                        ? t('No original file is stored for this document, so it cannot be downloaded. Upload the file again to keep it.')
                        : t('Saved as soon as it is changed.')}
                      onChange={(sourceAccess) => { void changeSourceAccess(detailDocument, sourceAccess); }}
                    />
                  </FormGrid>
                )}
                <FormFooter sticky blockedReason={documentBlockedReason}>
                  {detailDocument && (
                    <Typography.Text type="secondary" className="rag-document-editor__note">
                      {tn(detailDocument.chunkCount, 'Saving re-indexes {count} chunk.', 'Saving re-indexes {count} chunks.', { count: detailDocument.chunkCount })}
                    </Typography.Text>
                  )}
                  <Button
                    type="primary"
                    icon={isSaving
                      ? <Loader2 aria-hidden  className="spin lari-u-font-size-15px" />
                      : <Save aria-hidden className="lari-u-font-size-15px" />}
                    disabled={isSaving || Boolean(documentBlockedReason)}
                    onClick={saveDocument}
                  >
                    {t('Re-index')}
                  </Button>
                </FormFooter>
              </LariAdminCard>
              )}
            </div>
          </>
        )}
      </div>

      {showCollectionEditor && (
        <RagCollectionEditor
          collection={editingCollection}
          chatClients={chatClients}
          onClose={() => setShowCollectionEditor(false)}
          onSaved={collectionSaved}
          onError={onError}
        />
      )}

      {isAdding && selectedCollection && (
        <RagAddDocumentsDialog
          collection={selectedCollection}
          documents={documents}
          onClose={() => setIsAdding(false)}
          onAdded={(saved, failed) => { documentsAdded(saved, failed).catch(() => undefined); }}
          onReload={() => loadDocuments(selectedCollection.id)}
          onNotice={onNotice}
          onError={onError}
        />
      )}
    </div>
    </>
  );
}
