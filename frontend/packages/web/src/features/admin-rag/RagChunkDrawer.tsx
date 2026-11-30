import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Alert, Button, Descriptions, Flex, Space, Tag, Typography } from 'antd';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { RagChunkDetail } from '../../types';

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
        onError(error instanceof Error ? error.message : 'Could not load the chunk.');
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
    chunk.pageStart != null ? (chunk.pageEnd != null && chunk.pageEnd !== chunk.pageStart ? `pages ${chunk.pageStart}-${chunk.pageEnd}` : `page ${chunk.pageStart}`) : null,
    chunk.charStart != null && chunk.charEnd != null ? `characters ${chunk.charStart}-${chunk.charEnd}` : null,
  ].filter(Boolean).join(', ') : '';

  return (
    <LariDrawer title={`Chunk ${chunkIndex}`} onClose={onClose} width={640}>
      {isLoading && !chunk ? <LariLoader variant="page" label="Loading chunk" /> : null}
      {notFound ? <Alert type="warning" showIcon title="This chunk does not exist." /> : null}
      {chunk && embedding ? (
        <Flex vertical gap="large">
          <Flex vertical gap="small">
            {chunk.sectionPath ? <Typography.Text type="secondary">{chunk.sectionPath}</Typography.Text> : null}
            {location ? <Typography.Text type="secondary">{location}</Typography.Text> : null}
            <Typography.Paragraph className="lari-u-margin-0 lari-u-pre-wrap">{chunk.text || 'No text.'}</Typography.Paragraph>
          </Flex>

          <Flex vertical gap="small">
            <Typography.Title level={5} className="lari-u-margin-0">Embedding record</Typography.Title>
            {!embedding.found ? <Alert type="warning" showIcon title="Not found in the vector store" description="The catalog lists this chunk, but the vector store holds no point for it. The text above comes from the graph when it has it." /> : null}
            <Descriptions size="small" column={1} bordered>
              <Descriptions.Item label="Vector store">{embedding.vectorStoreName}</Descriptions.Item>
              <Descriptions.Item label="Point id"><LariCopyChip value={embedding.pointId} label="point id" /></Descriptions.Item>
              <Descriptions.Item label="Dimensions">{embedding.dimensions}</Descriptions.Item>
              <Descriptions.Item label="Distance">{embedding.distance}</Descriptions.Item>
              <Descriptions.Item label="Embedding module">{embedding.embeddingModuleName || 'Host default'}</Descriptions.Item>
              <Descriptions.Item label="Embedding model">{embedding.embeddingModel || 'Module default'}</Descriptions.Item>
              <Descriptions.Item label="Stored payload keys">
                {embedding.payloadKeys.length > 0
                  ? <LariTechnicalDetails summary={`${embedding.payloadKeys.length} keys`}><Space size={[4, 4]} wrap>{embedding.payloadKeys.map((key) => <Tag key={key}>{key}</Tag>)}</Space></LariTechnicalDetails>
                  : '—'}
              </Descriptions.Item>
            </Descriptions>
            {embedding.vector ? (
              <LariCodeBlock label="Vector" code={`[${embedding.vector.join(', ')}]`} />
            ) : embedding.found ? (
              embedding.dimensions > 4096 ? (
                <Typography.Text type="secondary">The vector is not shown for more than 4,096 dimensions.</Typography.Text>
              ) : (
                <Button onClick={() => void load(true)} loading={isLoadingVector}>Show vector</Button>
              )
            ) : null}
          </Flex>

          <Flex vertical gap="small">
            <Typography.Title level={5} className="lari-u-margin-0">Entities</Typography.Title>
            {!chunk.graphAvailable ? (
              <Typography.Text type="secondary">No graph store is active, so entities are not available.</Typography.Text>
            ) : chunk.entities.length === 0 ? (
              <Typography.Text type="secondary">No entity is mentioned in this chunk.</Typography.Text>
            ) : (
              <Space size={[8, 8]} wrap>
                {chunk.entities.map((entity) => (
                  onOpenGraphEntity ? (
                    <Button key={entity.id} size="small" onClick={() => onOpenGraphEntity(entity.id)} aria-label={`Open ${entity.name} in the graph explorer`}>
                      {entity.name}{entity.type ? ` (${entity.type})` : ''}
                    </Button>
                  ) : <Tag key={entity.id}>{entity.name}</Tag>
                ))}
              </Space>
            )}
          </Flex>

          <Flex vertical gap="small">
            <Typography.Title level={5} className="lari-u-margin-0">Neighbours</Typography.Title>
            <Space wrap>
              {chunk.previous ? <Button onClick={() => onOpenChunk(chunk.previous!.index)}>Previous chunk ({chunk.previous.index})</Button> : null}
              {chunk.next ? <Button onClick={() => onOpenChunk(chunk.next!.index)}>Next chunk ({chunk.next.index})</Button> : null}
              {!chunk.previous && !chunk.next ? <Typography.Text type="secondary">This is the only chunk of the document.</Typography.Text> : null}
            </Space>
            {chunk.related.length > 0 ? (
              <>
                <Typography.Text strong>Chunks that share entities</Typography.Text>
                {chunk.related.map((related) => (
                  <Flex key={`${related.documentId ?? ''}-${related.index}`} gap="small" align="baseline">
                    {related.documentId === documentId || !related.documentId ? (
                      <Button type="link" className="lari-u-padding-0" onClick={() => onOpenChunk(related.index)} aria-label={`Open chunk ${related.index}`}>Chunk {related.index}</Button>
                    ) : (
                      <Typography.Text>Chunk {related.index} of another document</Typography.Text>
                    )}
                    <Tag>{related.sharedEntities} shared</Tag>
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
