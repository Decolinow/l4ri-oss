import { chatClientOptions } from '../admin/ChatClientSelect';
import { RagEmbeddingModuleSelect } from './RagEmbeddingModuleSelect';
import type { ModuleStatus } from '../../types';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { ApiRequestError } from '../../services/http/apiError';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useLariConfirm } from '../../design-system/hooks';
import { useRagDocumentPreview } from '../../hooks/useRagDocumentPreview';
import {
  LariAdminCard,
  LariDataTable as EntityTable,
  LariEmptyState as EmptyState,
  LariLoading as LoadingState,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  describeMissingFields,
  LariFormGrid as FormGrid,
  LariFormSelect as FormSelect,
  LariFormSection,
  LariFormToggleField,
  LariCopyChip,
  LariTechnicalDetails,
  LariAlert,
} from '../../design-system/components';
import {
  ChunkingOptions,
  RagCollection,
  RagDocument,
  RagImportResult,
  RagImportSettings,
  RagPolicy,
  RagSearchResult,
  defaultChunkingOptions,
  defaultHybridSearchConfig,
} from '../../types';
import { HybridSearchConfigFields } from './HybridSearchConfigFields';
import { ChunkingOptionsFields } from './ChunkingOptionsFields';
import { RagChunkPreview } from './RagChunkPreview';
import { RagMetadataSuggestions } from './RagMetadataSuggestions';
import { GRAPH_REBUILD_CONFIRMATION, RagDocumentWarning } from './RagDocumentWarning';
import { Button, Flex, Input, Slider, Typography, Upload as AntUpload } from 'antd';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { RAG_DOCUMENT_EXTENSIONS, formatRagScore, hasAllowedExtension, isFixtureTag, ragScoreBarWidth, stripFixtureMarkers, visibleTags } from './ragDisplay';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { FileTextOutlined as FileText, InboxOutlined as DropIcon, LoadingOutlined as Loader2, PlusOutlined as Plus, SaveOutlined as Save, DeleteOutlined as Trash2, UploadOutlined as UploadIcon } from '@ant-design/icons';

const Database = lariIcons.knowledge;
const Search = lariIcons.search;

/** How often the document list is refreshed while a document is Processing (background ingestion). */
const DOCUMENT_POLL_INTERVAL_MS = 3000;

/** What the Index column of a document row says: the chunk count, the ingestion progress, or the failure message. */
function documentIndexDetail(document: RagDocument): string {
  if (document.status === 'Processing') {
    const total = document.chunksTotal ?? 0;
    return total > 0
      ? `indexing ${document.chunksDone ?? 0} / ${total} chunks`
      : 'queued for indexing';
  }
  if (document.status === 'Failed') return document.error || 'Indexing failed';
  return `${document.chunkCount} chunks`;
}

/** The tags of a search hit (stored as one comma separated string), without the bookkeeping tags of seed data. */
function searchResultTags(tags: unknown): string {
  const list = visibleTags(String(tags ?? '').split(',').map((tag) => tag.trim()).filter(Boolean));
  return list.length > 0 ? list.join(', ') : 'no tags';
}

/** The refusal the server raises when the embedding module or model of a collection with documents is changed. */
const EMBEDDING_CHANGE_GUARD = 'The embedding module or model cannot be changed while the collection has documents. Delete the documents or create a new collection and re-index.';

/** The five importance levels under the slider. */
const IMPORTANCE_MARKS = { 1: '1', 2: '2', 3: '3', 4: '4', 5: '5' };

const emptyCollection = {
  name: '',
  description: '',
  embeddingDimensions: 1536,
  embeddingModuleName: null as string | null,
  embeddingModel: '',
  isEnabled: true,
  queryLogEnabled: true,
  customizeRetrieval: false,
  hybridConfig: defaultHybridSearchConfig,
};

