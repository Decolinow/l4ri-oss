import React, { useState } from 'react';
import { Button, Flex, Select } from 'antd';
import { t, tn } from '../../i18n';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import {
  LariAdminCard,
  LariAlert,
  LariDataTable as EntityTable,
  LariEmptyState as EmptyState,
  LariTechnicalDetails,
} from '../../design-system/components';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import type { RagDocument, RagDocumentStatus, RagImportResult } from '../../types';
import { RagDocumentWarning } from './RagDocumentWarning';
import { RagChunkDrawer } from './RagChunkDrawer';
import { documentErrorText } from './ragDocumentErrors';
import { stripFixtureMarkers } from './ragDisplay';

/** What the Index column of a document row says: the chunk count, the ingestion progress, or what went wrong. */
function documentIndexDetail(document: RagDocument): string {
  if (document.status === 'Processing') {
    const total = document.chunksTotal ?? 0;
    return total > 0
      ? t('indexing {done} / {total} chunks', { done: document.chunksDone ?? 0, total })
      : t('queued for indexing');
  }
  if (document.status === 'Failed') return t(documentErrorText(document.error));
  return tn(document.chunkCount, '{count} chunk', '{count} chunks', { count: document.chunkCount });
}

function fileOf(document: RagDocument): string {
  const extension = /\.([A-Za-z0-9]+)$/.exec(document.fileName ?? '')?.[1]?.toUpperCase();
  return extension ? `${document.fileName} · ${extension}` : document.fileName;
}

