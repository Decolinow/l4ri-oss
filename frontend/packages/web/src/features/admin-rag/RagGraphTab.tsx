import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { t, tn } from '../../i18n';
import { Alert, Button, Card, Col, Descriptions, Flex, Row, Select, Tooltip, Typography } from 'antd';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { GraphEmptyState } from './GraphEmptyState';
import { RagGraphExplorer } from './RagGraphExplorer';
import type { RagCollection, RagCollectionGraph, RagDocumentGraph, RagGraphChunkItem } from '../../types';
import { RAG_GRAPH_DOCUMENT_PAGE_SIZE, RagGraphDocumentList } from './RagGraphDocumentList';
import { RagChunkDrawer } from './RagChunkDrawer';
import { RagGraphLoading } from './RagGraphLoading';
import { stripFixtureMarkers } from './ragDisplay';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';

const CHUNK_PAGE_SIZE = 50;

const KnowledgeIcon = lariIcons.knowledge;

export interface RagGraphSelection {
  collectionId: string;
  documentId: string;
  chunkIndex: number | null;
}

/**
 * The Graph tab of the RAG screen: what a collection holds, side by side in the catalog, the vector store and the graph. Pick a
 * collection, pick a document to see its chunks (from the vector store; they show without a graph) and the entities extracted from it,
 * open a chunk to see its embedding record. The selection lives in the address (`?view=graph&collection=&document=&chunk=`), so a link
 * from an entity of the Entities mode opens the exact chunk. Read-only.
 */
