import React, { useEffect, useState } from 'react';
import { Descriptions, Flex, Tag, Typography } from 'antd';
import { NODE_KIND_LABELS } from './MemoryGraphCanvas';
import { GraphStatusTag } from './GraphStatusTag';
import './memoryGraph.css';
import { LariDrawer } from '../../../design-system/components/LariDrawer';
import { LariAlert } from '../../../design-system/components/LariAlert';
import { useApiRequest } from '../../../hooks/useApiRequest';
import { memoryUrl, nodeUrl } from './memoryGraphApi';
import type { MemoryGraphEvidence, MemoryGraphMemoryDetail, MemoryGraphNode, MemoryGraphNodeDetail } from './memoryGraphTypes';
import { LariLoader } from '../../../design-system/components/LariLoader';
import { LariSectionTitle } from '../../../design-system/components/LariSectionTitle';
import { t } from '../../../i18n';

/**
 * The quote of an evidence item inside the memory text, highlighted by the character offsets the server computed. The text is rendered
 * as React text (never as HTML), so markup in a memory is shown, not run. Offsets outside the text show the quote alone.
 */
export function HighlightedQuote({ content, start, end, quote }: { content?: string | null; start: number; end: number; quote: string }) {
  if (!content || start < 0 || end > content.length || start >= end) {
    return <Typography.Text mark>{quote}</Typography.Text>;
  }
  const from = Math.max(0, start - 60);
  const to = Math.min(content.length, end + 60);
  return (
    <Typography.Paragraph className="lari-memory-graph__quote">
      {from > 0 ? '…' : ''}
      {content.slice(from, start)}
      <mark>{content.slice(start, end)}</mark>
      {content.slice(end, to)}
      {to < content.length ? '…' : ''}
    </Typography.Paragraph>
  );
}

function EvidenceItem({ item, content }: { item: MemoryGraphEvidence; content?: string | null }) {
  return (
    <div className="lari-memory-graph__evidence-item">
      <Flex gap={4} wrap align="center">
        <Tag>{item.category}</Tag>
        {item.relationType ? <Tag>{item.relationType.replaceAll('_', ' ')}</Tag> : null}
        {item.relationPolarity === 'negated' ? <GraphStatusTag text={t('denied')} tone="error" /> : null}
        {item.verified ? <GraphStatusTag text={t('checked')} tone="success" /> : null}
        <Typography.Text type="secondary">{t('confidence {percent}%', { percent: Math.round(item.confidence * 100) })}</Typography.Text>
      </Flex>
      <HighlightedQuote content={content} start={item.start} end={item.end} quote={item.quote} />
    </div>
  );
}

/**
 * What the graph knows about one node: its neighbours and the quotes behind it. Opening a node of another user is audited by the
 * server; the notice says so. The memory text is fetched only when the administrator opens a memory.
 */