export function RagDocumentsCard({
  collectionId,
  documents,
  readOnly,
  activeDocumentId,
  rejected,
  onDismissRejected,
  onSelect,
  onRetry,
  onRebuildGraph,
  onReload,
  onNotice,
  onError,
}: {
  collectionId: string;
  documents: RagDocument[];
  /** A kept collection: nothing here changes it. */
  readOnly: boolean;
  activeDocumentId?: string;
  /** Files of the last addition that never became a document. */
  rejected: RagImportResult[];
  onDismissRejected: () => void;
  onSelect: (document: RagDocument) => void;
  onRetry: (document: RagDocument) => void;
  onRebuildGraph: (document: RagDocument) => void;
  onReload: () => Promise<void>;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { formatDate } = useAdminFormatters();
  const [status, setStatus] = useState<RagDocumentStatus | ''>('');
  const [check, setCheck] = useState<{ collectionId: string; documentsChecked: number; missing: number } | null>(null);
  const [isChecking, setIsChecking] = useState(false);
  const [passage, setPassage] = useState<{ documentId: string; index: number } | null>(null);

  // Failed documents first; the others keep the order of the server.
  const rows = documents
    .filter((document) => !status || document.status === status)
    .sort((left, right) => Number(right.status === 'Failed') - Number(left.status === 'Failed'));
  const shownCheck = check?.collectionId === collectionId ? check : null;

  const checkIndex = async () => {
    setIsChecking(true);
    onError(null);
    try {
      const answer = await requestJson(`/api/admin/rag/collections/${collectionId}/vectors`) as
        { documentsChecked: number; documentsMissingVectors?: unknown[] };
      setCheck({ collectionId, documentsChecked: answer.documentsChecked, missing: answer.documentsMissingVectors?.length ?? 0 });
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Could not check the index.'));
    } finally {
      setIsChecking(false);
    }
  };

  const rebuildMissing = async () => {
    setIsChecking(true);
    onError(null);
    try {
      const answer = await requestJson(`/api/admin/rag/collections/${collectionId}/reindex?missingOnly=true`, { method: 'POST' }) as
        { failed?: unknown[] };
      const failed = answer.failed?.length ?? 0;
      setCheck(null);
      await onReload();
      onNotice(failed > 0
        ? tn(failed, '{count} document could not be rebuilt.', '{count} documents could not be rebuilt.', { count: failed })
        : t('The missing part of the index is being rebuilt.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Could not rebuild the index.'));
    } finally {
      setIsChecking(false);
    }
  };

  return (
    <LariAdminCard
      className="rag-documents-card"
      title={t('Documents')}
      description={documents.length === 0 ? t('No indexed sources yet.') : tn(documents.length, '{count} document', '{count} documents', { count: documents.length })}
      actions={!readOnly && documents.length > 0 ? (
        <Button loading={isChecking} onClick={() => { void checkIndex(); }}>{t('Check the index')}</Button>
      ) : undefined}
    >
      <Flex vertical gap="small">
        {shownCheck && (shownCheck.missing === 0 ? (
          <LariAlert tone="success">{tn(shownCheck.documentsChecked, 'The index is complete: {count} document checked.', 'The index is complete: {count} documents checked.', { count: shownCheck.documentsChecked })}</LariAlert>
        ) : (
          <LariAlert tone="warning" action={{ label: t('Rebuild what is missing'), onClick: () => { void rebuildMissing(); }, disabled: isChecking }}>
            {tn(shownCheck.missing, '{count} document is missing from the index.', '{count} documents are missing from the index.', { count: shownCheck.missing })}
          </LariAlert>
        ))}
        {rejected.length > 0 && (
          <LariAlert tone="error" onDismiss={onDismissRejected}>
            {rejected.map((result) => (
              <div key={result.fileName}>{t('{name} was not added: {reason}', { name: result.fileName, reason: result.error || t('Failed') })}</div>
            ))}
          </LariAlert>
        )}
        {documents.length > 1 && (
          <Select
            aria-label={t('Filter by status')}
            virtual={false}
            value={status}
            options={[
              { value: '', label: t('All statuses') },
              { value: 'Failed', label: t('With error') },
              { value: 'Processing', label: t('Processing') },
              { value: 'Ready', label: t('Ready') },
            ]}
            onChange={setStatus}
          />
        )}
        <EntityTable
          canCreate={false}
          items={rows}
          getKey={(document) => document.id}
          isActive={(document) => activeDocumentId === document.id}
          onSelect={readOnly ? undefined : onSelect}
          searchPlaceholder={t('Search documents…')}
          searchMinItems={2}
          getSearchText={(document) => `${stripFixtureMarkers(document.title)} ${document.fileName}`}
          emptyState={<EmptyState>{documents.length === 0 ? t('This collection has no documents yet.') : t('No document has this status.')}</EmptyState>}
          columns={[
            { header: t('Document'), kind: 'text', render: (document) => stripFixtureMarkers(document.title) },
            { header: t('File'), kind: 'text', render: fileOf },
            { header: t('Index'), kind: 'text', render: documentIndexDetail },
            {
              header: t('Status'),
              kind: 'status',
              render: (document) => (
                <span onClick={(event) => event.stopPropagation()} onKeyDown={(event) => event.stopPropagation()}>
                  <LariStatusTag status={document.status} />
                  {document.status === 'Ready' && (
                    <RagDocumentWarning
                      warning={document.warning}
                      documentTitle={document.title}
                      rebuilding={document.graphRebuildRunning === true}
                      onRebuildGraph={() => onRebuildGraph(document)}
                    />
                  )}
                  {document.status === 'Ready' && document.chunkCount > 0 && (
                    <Button
                      type="link"
                      size="small"
                      aria-label={t('See what was read in {title}', { title: stripFixtureMarkers(document.title) })}
                      onClick={() => setPassage({ documentId: document.id, index: 0 })}
                    >
                      {t('See what was read')}
                    </Button>
                  )}
                  {document.status === 'Failed' && (
                    <>
                      {!readOnly && (
                        <Button size="small" aria-label={t('Retry {title}', { title: document.title })} onClick={() => onRetry(document)}>
                          {t('Retry')}
                        </Button>
                      )}
                      {document.error && <LariTechnicalDetails>{document.error}</LariTechnicalDetails>}
                    </>
                  )}
                </span>
              ),
            },
            { header: t('Added on'), kind: 'text', render: (document) => formatDate(document.createdAt, 'date') },
          ]}
        />
      </Flex>
      {passage && (
        <RagChunkDrawer
          documentId={passage.documentId}
          chunkIndex={passage.index}
          onClose={() => setPassage(null)}
          onOpenChunk={(index) => setPassage({ ...passage, index })}
          onError={onError}
        />
      )}
    </LariAdminCard>
  );
}