export default function RagGraphTab({
  selection,
  defaultCollectionId,
  onSelectionChange,
  onOpenGraphEntity,
  onError,
}: {
  selection: RagGraphSelection;
  /** The collection the Collections tab had open; used when the address names none. */
  defaultCollectionId?: string;
  /** Writes the selection to the address; `replace` swaps the current entry (a default being filled in) instead of adding one. */
  onSelectionChange: (selection: RagGraphSelection, options?: { replace?: boolean }) => void;
  /** Opens an entity in the Entities mode of this tab. */
  onOpenGraphEntity?: (entityId: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { formatNumber } = useAdminFormatters();

  const [collections, setCollections] = useState<RagCollection[] | null>(null);
  const [failure, setFailure] = useState<unknown>(null);
  const [collectionView, setCollectionView] = useState<RagCollectionGraph | null>(null);
  const [collectionMissing, setCollectionMissing] = useState(false);
  const [isLoadingCollection, setIsLoadingCollection] = useState(false);
  const [documentOffset, setDocumentOffset] = useState(0);
  const [documentView, setDocumentView] = useState<RagDocumentGraph | null>(null);
  const [documentMissing, setDocumentMissing] = useState(false);
  const [isLoadingDocument, setIsLoadingDocument] = useState(false);
  const [isLoadingChunks, setIsLoadingChunks] = useState(false);
  const collectionTicket = useRef(0);
  const documentTicket = useRef(0);

  const loadCollections = useCallback(async () => {
    try {
      setCollections(await requestJson('/api/admin/rag/collections') as RagCollection[]);
      setFailure(null);
    } catch (error) {
      setFailure(error);
    }
  }, [requestJson]);

  useEffect(() => { void loadCollections(); }, [loadCollections]);

  // The collection of the address when the tenant has it, else the one the Collections tab had open, else the first.
  const collectionId = useMemo(() => {
    if (!collections || collections.length === 0) return '';
    const known = (id?: string) => (id && collections.some((collection) => collection.id === id) ? id : '');
    return known(selection.collectionId) || known(defaultCollectionId) || collections[0].id;
  }, [collections, defaultCollectionId, selection.collectionId]);

  // The address names what is shown: a default collection is written back, so a copied link opens the same view.
  useEffect(() => {
    if (collections && collectionId && collectionId !== selection.collectionId) {
      onSelectionChange({ collectionId, documentId: '', chunkIndex: null }, { replace: true });
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [collections, collectionId]);

  useEffect(() => {
    if (!collectionId) {
      setCollectionView(null);
      return;
    }
    const ticket = ++collectionTicket.current;
    setIsLoadingCollection(true);
    setCollectionMissing(false);
    requestJson(`/api/admin/rag/collections/${collectionId}/graph?offset=${documentOffset}&limit=${RAG_GRAPH_DOCUMENT_PAGE_SIZE}`)
      .then((loaded) => {
        if (ticket === collectionTicket.current) setCollectionView(loaded as RagCollectionGraph);
      })
      .catch((error) => {
        if (ticket !== collectionTicket.current) return;
        if ((error as { status?: number } | null)?.status === 404) setCollectionMissing(true);
        else onError(error instanceof Error ? error.message : t('Could not load the collection graph.'));
      })
      .finally(() => {
        if (ticket === collectionTicket.current) setIsLoadingCollection(false);
      });
  }, [collectionId, documentOffset, onError, requestJson]);

  const loadDocument = useCallback(async (documentId: string, chunkOffset: number, append: boolean) => {
    const ticket = ++documentTicket.current;
    if (append) setIsLoadingChunks(true); else { setIsLoadingDocument(true); setDocumentMissing(false); }
    try {
      const loaded = await requestJson(
        `/api/admin/rag/documents/${documentId}/graph?chunkOffset=${chunkOffset}&chunkLimit=${CHUNK_PAGE_SIZE}&entityLimit=25`
      ) as RagDocumentGraph;
      if (ticket !== documentTicket.current) return;
      setDocumentView((current) => (append && current
        ? { ...loaded, chunks: { ...loaded.chunks, offset: 0, items: [...current.chunks.items, ...loaded.chunks.items] } }
        : loaded));
    } catch (error) {
      if (ticket !== documentTicket.current) return;
      if ((error as { status?: number } | null)?.status === 404) setDocumentMissing(true);
      else onError(error instanceof Error ? error.message : t('Could not load the document graph.'));
    } finally {
      if (ticket === documentTicket.current) {
        setIsLoadingDocument(false);
        setIsLoadingChunks(false);
      }
    }
  }, [onError, requestJson]);

  useEffect(() => {
    if (!selection.documentId) {
      documentTicket.current += 1;
      setDocumentView(null);
      setDocumentMissing(false);
      return;
    }
    setDocumentView(null);
    void loadDocument(selection.documentId, 0, false);
  }, [loadDocument, selection.documentId]);

  const select = (next: Partial<RagGraphSelection>) => onSelectionChange({ collectionId, documentId: selection.documentId, chunkIndex: selection.chunkIndex, ...next });

  if (failure) return <LariErrorState error={failure} subject={t('RAG graph')} retry={() => void loadCollections()} />;
  if (collections === null) return <LariLoader variant="page" label={t('Loading collections')} />;
  if (collections.length === 0) {
    return <LariEmptyState description={t('There are no collections yet. Create one on the Collections tab to inspect its chunks and graph here.')} />;
  }

  const summary = collectionView?.summary ?? null;
  const loadedChunks = documentView?.chunks.items.length ?? 0;

  return (
    <Flex vertical gap="large">
      <Flex gap="middle" align="center" wrap>
        <Select
          value={collectionId}
          onChange={(value) => { setDocumentOffset(0); onSelectionChange({ collectionId: value, documentId: '', chunkIndex: null }); }}
          options={collections.map((collection) => ({ value: collection.id, label: stripFixtureMarkers(collection.name) }))}
          aria-label={t('Collection')}
          className="lari-u-min-width-240px"
        />
        {collectionView ? (
          <Typography.Text type="secondary" className="rag-graph-summary">
            <KnowledgeIcon aria-hidden /> {tn(collectionView.documents.total, '{count} document', '{count} documents', { count: formatNumber(collectionView.documents.total) })}
            {summary ? t(', {chunks}, {entities} and {relationships} in the graph', {
              chunks: tn(summary.chunks, '{count} chunk', '{count} chunks', { count: formatNumber(summary.chunks) }),
              entities: tn(summary.entities, '{count} entity', '{count} entities', { count: formatNumber(summary.entities) }),
              relationships: tn(summary.relationships, '{count} relationship', '{count} relationships', { count: formatNumber(summary.relationships) }),
            }) : ''}
          </Typography.Text>
        ) : null}
      </Flex>

      {collectionMissing ? <Alert type="warning" showIcon title={t('This collection does not exist.')} /> : null}
      {collectionView && !collectionView.graphAvailable ? (
        <Alert
          type="info"
          showIcon
          title={t('No graph store is active for this organization.')}
          description={t('The chunks below come from the vector store; entities and related chunks need a graph storage module.')}
        />
      ) : null}
      {collectionView?.graphAvailable && summary && summary.entities === 0 ? (
        <GraphEmptyState documents={summary.documents} chunks={summary.chunks} extractionEnabled={collectionView.extractionEnabled} scope="collection" />
      ) : null}

      {collectionView ? (
        <Row gutter={[24, 24]}>
          <Col xs={24} xxl={9}>
            <Flex vertical gap="small">
              <LariSectionTitle className="lari-u-margin-0">{t('Documents')}</LariSectionTitle>
              <RagGraphDocumentList
                page={collectionView.documents}
                graphAvailable={collectionView.graphAvailable}
                selectedId={selection.documentId}
                loading={isLoadingCollection}
                onSelect={(documentId) => select({ documentId, chunkIndex: null })}
                onPage={setDocumentOffset}
              />
            </Flex>
          </Col>

          <Col xs={24} xxl={15}>
            {isLoadingDocument ? (
              <LariLoader variant="page" label={t('Loading document')} />
            ) : documentMissing ? (
              <Alert type="warning" showIcon title={t('This document does not exist.')} />
            ) : !documentView ? (
              <LariEmptyState description={t('Select a document to see its chunks and the entities extracted from it.')} />
            ) : (
              <Card title={stripFixtureMarkers(documentView.document.title)} extra={<LariStatusTag status={documentView.document.status} />}>
                <Flex vertical gap="large">
                  <Descriptions size="small" column={2}>
                    <Descriptions.Item label={t('Chunks')}>{formatNumber(documentView.document.chunkCount)}</Descriptions.Item>
                    <Descriptions.Item label={t('Entities')}>{formatNumber(documentView.entities.length)}</Descriptions.Item>
                  </Descriptions>
                  {!documentView.document.indexed ? (
                    <Alert type="warning" showIcon title={t('Not indexed')} description={t('The catalog holds no vector chunk ids for this document: its ingestion has not finished or failed.')} />
                  ) : null}
                  {documentView.document.indexed && documentView.graphAvailable && !documentView.graphIndexed ? (
                    <Alert type="info" showIcon title={t('No graph entries for this document')} description={t('The chunks are searchable, but the graph holds nothing for them. Rebuild the graph from the Collections tab.')} />
                  ) : null}

                  {documentView.entities.length > 0 ? <RagGraphExplorer view={documentView} onOpenGraphEntity={onOpenGraphEntity} /> : null}

                  <LariSectionTitle className="lari-u-margin-0">{t('Chunks')}</LariSectionTitle>
                  <LariDataTable<RagGraphChunkItem>
                    layout="table"
                    aria-label={t('Chunks')}
                    items={documentView.chunks.items}
                    getKey={(row) => String(row.index)}
                    itemNoun={t('chunks')}
                    itemNounSingular={t('chunk')}
                    // The chunks come in pages of their own ("Load more chunks"): the list shows every chunk loaded so far.
                    pageSize={Math.max(1, documentView.chunks.items.length)}
                    onSelect={(row) => select({ chunkIndex: row.index })}
                    getRowLabel={(row) => t('chunk {index}', { index: row.index })}
                    emptyState={<LariEmptyState>{documentView.document.indexed ? t('No chunks.') : t('Not indexed')}</LariEmptyState>}
                    columns={[
                      {
                        header: t('Excerpt'),
                        key: 'excerpt',
                        render: (row) => (row.found
                          ? <Tooltip title={row.excerpt}><span className="lari-cell-excerpt">{row.excerpt}</span></Tooltip>
                          : <LariStatusTag status="Not found in the vector store" labels={{ 'Not found in the vector store': t('Not found in the vector store') }} tone="warning" />),
                      },
                      { header: '#', key: 'index', kind: 'number', render: (row) => row.index },
                      { header: t('Section'), key: 'sectionPath', render: (row) => row.sectionPath || '—' },
                      { header: t('Entities'), key: 'entityCount', kind: 'number', render: (row) => row.entityCount },
                    ]}
                  />
                  {documentView.chunks.total > loadedChunks ? (
                    <Button
                      onClick={() => void loadDocument(documentView.document.id, loadedChunks, true)}
                      loading={isLoadingChunks}
                    >
                      {t('Load more chunks ({loaded} of {total})', { loaded: loadedChunks, total: documentView.chunks.total })}
                    </Button>
                  ) : null}
                </Flex>
              </Card>
            )}
          </Col>
        </Row>
      ) : isLoadingCollection ? <RagGraphLoading label={t('Loading collection')} /> : null}

      {selection.documentId && selection.chunkIndex !== null ? (
        <RagChunkDrawer
          documentId={selection.documentId}
          chunkIndex={selection.chunkIndex}
          onClose={() => select({ chunkIndex: null })}
          onOpenChunk={(index) => select({ chunkIndex: index })}
          onOpenGraphEntity={onOpenGraphEntity}
          onError={onError}
        />
      ) : null}
    </Flex>
  );
}