export default function MemoryGraphDrawer({
  node,
  userId,
  isOtherUser,
  onClose,
}: {
  node: MemoryGraphNode;
  userId: string;
  isOtherUser: boolean;
  onClose: () => void;
}) {
  const requestJson = useApiRequest();
  const [detail, setDetail] = useState<MemoryGraphNodeDetail | null>(null);
  const [memory, setMemory] = useState<MemoryGraphMemoryDetail | null>(null);
  const [loading, setLoading] = useState(true);
  const [failure, setFailure] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    setFailure(null);
    setDetail(null);
    setMemory(null);
    const run = async () => {
      try {
        if (node.kind === 'entity') {
          const result = await requestJson(nodeUrl(node.id, userId)) as MemoryGraphNodeDetail;
          if (!cancelled) setDetail(result);
        } else if (node.kind === 'memory') {
          const id = node.id.startsWith('memory:') ? node.id.slice('memory:'.length) : node.id;
          const result = await requestJson(memoryUrl(id, userId)) as MemoryGraphMemoryDetail;
          if (!cancelled) setMemory(result);
        }
      } catch (error) {
        if (!cancelled) setFailure(error instanceof Error ? error.message : t('The details could not be loaded.'));
      } finally {
        if (!cancelled) setLoading(false);
      }
    };
    void run();
    return () => { cancelled = true; };
  }, [node, userId, requestJson]);

  return (
    <LariDrawer title={node.label} onClose={onClose} width={520}>
      <Flex vertical gap="middle">
        {isOtherUser && (node.kind === 'entity' || node.kind === 'memory') ? (
          <LariAlert tone="note">{t("You are viewing another user's data. This view is recorded in the audit trail.")}</LariAlert>
        ) : null}
        {loading ? <LariLoader variant="inline" /> : null}
        {failure ? <LariAlert tone="error">{failure}</LariAlert> : null}
        <Descriptions size="small" column={1}>
          <Descriptions.Item label={t('Kind')}>{t(NODE_KIND_LABELS[node.kind] ?? node.kind)}</Descriptions.Item>
          {node.type ? <Descriptions.Item label={t('Type')}>{node.type}</Descriptions.Item> : null}
          {node.mentions != null ? <Descriptions.Item label={t('Mentions')}>{node.mentions}</Descriptions.Item> : null}
          {node.aliases && node.aliases.length > 0 ? <Descriptions.Item label={t('Also written')}>{node.aliases.join(', ')}</Descriptions.Item> : null}
        </Descriptions>
        {detail ? (
          <>
            <LariSectionTitle>{t('Linked to ({count})', { count: detail.totalNeighbours })}</LariSectionTitle>
            {detail.neighbours.map((neighbour) => (
              <div key={`${neighbour.node.id}:${neighbour.via}:${neighbour.polarity}`}>
                {neighbour.direction === 'out' ? '→' : '←'}{' '}
                {neighbour.via.replaceAll('_', ' ')} <strong>{neighbour.node.label}</strong>{' '}
                {neighbour.polarity === 'negated' ? <GraphStatusTag text={t('denied')} tone="error" /> : null}
                <Typography.Text type="secondary">({neighbour.evidenceCount})</Typography.Text>
              </div>
            ))}
            <LariSectionTitle>{t('Evidence ({count})', { count: detail.totalEvidence })}</LariSectionTitle>
            {detail.evidence.map((item, index) => <EvidenceItem key={`${item.memoryId}:${index}`} item={item} />)}
          </>
        ) : null}
        {memory ? (
          <>
            {memory.content ? <Typography.Paragraph>{memory.content}</Typography.Paragraph> : <Typography.Text type="secondary">{t('The memory text cannot be read from this store.')}</Typography.Text>}
            {memory.tags && memory.tags.length > 0 ? <Flex gap={4} wrap>{memory.tags.map((tag) => <Tag key={tag}>{tag}</Tag>)}</Flex> : null}
            {memory.graph ? (
              <>
                <LariSectionTitle>{t('Extracted ({state})', { state: memory.graph.extractionState })}</LariSectionTitle>
                {memory.graph.entities.map((entity) => (
                  <div key={entity.id}>
                    <strong>{entity.name}</strong> <Tag>{entity.type}</Tag>
                    <HighlightedQuote content={memory.content} start={entity.start} end={entity.end} quote={entity.quote} />
                  </div>
                ))}
                {memory.graph.relations.map((relation) => (
                  <div key={relation.id}>
                    {relation.sourceLabel} {relation.type.replaceAll('_', ' ')} {relation.targetLabel}{' '}
                    {relation.polarity === 'negated' ? <GraphStatusTag text={t('denied')} tone="error" /> : null}
                    <HighlightedQuote content={memory.content} start={relation.start} end={relation.end} quote={relation.quote} />
                  </div>
                ))}
              </>
            ) : null}
          </>
        ) : null}
      </Flex>
    </LariDrawer>
  );
}
