import React, { useCallback, useEffect, useRef, useState } from 'react';
import { t, tn } from '../../i18n';
import { Alert, Button, Descriptions, Flex, Space, Tag, Typography } from 'antd';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { RagChunkDetail } from '../../types';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';

/**
 * One chunk of a document: its text, its embedding record (where the vector lives and how it was made), the entities it mentions and
 * its neighbours. The raw vector is requested only after the explicit button, never loaded with the chunk.
 */
export function RagChunkDrawer({
  documentId,
  chunkIndex,
  onClose,
  onOpenChunk,
  onOpenGraphEntity,
  onError,
}: {
  documentId: string;
  chunkIndex: number;
  onClose: () => void;
  onOpenChunk: (index: number) => void;
  onOpenGraphEntity?: (entityId: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const [chunk, setChunk] = useState<RagChunkDetail | null>(null);
  const [notFound, setNotFound] = useState(false);
  const [isLoading, setIsLoading] = useState(true);
  const [isLoadingVector, setIsLoadingVector] = useState(false);
  const ticket = useRef(0);

  const load = useCallback(async (includeVector: boolean) => {
    const current = ++ticket.current;
    if (includeVector) setIsLoadingVector(true); else setIsLoading(true);
    try {
      const query = includeVector ? '?includeVector=true' : '';
      const loaded = await requestJson(`/api/admin/rag/documents/${documentId}/chunks/${chunkIndex}${query}`) as RagChunkDetail;
      if (current !== ticket.current) return;
      setChunk(loaded);
      setNotFound(false);
    } catch (error) {
      if (current !== ticket.current) return;
      const status = (error as { status?: number } | null)?.status;
      if (status === 404) {
        setNotFound(true);
        setChunk(null);
      } else {
        onError(error instanceof Error ? error.message : t('Could not load the chunk.'));
      }
    } finally {
      if (current === ticket.current) {
        setIsLoading(false);
        setIsLoadingVector(false);
      }
    }
  }, [chunkIndex, documentId, onError, requestJson]);

  useEffect(() => {
    setChunk(null);
    void load(false);
  }, [load]);

  const embedding = chunk?.embedding;
  const location = chunk ? [
    chunk.pageStart != null ? (chunk.pageEnd != null && chunk.pageEnd !== chunk.pageStart ? t('pages {start}-{end}', { start: chunk.pageStart, end: chunk.pageEnd }) : t('page {page}', { page: chunk.pageStart })) : null,
    chunk.charStart != null && chunk.charEnd != null ? t('characters {start}-{end}', { start: chunk.charStart, end: chunk.charEnd }) : null,
  ].filter(Boolean).join(', ') : '';

  return (
    <LariDrawer title={t('Chunk {index}', { index: chunkIndex })} onClose={onClose} width={640}>
      {isLoading && !chunk ? <LariLoader variant="page" label={t('Loading chunk')} /> : null}
      {notFound ? <Alert type="warning" showIcon title={t('This chunk does not exist.')} /> : null}
      {chunk && embedding ? (
        <Flex vertical gap="large">
          <Flex vertical gap="small">
            {chunk.sectionPath ? <Typography.Text type="secondary">{chunk.sectionPath}</Typography.Text> : null}
            {location ? <Typography.Text type="secondary">{location}</Typography.Text> : null}
            <Typography.Paragraph className="lari-u-margin-0 lari-u-pre-wrap">{chunk.text || t('No text.')}</Typography.Paragraph>
          </Flex>

          <Flex vertical gap="small">
            {!embedding.found ? <Alert type="warning" showIcon title={t('Not found in the vector store')} description={t('The catalog lists this chunk, but the vector store holds no point for it. The text above comes from the graph when it has it.')} /> : null}
            {/* Where and how the vector is stored is for the operator: closed until asked for. */}
            <LariTechnicalDetails summary={t('Embedding record')}>
              <Flex vertical gap="small">
                <Descriptions size="small" column={1} bordered>
                  <Descriptions.Item label={t('Vector store')}>{embedding.vectorStoreName}</Descriptions.Item>
                  <Descriptions.Item label={t('Point id')}><LariCopyChip value={embedding.pointId} label={t('point id')} /></Descriptions.Item>
                  <Descriptions.Item label={t('Dimensions')}>{embedding.dimensions}</Descriptions.Item>
                  <Descriptions.Item label={t('Distance')}>{embedding.distance}</Descriptions.Item>
                  <Descriptions.Item label={t('Embedding module')}>{embedding.embeddingModuleName || t('Server default')}</Descriptions.Item>
                  <Descriptions.Item label={t('Embedding model')}>{embedding.embeddingModel || t('Module default')}</Descriptions.Item>
                  <Descriptions.Item label={t('Stored payload keys')}>
                    {embedding.payloadKeys.length > 0
                      ? <LariTechnicalDetails summary={t('{count} keys', { count: embedding.payloadKeys.length })}><Space size={[4, 4]} wrap>{embedding.payloadKeys.map((key) => <Tag key={key}>{key}</Tag>)}</Space></LariTechnicalDetails>
                      : '—'}
                  </Descriptions.Item>
                </Descriptions>
                {embedding.vector ? (
                  <LariCodeBlock label={t('Vector')} code={`[${embedding.vector.join(', ')}]`} />
                ) : embedding.found ? (
                  embedding.dimensions > 4096 ? (
                    <Typography.Text type="secondary">{t('The vector is not shown for more than 4,096 dimensions.')}</Typography.Text>
                  ) : (
                    <Button onClick={() => void load(true)} loading={isLoadingVector}>{t('Show vector')}</Button>
                  )
                ) : null}
              </Flex>
            </LariTechnicalDetails>
          </Flex>

          <Flex vertical gap="small">
            <LariSectionTitle className="lari-u-margin-0">{t('Entities')}</LariSectionTitle>
            {!chunk.graphAvailable ? (
              <Typography.Text type="secondary">{t('No graph store is active, so entities are not available.')}</Typography.Text>
            ) : chunk.entities.length === 0 ? (
              <Typography.Text type="secondary">{t('No entity is mentioned in this chunk.')}</Typography.Text>
            ) : (
              <Space size={[8, 8]} wrap>
                {chunk.entities.map((entity) => (
                  onOpenGraphEntity ? (
                    <Button key={entity.id} size="small" onClick={() => onOpenGraphEntity(entity.id)} aria-label={t('Open {name} in the graph explorer', { name: entity.name })}>
                      {entity.name}{entity.type ? ` (${entity.type})` : ''}
                    </Button>
                  ) : <Tag key={entity.id}>{entity.name}</Tag>
                ))}
              </Space>
            )}
          </Flex>

          <Flex vertical gap="small">
            <LariSectionTitle className="lari-u-margin-0">{t('Neighbours')}</LariSectionTitle>
            <Space wrap>
              {chunk.previous ? <Button onClick={() => onOpenChunk(chunk.previous!.index)}>{t('Previous chunk ({index})', { index: chunk.previous.index })}</Button> : null}
              {chunk.next ? <Button onClick={() => onOpenChunk(chunk.next!.index)}>{t('Next chunk ({index})', { index: chunk.next.index })}</Button> : null}
              {!chunk.previous && !chunk.next ? <Typography.Text type="secondary">{t('This is the only chunk of the document.')}</Typography.Text> : null}
            </Space>
            {chunk.related.length > 0 ? (
              <>
                <Typography.Text strong>{t('Chunks that share entities')}</Typography.Text>
                {chunk.related.map((related) => (
                  <Flex key={`${related.documentId ?? ''}-${related.index}`} gap="small" align="baseline">
                    {related.documentId === documentId || !related.documentId ? (
                      <Button type="link" className="lari-u-padding-0" onClick={() => onOpenChunk(related.index)} aria-label={t('Open chunk {index}', { index: related.index })}>{t('Chunk {index}', { index: related.index })}</Button>
                    ) : (
                      <Typography.Text>{t('Chunk {index} of another document', { index: related.index })}</Typography.Text>
                    )}
                    <Tag>{tn(related.sharedEntities, '{count} shared', '{count} shared', { count: related.sharedEntities })}</Tag>
                    <Typography.Text type="secondary" ellipsis>{related.excerpt}</Typography.Text>
                  </Flex>
                ))}
              </>
            ) : null}
          </Flex>
        </Flex>
      ) : null}
    </LariDrawer>
  );
}