const emptyDocument = {
  title: '',
  description: '',
  tags: [] as string[],
  importance: 3,
  content: '',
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
  const [documents, setDocuments] = useState<RagDocument[]>([]);
  const [selectedCollectionId, setSelectedCollectionId] = useState('');
  const [editingCollection, setEditingCollection] =
    useState<RagCollection | null>(null);
  const [collectionDraft, setCollectionDraft] = useState(emptyCollection);
  const [showCollectionEditor, setShowCollectionEditor] = useState(false);
  const [editingDocument, setEditingDocument] =
    useState<RagDocument | null>(null);
  // The right panel shows an empty state until a document is chosen or the admin starts adding knowledge.
  const [composingDocument, setComposingDocument] = useState(false);
  // Bookkeeping tags of seed data stay out of the editor and are saved back unchanged.
  const [hiddenTags, setHiddenTags] = useState<string[]>([]);
  const [documentDraft, setDocumentDraft] = useState(emptyDocument);
  const [file, setFile] = useState<File | null>(null);
  const [previewOptions, setPreviewOptions] = useState<ChunkingOptions>(defaultChunkingOptions);
  const [titleEdited, setTitleEdited] = useState(false);
  const [tagsEdited, setTagsEdited] = useState(false);
  const preview = useRagDocumentPreview();
  const [searchQuery, setSearchQuery] = useState('');
  const [searchResults, setSearchResults] = useState<RagSearchResult[]>([]);
  const [showImportDialog, setShowImportDialog] = useState(false);
  const [importSettings, setImportSettings] = useState<RagImportSettings | null>(null);
  const [importFiles, setImportFiles] = useState<File[]>([]);
  const [importOptions, setImportOptions] = useState(defaultChunkingOptions);
  // RAG policies that define an ingestion chunking default (optional selector).
  const [chunkingPolicies, setChunkingPolicies] = useState<RagPolicy[]>([]);
  const [previewPolicyId, setPreviewPolicyId] = useState('');
  const [importPolicyId, setImportPolicyId] = useState('');
  const [importResults, setImportResults] = useState<RagImportResult[]>([]);
  const [isImporting, setIsImporting] = useState(false);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [isSearching, setIsSearching] = useState(false);
  const [searchHint, setSearchHint] = useState('');

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { confirm } = useLariConfirm();
  const { locale } = useFormatters();
  const bestSearchScore = searchResults.reduce((best, result) => Math.max(best, result.score), 0);

  const loadCollections = useCallback(async () => {
    const data = await requestJson('/api/admin/rag/collections') as RagCollection[];
    setCollections(data);
  }, [requestJson]);

  // Best effort: the selector is optional, so a failure leaves it hidden.
  const loadChunkingPolicies = useCallback(async () => {
    try {
      const data = await requestJson('/api/admin/rag/policies') as RagPolicy[];
      setChunkingPolicies(
        Array.isArray(data) ? data.filter((policy) => Boolean(policy.chunking)) : []
      );
    } catch {
      setChunkingPolicies([]);
    }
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

  // The stored selection can point at a collection that no longer exists
  // (deleted, or never set yet) — derive the effective selection instead of
  // reconciling it back into state from an effect.
  const effectiveSelectedCollectionId = selectedCollectionId
    && collections.some((collection) => collection.id === selectedCollectionId)
    ? selectedCollectionId
    : collections[0]?.id || '';

  useEffect(() => {
    loadDocuments(effectiveSelectedCollectionId).catch((error) => onError(
      error instanceof Error ? error.message : 'Failed to load documents.'
    ));
    setSearchResults([]);
    setComposingDocument(false);
    setEditingDocument(null);
    setDocumentDraft(emptyDocument);
    setFile(null);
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
  useEffect(() => {
    if (!hasProcessingDocument || !effectiveSelectedCollectionId) return undefined;
    const timer = window.setInterval(() => {
      loadDocuments(effectiveSelectedCollectionId).catch(() => undefined);
    }, DOCUMENT_POLL_INTERVAL_MS);
    return () => window.clearInterval(timer);
  }, [hasProcessingDocument, effectiveSelectedCollectionId, loadDocuments]);

  const beginCollection = (collection?: RagCollection) => {
    setEditingCollection(collection || null);
    setCollectionDraft(collection
      ? {
          name: collection.name,
          description: collection.description,
          embeddingDimensions: collection.embeddingDimensions,
          embeddingModuleName: collection.embeddingModuleName ?? null,
          embeddingModel: collection.embeddingModel ?? '',
          isEnabled: collection.isEnabled,
          queryLogEnabled: collection.queryLogEnabled,
          customizeRetrieval: Boolean(collection.hybridConfig),
          hybridConfig: collection.hybridConfig || defaultHybridSearchConfig,
        }
      : emptyCollection);
    setShowCollectionEditor(true);
  };

  const saveCollection = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(
        editingCollection
          ? `/api/admin/rag/collections/${editingCollection.id}`
          : '/api/admin/rag/collections',
        {
          method: editingCollection ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            name: collectionDraft.name,
            description: collectionDraft.description,
            embeddingDimensions: collectionDraft.embeddingDimensions,
            // The module and the model are chosen when the collection is created. An update leaves them out (the server keeps
            // them, and refuses a change while the collection has documents).
            ...(editingCollection ? {} : {
              embeddingModuleName: collectionDraft.embeddingModuleName || null,
              embeddingModel: collectionDraft.embeddingModel.trim() || null,
            }),
            isEnabled: collectionDraft.isEnabled,
            hybridSearch: collectionDraft.customizeRetrieval
              ? collectionDraft.hybridConfig
              : null,
            queryLogEnabled: collectionDraft.queryLogEnabled,
          }),
        }
      ) as RagCollection;
      await loadCollections();
      setSelectedCollectionId(saved.id);
      setShowCollectionEditor(false);
      onNotice(`Collection ${saved.name} saved.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save collection.');
    } finally {
      setIsSaving(false);
    }
  };

  const deleteCollection = async (collection?: RagCollection) => {
    const target = collection || selectedCollection;
    if (!target) return;
    if (!(await confirm(
      `Delete the collection ${target.name} and all of its documents?`
    ))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(
        `/api/admin/rag/collections/${target.id}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error('Could not delete the collection.');
      if (target.id === selectedCollectionId) setSelectedCollectionId('');
      await loadCollections();
      onNotice('Collection and vector index deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete collection.');
    } finally {
      setIsSaving(false);
    }
  };

  const beginDocument = (document?: RagDocument) => {
    setEditingDocument(document || null);
    setComposingDocument(false);
    setHiddenTags((document?.tags ?? []).filter(isFixtureTag));
    setDocumentDraft(document
      ? {
          title: document.title,
          description: document.description,
          tags: visibleTags(document.tags),
          importance: document.importance,
          content: '',
        }
      : emptyDocument);
    setFile(null);
    setPreviewOptions(defaultChunkingOptions);
    setPreviewPolicyId('');
    setTitleEdited(false);
    setTagsEdited(false);
    preview.invalidate();
  };

  // Starts a new source: the empty state gives way to the form.
  const openNewDocument = () => {
    beginDocument();
    setComposingDocument(true);
  };

  const selectFile = (nextFile: File | null) => {
    setFile(nextFile);
    if (nextFile && selectedCollection) {
      loadChunkingPolicies().catch(() => undefined);
      preview.requestPreview(selectedCollection.id, nextFile, previewOptions, previewPolicyId || undefined)
        .catch(() => undefined);
    } else {
      preview.invalidate();
    }
  };

  const refreshPreview = () => {
    if (file && selectedCollection) {
      preview.requestPreview(selectedCollection.id, file, previewOptions, previewPolicyId || undefined)
        .catch(() => undefined);
    }
  };

  // Choosing a policy fills the chunking fields with the policy's values (the
  // admin can still edit them: explicit fields override the policy), then
  // re-previews so the reviewed chunks match what will be indexed.
  const choosePreviewPolicy = (policyId: string) => {
    setPreviewPolicyId(policyId);
    const chosen = chunkingPolicies.find((policy) => policy.id === policyId);
    const nextOptions = chosen?.chunking ?? previewOptions;
    setPreviewOptions(nextOptions);
    if (file && selectedCollection) {
      preview.requestPreview(selectedCollection.id, file, nextOptions, policyId || undefined)
        .catch(() => undefined);
    }
  };

  const changePreviewOptions = (patch: Partial<ChunkingOptions>) => {
    setPreviewOptions({ ...previewOptions, ...patch });
    if (file) {
      preview.markStale();
    }
  };

  // Apply suggestions once, without ever overwriting a field the
  // admin has already typed into manually.
  useEffect(() => {
    if (!preview.preview) return;
    if (!titleEdited && !documentDraft.title.trim()) {
      setDocumentDraft((draft) => ({
        ...draft,
        title: preview.preview!.suggestions.suggestedTitle,
      }));
    }
    if (!tagsEdited
      && documentDraft.tags.length === 0
      && preview.preview.suggestions.suggestedKeywords.length > 0) {
      setDocumentDraft((draft) => ({
        ...draft,
        tags: preview.preview!.suggestions.suggestedKeywords,
      }));
    }
  }, [preview.preview, titleEdited, tagsEdited, documentDraft.title, documentDraft.tags]);

  const applySuggestedTitle = (title: string) => {
    setDocumentDraft((draft) => ({ ...draft, title }));
    setTitleEdited(true);
  };

  const applySuggestedKeywords = (keywords: string[]) => {
    setDocumentDraft((draft) => ({ ...draft, tags: keywords }));
    setTagsEdited(true);
  };

  const ragTagOptions = Array.from(new Set([
    ...documents.flatMap((document) => visibleTags(document.tags)),
    ...(preview.preview?.suggestions.suggestedKeywords || []),
    ...documentDraft.tags,
  ].map((tag) => tag.trim()).filter(Boolean)))
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  const applySuggestedDescription = (description: string) => {
    setDocumentDraft((draft) => ({ ...draft, description }));
  };

  const saveDocument = async () => {
    if (!selectedCollection) return;
    setIsSaving(true);
    onError(null);
    try {
      let saved: RagDocument;
      // `replace` re-adds a document that the collection already holds (same content): the server deletes the old one first.
      // The reviewed preview is consumed by the first attempt, so a replace parses the file again with the same options.
      const submit = async (replace: boolean): Promise<RagDocument> => {
      const query = replace ? '?replace=true' : '';
      if (file && !editingDocument) {
        const body = new FormData();
        body.append('file', file);
        body.append('title', documentDraft.title);
        body.append('description', documentDraft.description);
        body.append('tags', [...documentDraft.tags, ...hiddenTags].join(', '));
        body.append('importance', String(documentDraft.importance));
        if (previewPolicyId) {
          body.append('policyId', previewPolicyId);
        }
        if (preview.preview && preview.status === 'ready') {
          // Reuse the reviewed preview instead of a fresh parse,
          // so indexing can never silently diverge from what was shown.
          if (!replace) body.append('previewId', preview.preview.previewId);
          body.append('strategy', previewOptions.strategy);
          body.append('maxTokensPerChunk', String(previewOptions.maxTokensPerChunk));
          body.append('overlapTokens', String(previewOptions.overlapTokens));
          body.append(
            'semanticBreakpointPercentile',
            String(previewOptions.semanticBreakpointPercentile)
          );
        }
        return await requestJson(
          `/api/admin/rag/collections/${selectedCollection.id}/documents/upload${query}`,
          { method: 'POST', body }
        ) as RagDocument;
      } else {
        return await requestJson(
          editingDocument
            ? `/api/admin/rag/documents/${editingDocument.id}`
            : `/api/admin/rag/collections/${selectedCollection.id}/documents${query}`,
          {
            method: editingDocument ? 'PUT' : 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
              title: documentDraft.title,
              description: documentDraft.description,
              tags: [...documentDraft.tags, ...hiddenTags],
              importance: documentDraft.importance,
              fileName: editingDocument?.fileName || `${documentDraft.title}.txt`,
              contentType: editingDocument?.contentType || 'text/plain',
              content: documentDraft.content || null,
            }),
          }
        ) as RagDocument;
      }
      };
      try {
        saved = await submit(false);
      } catch (error) {
        // Same content already in this collection: the server answers 409 `rag_document_duplicate` naming the existing
        // document and indexed nothing. The draft stays as it is: the admin may still want to change it.
        if (!(error instanceof ApiRequestError) || error.code !== 'rag_document_duplicate' || editingDocument) throw error;
        await loadDocuments(selectedCollection.id);
        const replace = await confirm(
          `Already in this collection: ${error.message} Nothing was indexed again. Replace it with this upload? The existing document keeps its id and is indexed again with the new title, tags and chunking.`,
          { title: 'Replace existing document?', confirmLabel: 'Replace', danger: false }
        );
        if (!replace) {
          onNotice(`Already in this collection. ${error.message} Nothing was indexed again.`);
          return;
        }
        saved = await submit(true);
      }
      await loadDocuments(selectedCollection.id);
      beginDocument(saved);
      onNotice(saved.status === 'Processing'
        ? `${saved.title} queued for indexing.`
        : `${saved.title} indexed into ${saved.chunkCount} chunks.`);
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Failed to index document.';
      if ((message === 'PreviewExpired' || message === 'PreviewMismatch') && file) {
        onError('The preview is out of date. Requesting a new preview — review it before indexing again.');
        preview.requestPreview(selectedCollection.id, file, previewOptions).catch(() => undefined);
      } else {
        onError(message);
      }
    } finally {
      setIsSaving(false);
    }
  };

  const deleteDocument = async (document: RagDocument) => {
    if (!(await confirm(
      `Delete the document "${stripFixtureMarkers(document.title)}"? Its ${document.chunkCount} ${document.chunkCount === 1 ? 'chunk' : 'chunks'} and their vectors are removed from the collection, so the document can no longer be found by a search or an agent. This cannot be undone.`,
      { title: 'Delete document', confirmLabel: 'Delete document' },
    ))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(
        `/api/admin/rag/documents/${document.id}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error('Could not delete the document.');
      await loadDocuments(document.collectionId);
      if (editingDocument?.id === document.id) beginDocument();
      onNotice('Document and chunks removed.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete document.');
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
      onNotice(`${document.title} queued for another attempt.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to retry the document.');
    }
  };

  // Re-extracts only the knowledge graph of a Ready document from its indexed chunks: no embedding cost, extraction tokens are charged.
  const rebuildGraph = async (document: RagDocument) => {
    if (!(await confirm(GRAPH_REBUILD_CONFIRMATION, {
      title: `Rebuild the graph of ${document.title}?`,
      confirmLabel: 'Rebuild graph',
      danger: false,
    }))) return;
    onError(null);
    try {
      await requestJson(
        `/api/admin/rag/documents/${document.id}/rebuild-graph`,
        { method: 'POST' }
      );
      await loadDocuments(document.collectionId);
      onNotice(`Rebuilding the knowledge graph of ${document.title}. The document stays searchable.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to rebuild the knowledge graph.');
    }
  };

  const search = async () => {
    if (!selectedCollection || isSearching) return;
    if (!searchQuery.trim()) {
      setSearchHint('Type a question first to test the search.');
      return;
    }
    setIsSearching(true);
    onError(null);
    try {
      setSearchResults(await requestJson(
        `/api/admin/rag/collections/${selectedCollection.id}/search`,
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ query: searchQuery, limit: 5 }),
        }
      ) as RagSearchResult[]);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to test search.');
    } finally {
      setIsSearching(false);
    }
  };

  const openImportDialog = async () => {
    setImportFiles([]);
    setImportResults([]);
    setImportOptions(defaultChunkingOptions);
    setImportPolicyId('');
    loadChunkingPolicies().catch(() => undefined);
    setShowImportDialog(true);
    try {
      setImportSettings(await requestJson(
        '/api/admin/rag/import-settings'
      ) as RagImportSettings);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to load import settings.');
    }
  };

  // Several dropped files arrive one call at a time, so the list is extended from its latest value.
  const addImportFile = (nextFile: File) => {
    const limit = importSettings?.maxUploadBatchSize || 10;
    setImportFiles((current) => [...current, nextFile].slice(0, limit));
  };

  const importDocuments = async () => {
    if (!selectedCollection) return;
    setIsImporting(true);
    onError(null);
    try {
      const body = new FormData();
      importFiles.forEach((file) => body.append('files', file));
      if (importPolicyId) {
        body.append('policyId', importPolicyId);
      }
      body.append('strategy', importOptions.strategy);
      body.append('maxTokensPerChunk', String(importOptions.maxTokensPerChunk));
      body.append('overlapTokens', String(importOptions.overlapTokens));
      body.append(
        'semanticBreakpointPercentile',
        String(importOptions.semanticBreakpointPercentile)
      );
      const results = await requestJson(
        `/api/admin/rag/collections/${selectedCollection.id}/import`,
        { method: 'POST', body }
      ) as RagImportResult[];
      setImportResults(results);
      await loadDocuments(selectedCollection.id);
      const succeeded = results.filter((result) => result.succeeded).length;
      const failed = results.length - succeeded;
      onNotice(`Imported ${succeeded} of ${results.length} files`
        + (failed > 0 ? ` (${failed} failed).` : '.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to import files.');
    } finally {
      setIsImporting(false);
    }
  };

  // Why the save button is unavailable, shown beside it (an editor never sees a silently disabled button).
  const documentBlockedReason = editingDocument
    ? describeMissingFields([!documentDraft.title.trim() && 'Title'])
    : describeMissingFields([
      !documentDraft.title.trim() && 'Title',
      !file && !documentDraft.content.trim() && 'A file or pasted content',
    ]) ?? (file && preview.status !== 'ready' ? 'Review the chunk preview before indexing.' : undefined);

  if (isLoading) {
    return <LoadingState className="rag-loading" label="Loading knowledge base" />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="RAG" onRetry={loadFailure.retry} />;
  }

  return (
    <>
    <div className="rag-admin-layout">
      <EntityTable
        newLabel="New collection"
        onNew={() => beginCollection()}
        items={collections}
        getKey={(collection) => collection.id}
        isActive={(collection) => collection.id === effectiveSelectedCollectionId}
        onSelect={(collection) => setSelectedCollectionId(collection.id)}
        onEdit={(collection) => beginCollection(collection)}
        onDelete={(collection) => deleteCollection(collection)}
        getRowLabel={(collection) => collection.name}
        searchPlaceholder="Search collections…"
        getSearchText={(collection) => `${stripFixtureMarkers(collection.name)} ${stripFixtureMarkers(collection.description)}`}
        emptyState={
          <EmptyState
            title="Organized knowledge, better answers"
            description="Create collections and add documents with editorial context."
            action={{ label: 'Create collection', onClick: () => beginCollection() }}
          />
        }
        columns={[
          {
            header: 'Collection',
            render: (collection) => (
              <div className="entity-table__title">
                <span className="entity-card__icon"><Database className="lari-u-font-size-16px" /></span>
                <div>
                  <strong>{stripFixtureMarkers(collection.name)}</strong>
                  <small>{stripFixtureMarkers(collection.description) || 'No description'}</small>
                </div>
              </div>
            ),
          },
          {
            header: 'Dimensions',
            kind: 'number',
            render: (collection) => collection.embeddingDimensions,
          },
          {
            header: 'Status',
            render: (collection) => (
              <LariStatusTag status={collection.isEnabled ? 'Enabled' : 'Disabled'} />
            ),
          },
        ]}
      />

      {/* With no collection the list shows the one empty state; the workspace has nothing to say. */}
      <div className="rag-workspace" hidden={collections.length === 0}>
        {!selectedCollection ? (
          collections.length === 0 ? null : <EmptyState
            title="Organized knowledge, better answers"
            description="Create collections and add documents with editorial context."
            action={{ label: 'Create collection', onClick: () => beginCollection() }}
          />
        ) : (
          <>
            <LariAdminCard
              className="rag-collection-card"
              title={stripFixtureMarkers(selectedCollection.name)}
              description={stripFixtureMarkers(selectedCollection.description) || 'No editorial description.'}
              actions={(
                <Flex gap="small" wrap>
                  <Button aria-label="Import" icon={<UploadIcon className="lari-u-font-size-15px" />} onClick={openImportDialog}>
                    Import
                  </Button>
                  <Button onClick={() => beginCollection(selectedCollection)}>
                    Configure
                  </Button>
                </Flex>
              )}
            >
              <LariTechnicalDetails>
                <Flex gap="small" align="center" wrap>
                  <span>Vector store</span>
                  <LariCopyChip value={selectedCollection.vectorStoreName} label="vector store name" />
                </Flex>
              </LariTechnicalDetails>
            </LariAdminCard>

            <LariAdminCard
              className="rag-search-card"
              title="Test search"
              description="Ask a question to see which passages the assistant would retrieve from this collection."
            >
              <Flex gap="small" className="rag-search__row">
                <Input
                  className="rag-search__input"
                  aria-label="Test search question"
                  prefix={<Search className="lari-u-font-size-17px" />}
                  value={searchQuery}
                  allowClear
                  onChange={(event) => {
                    setSearchQuery(event.target.value);
                    setSearchHint('');
                  }}
                  onPressEnter={() => { search().catch(() => undefined); }}
                  placeholder="Test how the tool will find this knowledge"
                />
                <Button type="primary" loading={isSearching} onClick={() => { search().catch(() => undefined); }}>
                  Search
                </Button>
              </Flex>
              {searchHint && <Typography.Text type="secondary" className="rag-search__hint" role="status">{searchHint}</Typography.Text>}
              {searchResults.length > 0 && (
                <div className="rag-results">
                  {searchResults.map((result, index) => (
                    <article key={`${result.metadata.documentId}-${index}`}>
                      <div>
                        <strong>{stripFixtureMarkers(String(result.metadata.title || 'Document'))}</strong>
                        <span className="rag-results__rank">Rank {index + 1}</span>
                      </div>
                      <div className="rag-results__score">
                        <span className="rag-results__score-value">Score {formatRagScore(result.score, locale)}</span>
                        <svg
                          className="rag-results__bar"
                          viewBox="0 0 100 4"
                          preserveAspectRatio="none"
                          role="img"
                          aria-label={`Score relative to the best result: ${ragScoreBarWidth(result.score, bestSearchScore)} out of 100`}
                        >
                          <rect className="rag-results__bar-track" width="100" height="4" rx="2" />
                          <rect className="rag-results__bar-fill" width={ragScoreBarWidth(result.score, bestSearchScore)} height="4" rx="2" />
                        </svg>
                      </div>
                      <p>{result.content}</p>
                      <small>
                        {searchResultTags(result.metadata.tags)} · importance {result.metadata.importance || 3}/5
                      </small>
                    </article>
                  ))}
                </div>
              )}
            </LariAdminCard>

            <div className="rag-workspace-grid">
              <LariAdminCard
                className="rag-documents-card"
                title="Documents"
                description={documents.length === 0 ? 'No indexed sources yet.' : `${documents.length} indexed source${documents.length === 1 ? '' : 's'}`}
                actions={editingDocument ? (
                  <Button icon={<Plus className="lari-u-font-size-15px" />} onClick={openNewDocument}>
                    Add knowledge
                  </Button>
                ) : undefined}
              >
                <EntityTable
                  canCreate={false}
                  items={documents}
                  getKey={(document) => document.id}
                  isActive={(document) => editingDocument?.id === document.id}
                  onSelect={beginDocument}
                  emptyState={<EmptyState>This collection has no documents yet.</EmptyState>}
                  columns={[
                    {
                      header: 'Document',
                      kind: 'text',
                      render: (document) => stripFixtureMarkers(document.title),
                    },
                    {
                      header: 'Index',
                      kind: 'text',
                      render: documentIndexDetail,
                    },
                    {
                      header: 'Status',
                      kind: 'status',
                      render: (document) => (
                        <>
                          <LariStatusTag status={document.status} />
                          {document.status === 'Ready' && (
                            <RagDocumentWarning
                              warning={document.warning}
                              documentTitle={document.title}
                              rebuilding={document.graphRebuildRunning === true}
                              onRebuildGraph={() => { rebuildGraph(document).catch(() => undefined); }}
                            />
                          )}
                          {document.status === 'Failed' && (
                            <Button
                              size="small"
                              aria-label={`Retry ${document.title}`}
                              onClick={(event) => {
                                event.stopPropagation();
                                retryDocument(document).catch(() => undefined);
                              }}
                            >
                              Retry
                            </Button>
                          )}
                        </>
                      ),
                    },
                  ]}
                />
              </LariAdminCard>

              {!editingDocument && !composingDocument ? (
                <LariAdminCard className="rag-document-editor rag-document-editor--idle">
                  <EmptyState
                    title="Select a document or add knowledge"
                    description="Choose a document to edit its metadata, or add a new source to this collection."
                    action={{ label: 'Add knowledge', onClick: openNewDocument }}
                  />
                </LariAdminCard>
              ) : (
              <LariAdminCard
                className="rag-document-editor"
                title={editingDocument ? stripFixtureMarkers(editingDocument.title) : 'Add knowledge'}
                description="Title, description, and tags also factor into relevance."
                actions={editingDocument && (
                  <Button
                    type="text"
                    danger
                    icon={<Trash2 className="lari-u-font-size-15px" />}
                    onClick={() => deleteDocument(editingDocument)}
                    aria-label={`Delete ${editingDocument.title}`}
                  >
                    Delete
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
                  <FormField label="Title">
                    <Input
                      value={documentDraft.title}
                      onChange={(event) => {
                        setDocumentDraft({
                          ...documentDraft,
                          title: event.target.value,
                        });
                        setTitleEdited(true);
                      }}
                      placeholder="E.g.: Refund Policy 2026"
                    />
                  </FormField>
                  <FormField label="Description">
                    <Input.TextArea
                      rows={3}
                      value={documentDraft.description}
                      onChange={(event) => setDocumentDraft({
                        ...documentDraft,
                        description: event.target.value,
                      })}
                      placeholder="Context and scope of this source"
                    />
                  </FormField>
                  <FormField label="Tags">
                    <MultiSelect
                      aria-label="Document tags"
                      placeholder="Select or add tags"
                      searchPlaceholder="Search or add a tag"
                      allowCustomValues
                      options={ragTagOptions}
                      value={documentDraft.tags}
                      onChange={(tags) => {
                        setDocumentDraft({ ...documentDraft, tags });
                        setTagsEdited(true);
                      }}
                    />
                  </FormField>
                  <FormField label={`Importance · ${documentDraft.importance}/5`} hint="How strongly this source is preferred when passages compete.">
                    <Slider
                      className="rag-importance"
                      min={1}
                      max={5}
                      step={1}
                      marks={IMPORTANCE_MARKS}
                      value={documentDraft.importance}
                      ariaLabelForHandle="Importance"
                      onChange={(importance) => setDocumentDraft({
                        ...documentDraft,
                        importance,
                      })}
                    />
                  </FormField>
                </FormGrid>
                {!editingDocument && (
                  <LariFormSection title="Source" description="Upload a file or paste the text.">
                    <FormGrid columns={1}>
                      <FormField
                        label="File"
                        htmlFor="rag-document-file"
                        hint={file?.name || 'PDF, Word, Excel, Markdown, or plain text'}
                      >
                        <AntUpload.Dragger
                          id="rag-document-file"
                          className="rag-dropzone"
                          accept={RAG_DOCUMENT_EXTENSIONS.join(',')}
                          showUploadList={false}
                          beforeUpload={(nextFile: File, droppedFiles: File[]) => {
                            // A dropped file skips the file dialog's type filter, so the type is checked here as well.
                            if (!hasAllowedExtension(nextFile.name, RAG_DOCUMENT_EXTENSIONS)) {
                              onError(`${nextFile.name} is not a supported file type. Use ${RAG_DOCUMENT_EXTENSIONS.join(' ')}.`);
                              return false;
                            }
                            // One file is indexed at a time: of several dropped files the first one is taken.
                            if (nextFile === droppedFiles[0]) selectFile(nextFile);
                            return false;
                          }}
                        >
                          <p className="rag-dropzone__icon"><DropIcon /></p>
                          <p className="rag-dropzone__title">{file ? 'Drop another file to replace it' : 'Drop a file here, or click to choose'}</p>
                        </AntUpload.Dragger>
                      </FormField>
                      <FormField label="Or paste the content">
                        <Input.TextArea
                          rows={7}
                          value={documentDraft.content}
                          disabled={Boolean(file)}
                          onChange={(event) => setDocumentDraft({
                            ...documentDraft,
                            content: event.target.value,
                          })}
                        />
                      </FormField>
                    </FormGrid>
                  </LariFormSection>
                )}
                {!editingDocument && file && (
                  <LariFormSection title="Chunking">
                    {chunkingPolicies.length > 0 && (
                      <FormGrid columns={1}>
                        <FormField label="Chunking policy">
                          <FormSelect
                            aria-label="Chunking policy"
                            value={previewPolicyId}
                            onChange={(event) => choosePreviewPolicy(event.target.value)}
                          >
                            <option value="">No policy (default chunking)</option>
                            {chunkingPolicies.map((policy) => (
                              <option key={policy.id} value={policy.id}>{policy.name}</option>
                            ))}
                          </FormSelect>
                        </FormField>
                      </FormGrid>
                    )}
                    <ChunkingOptionsFields
                      value={previewOptions}
                      onChange={changePreviewOptions}
                    />
                  </LariFormSection>
                )}
                {!editingDocument && file && (
                  <>
                    <RagChunkPreview
                      preview={preview.preview}
                      status={preview.status}
                      error={preview.error}
                      onRetry={refreshPreview}
                    />
                    {preview.preview && (
                      <RagMetadataSuggestions
                        suggestions={preview.preview.suggestions}
                        onApplyTitle={applySuggestedTitle}
                        onApplyKeywords={applySuggestedKeywords}
                        descriptionStatus={preview.descriptionStatus}
                        descriptionError={preview.descriptionError}
                        descriptionMeta={preview.descriptionMeta}
                        onGenerateDescription={() => preview.generateDescription()}
                        onApplyDescription={applySuggestedDescription}
                        onDiscardDescription={preview.discardDescription}
                      />
                    )}
                  </>
                )}
                <FormFooter
                  sticky
                  onCancel={editingDocument ? undefined : () => beginDocument()}
                  blockedReason={documentBlockedReason}
                >
                  {(editingDocument || !documentBlockedReason) && (
                    <Typography.Text type="secondary" className="rag-document-editor__note">
                      {editingDocument
                        ? 'Saving metadata re-indexes all chunks.'
                        : 'The content will be split and embedded automatically.'}
                    </Typography.Text>
                  )}
                  <Button
                    type="primary"
                    icon={isSaving
                      ? <Loader2  className="spin lari-u-font-size-15px" />
                      : <Save className="lari-u-font-size-15px" />}
                    disabled={isSaving || Boolean(documentBlockedReason)}
                    onClick={saveDocument}
                  >
                    {editingDocument ? 'Re-index' : 'Index document'}
                  </Button>
                </FormFooter>
              </LariAdminCard>
              )}
            </div>
          </>
        )}
      </div>

      {showCollectionEditor && (
        <Modal
          title={editingCollection ? 'Configure collection' : 'New collection'}
          subtitle="The vector index is created isolated for this tenant."
          icon={<Database className="lari-u-font-size-18px" />}
          onClose={() => setShowCollectionEditor(false)}
          footer={(
            <FormFooter
              onCancel={() => setShowCollectionEditor(false)}
              blockedReason={describeMissingFields([!collectionDraft.name.trim() && 'Name'])}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2  className="spin lari-u-font-size-15px" /> : <Save className="lari-u-font-size-15px" />}
                disabled={isSaving || !collectionDraft.name.trim()}
                onClick={saveCollection}
              >
                Save collection
              </Button>
            </FormFooter>
          )}
        >
          <FormGrid columns={2}>
            <FormField label="Name" span={2} required>
              <Input
                autoFocus
                value={collectionDraft.name}
                onChange={(event) => setCollectionDraft({
                  ...collectionDraft,
                  name: event.target.value,
                })}
              />
            </FormField>
            <FormField label="Description" span={2}>
              <Input.TextArea
                rows={4}
                value={collectionDraft.description}
                onChange={(event) => setCollectionDraft({
                  ...collectionDraft,
                  description: event.target.value,
                })}
              />
            </FormField>
            <FormField
              label="Embedding module"
              hint={editingCollection
                ? EMBEDDING_CHANGE_GUARD
                : 'The model provider that embeds the documents and the searches of this collection. Empty uses the host default.'}
            >
              {editingCollection ? (
                <Input
                  disabled
                  aria-label="Embedding module"
                  value={editingCollection.embeddingModuleName || 'Host default'}
                />
              ) : (
                <RagEmbeddingModuleSelect
                  aria-label="Embedding module"
                  value={collectionDraft.embeddingModuleName}
                  options={chatClients}
                  onChange={(embeddingModuleName) => setCollectionDraft({ ...collectionDraft, embeddingModuleName })}
                  placeholder="Module name, e.g. openrouter (empty: host default)"
                />
              )}
            </FormField>
            <FormField
              label="Embedding model"
              hint={editingCollection
                ? undefined
                : 'Informational only. The module decides which model embeds.'}
            >
              <Input
                aria-label="Embedding model"
                disabled={Boolean(editingCollection)}
                placeholder="Module default"
                value={editingCollection ? editingCollection.embeddingModel || '' : collectionDraft.embeddingModel}
                onChange={(event) => setCollectionDraft({ ...collectionDraft, embeddingModel: event.target.value })}
              />
            </FormField>
            <FormField
              label="Dimensions"
              hint={editingCollection ? 'Fixed once the collection exists.' : 'Vector size of the embedding model. It must equal the size the module returns.'}
            >
              <Input
                type="number"
                min={1}
                step={1}
                disabled={Boolean(editingCollection)}
                value={collectionDraft.embeddingDimensions}
                onChange={(event) => setCollectionDraft({
                  ...collectionDraft,
                  embeddingDimensions: Number(event.target.value),
                })}
              />
            </FormField>
            <LariFormToggleField
              label="Availability"
              optionLabel="Collection active"
              checked={collectionDraft.isEnabled}
              onChange={(isEnabled) => setCollectionDraft({ ...collectionDraft, isEnabled })}
            />
          </FormGrid>

          <LariFormSection title="Retrieval configuration">
            <FormGrid columns={2}>
              <LariFormToggleField
                label="Query log"
                optionLabel="Record the query log"
                checked={collectionDraft.queryLogEnabled}
                onChange={(queryLogEnabled) => setCollectionDraft({ ...collectionDraft, queryLogEnabled })}
              />
              <LariFormToggleField
                label="Search defaults"
                optionLabel="Override module-derived search defaults"
                checked={collectionDraft.customizeRetrieval}
                onChange={(customizeRetrieval) => setCollectionDraft({ ...collectionDraft, customizeRetrieval })}
              />
            </FormGrid>
            {collectionDraft.customizeRetrieval && (
              <HybridSearchConfigFields
                chatClients={chatClients}
                value={collectionDraft.hybridConfig}
                onChange={(patch) => setCollectionDraft({
                  ...collectionDraft,
                  hybridConfig: { ...collectionDraft.hybridConfig, ...patch },
                })}
              />
            )}
          </LariFormSection>
        </Modal>
      )}

      {showImportDialog && selectedCollection && (
        <Modal
          title="Import documents"
          subtitle={selectedCollection.name}
          icon={<UploadIcon className="lari-u-font-size-18px" />}
          onClose={() => setShowImportDialog(false)}
          wide
          footer={(
            <>
              <Button onClick={() =>
                setShowImportDialog(false)}>
                Close
              </Button>
              <Button
                type="primary"
                icon={isImporting ? <Loader2  className="spin lari-u-font-size-15px" /> : <UploadIcon className="lari-u-font-size-15px" />}
                disabled={isImporting
                  || importFiles.length === 0
                  || importFiles.length > (importSettings?.maxUploadBatchSize || 10)}
                onClick={importDocuments}
              >
                Import {importFiles.length} file{importFiles.length === 1 ? '' : 's'}
              </Button>
            </>
          )}
        >
          <FormGrid columns={1}>
            <FormField
              label="Files"
              htmlFor="rag-import-files"
              hint={importSettings
                ? `Up to ${importSettings.maxUploadBatchSize} files · max ${importSettings.maxFileSizeMb} MB each · ${importSettings.allowedExtensions.join(' ')}`
                : 'Loading import limits…'}
            >
              <AntUpload.Dragger
                id="rag-import-files"
                className="rag-dropzone"
                multiple
                accept={importSettings?.allowedExtensions.join(',')}
                showUploadList={false}
                beforeUpload={(nextFile: File) => {
                  if (!hasAllowedExtension(nextFile.name, importSettings?.allowedExtensions)) {
                    onError(`${nextFile.name} is not a supported file type. Use ${importSettings?.allowedExtensions.join(' ')}.`);
                    return false;
                  }
                  addImportFile(nextFile);
                  return false;
                }}
              >
                <p className="rag-dropzone__icon"><DropIcon /></p>
                <p className="rag-dropzone__title">Drop files here, or click to choose</p>
              </AntUpload.Dragger>
            </FormField>
            {importFiles.length > 0 && (
              <div className="rag-document-list">
                {importFiles.map((file) => (
                  <div key={file.name} className="rag-document">
                    <span><FileText className="lari-u-font-size-16px" /></span>
                    <div>
                      <strong>{file.name}</strong>
                      <small>{(file.size / 1024).toFixed(0)} KB</small>
                    </div>
                    <Button
                      type="text"
                      danger
                      aria-label={`Remove ${file.name}`}
                      icon={<Trash2 className="lari-u-font-size-14px" />}
                      onClick={() => setImportFiles(
                        importFiles.filter((candidate) => candidate.name !== file.name)
                      )}
                    />
                  </div>
                ))}
              </div>
            )}
            {importSettings
              && importFiles.length > importSettings.maxUploadBatchSize && (
              <LariAlert tone="warning">
                Too many files: the limit is {importSettings.maxUploadBatchSize}.
              </LariAlert>
            )}
          </FormGrid>

          <LariFormSection title="Chunking">
            {chunkingPolicies.length > 0 && (
              <FormField label="Chunking policy">
                <FormSelect
                  aria-label="Chunking policy"
                  value={importPolicyId}
                  onChange={(event) => {
                    const policyId = event.target.value;
                    setImportPolicyId(policyId);
                    const chosen = chunkingPolicies.find((policy) => policy.id === policyId);
                    if (chosen?.chunking) setImportOptions(chosen.chunking);
                  }}
                >
                  <option value="">No policy (default chunking)</option>
                  {chunkingPolicies.map((policy) => (
                    <option key={policy.id} value={policy.id}>{policy.name}</option>
                  ))}
                </FormSelect>
              </FormField>
            )}
            <ChunkingOptionsFields
              value={importOptions}
              onChange={(patch) => setImportOptions({ ...importOptions, ...patch })}
            />
          </LariFormSection>

          {importResults.length > 0 && (
            <LariFormSection title="Import results">
            <div className="rag-document-list">
              {importResults.map((result) => (
                <div key={result.fileName} className="rag-document">
                  <span><FileText className="lari-u-font-size-16px" /></span>
                  <div>
                    <strong>{result.fileName}</strong>
                    <small>
                      {result.succeeded
                        ? (result.status === 'Processing'
                          ? 'Queued for indexing'
                          : `${result.chunkCount} chunks indexed`)
                        : result.error || 'Failed'}
                      {result.warning ? ` · ${result.warning}` : ''}
                    </small>
                  </div>
                  <LariStatusTag status={!result.succeeded ? 'Failed' : result.status === 'Processing' ? 'Processing' : 'Ready'} />
                </div>
              ))}
            </div>
            </LariFormSection>
          )}
        </Modal>
      )}
    </div>
    </>
  );
}






