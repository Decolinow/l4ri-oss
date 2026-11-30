import React, { useCallback, useEffect, useRef, useState } from 'react';
import { Alert, Button, Card, Col, Descriptions, Flex, Input, Row, Select, Table, Tag, Tooltip, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { ReloadOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { LariMetricCard } from '../../design-system/components/LariMetricCard';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import { LariTable } from '../../design-system/components/LariTable';
import { LARI_TABLE_SCROLL_PROPS } from '../../design-system/components/LariDataTable';
import { RagEntityNeighborhood } from './RagEntityNeighborhood';
import { GraphEmptyState, GRAPH_DOCS_URL } from './GraphEmptyState';
import type { GraphEntityDetail, GraphEntitySummary, GraphSummary } from './graphLayout';

const PAGE_SIZE = 25;
/** The result list scrolls inside its own box, so 25 rows do not make the page two thousand pixels long. */
const RESULTS_HEIGHT = 440;
/** Rows of a neighbors or sources table before it pages. */
const DETAIL_PAGE_SIZE = 6;
export { GRAPH_DOCS_URL };

interface SearchResponse {
  items: GraphEntitySummary[];
  hasMore: boolean;
}

/**
 * Read-only explorer of the graph store of the tenant (the Entities mode of the RAG Graph tab): search entities by name and type, open one to see its neighbors (the
 * entities mentioned in the same chunks) and the chunks that mention it. Nothing here changes the graph, and the browser only ever
 * sends a name, a type or an entity id: the API builds every query itself.
 */
export default function RagGraphEntities({
  onError,
  entityId,
  onSelectEntity,
  onOpenRagDocument,
}: {
  onError: (message: string | null) => void;
  /** The entity named in the address (`?view=graph&entity=`): its detail opens once the graph has loaded. */
  entityId?: string;
  /** Writes the selected entity to the address (an empty string clears it), so a copied link opens the same entity. */
  onSelectEntity?: (entityId: string) => void;
  /** Opens a source chunk in the Documents mode of the Graph tab; a source the catalog does not know has no link. */
  onOpenRagDocument?: (collectionId: string, documentId: string, chunkIndex?: number) => void;
}) {
  const requestJson = useApiRequest();
  const { formatNumber } = useFormatters();

  const [summary, setSummary] = useState<GraphSummary | null>(null);
  const [failure, setFailure] = useState<unknown>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [text, setText] = useState('');
  const [type, setType] = useState<string | undefined>();
  const [results, setResults] = useState<GraphEntitySummary[]>([]);
  const [hasMore, setHasMore] = useState(false);
  const [isSearching, setIsSearching] = useState(false);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [detail, setDetail] = useState<GraphEntityDetail | null>(null);
  const [isOpening, setIsOpening] = useState(false);

  // The query of the last submitted search: "Load more" pages through that search, never through text typed after it.
  const submitted = useRef<{ query: string; type: string | undefined }>({ query: '', type: undefined });
  // Only the newest search and the newest open apply their response; an older one that returns late is dropped.
  const searchTicket = useRef(0);
  const openTicket = useRef(0);

  /** A new search takes `query` and `searchType`; a page of the current search (`append`) reuses the submitted ones. */
  const search = useCallback(async (append: boolean, offset = 0, query = '', searchType?: string) => {
    if (!append) submitted.current = { query: query.trim(), type: searchType };
    const { query: q, type: t } = submitted.current;
    const ticket = ++searchTicket.current;
    setIsSearching(true);
    try {
      const params = new URLSearchParams({ limit: String(PAGE_SIZE), offset: String(offset) });
      if (q) params.set('q', q);
      if (t) params.set('type', t);
      const page = await requestJson(`/api/admin/graph/entities?${params.toString()}`) as SearchResponse;
      if (ticket !== searchTicket.current) return;
      setResults((current) => (append ? [...current, ...page.items] : page.items));
      setHasMore(page.hasMore === true);
    } catch (error) {
      if (ticket === searchTicket.current) onError(error instanceof Error ? error.message : 'Could not search the graph.');
    } finally {
      if (ticket === searchTicket.current) setIsSearching(false);
    }
  }, [onError, requestJson]);

  const loadSummary = useCallback(async () => {
    setIsLoading(true);
    try {
      setSummary(await requestJson('/api/admin/graph/summary') as GraphSummary);
      setFailure(null);
    } catch (error) {
      setFailure(error);
    } finally {
      setIsLoading(false);
    }
  }, [requestJson]);

  useEffect(() => { void loadSummary(); }, [loadSummary]);

  // Search on mount and when the type changes; typed text applies on Enter or the search button.
  useEffect(() => {
    if (summary && summary.entities > 0) void search(false, 0, submitted.current.query, type);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [summary, type]);

  const open = useCallback(async (id: string) => {
    const ticket = ++openTicket.current;
    setSelectedId(id);
    setIsOpening(true);
    try {
      const loaded = await requestJson(`/api/admin/graph/entities/${encodeURIComponent(id)}`) as GraphEntityDetail;
      if (ticket === openTicket.current) setDetail(loaded);
    } catch (error) {
      if (ticket !== openTicket.current) return;
      setDetail(null);
      onError(error instanceof Error ? error.message : 'Could not open the entity.');
    } finally {
      if (ticket === openTicket.current) setIsOpening(false);
    }
  }, [onError, requestJson]);

  // The entity named in the address opens whenever it changes (a link, a click here, the back button) once the graph holds entities.
  const openedFromAddress = useRef('');
  useEffect(() => {
    if (!summary || summary.entities === 0) return;
    if (!entityId) {
      openedFromAddress.current = '';
      return;
    }
    if (openedFromAddress.current === entityId) return;
    openedFromAddress.current = entityId;
    void open(entityId);
  }, [entityId, summary, open]);

  /** A click selects through the address when the host keeps one, else it opens the entity directly. */
  const choose = useCallback((id: string) => {
    if (onSelectEntity) onSelectEntity(id);
    else void open(id);
  }, [onSelectEntity, open]);

  if (failure) return <LariErrorState error={failure} subject="Graph" retry={() => void loadSummary()} />;
  if (isLoading) return <LariLoader variant="page" label="Loading graph" />;

  if (!summary || summary.entities === 0) {
    return (
      <Flex vertical gap="middle">
        <GraphEmptyState documents={summary?.documents} chunks={summary?.chunks} />
        <Flex justify="center"><Button icon={<ReloadOutlined />} onClick={() => void loadSummary()}>Check again</Button></Flex>
      </Flex>
    );
  }

  return (
    <Flex vertical gap="large">
      <Row gutter={[16, 16]}>
        <Col xs={12} md={6}><LariMetricCard title="Entities" value={formatNumber(summary.entities)} /></Col>
        <Col xs={12} md={6}><LariMetricCard title="Relationships" value={formatNumber(summary.relationships)} /></Col>
        <Col xs={12} md={6}><LariMetricCard title="Documents" value={formatNumber(summary.documents)} /></Col>
        <Col xs={12} md={6}><LariMetricCard title="Chunks" value={formatNumber(summary.chunks)} /></Col>
      </Row>
      <div className="graph-type-chips" role="group" aria-label="Entities by type">
        {summary.entityTypes.map((item) => {
          const isActive = Boolean(item.type) && item.type === type;
          return (
            <Button
              key={item.type || 'none'}
              size="small"
              shape="round"
              type={isActive ? 'primary' : 'default'}
              aria-pressed={isActive}
              disabled={!item.type}
              onClick={() => setType(isActive ? undefined : item.type)}
            >
              {item.type || 'No type'} ({formatNumber(item.count)})
            </Button>
          );
        })}
      </div>

      <Row gutter={[24, 24]}>
        <Col xs={24} lg={10}>
          <Flex vertical gap="middle">
            <div className="graph-search-row">
              <Input.Search
                value={text}
                onChange={(event) => setText(event.target.value)}
                onSearch={(value) => void search(false, 0, value, type)}
                placeholder="Search entities by name"
                aria-label="Search entities by name"
                maxLength={100}
                allowClear
              />
              <Select
                value={type}
                onChange={(value) => setType(value || undefined)}
                options={summary.entityTypes.filter((item) => item.type).map((item) => ({ value: item.type, label: item.type }))}
                placeholder="Any type"
                aria-label="Filter by entity type"
                allowClear
              />
            </div>
            <Table<GraphEntitySummary>
              {...LARI_TABLE_SCROLL_PROPS}
              sticky={false}
              tableLayout="fixed"
              scroll={{ y: RESULTS_HEIGHT }}
              size="small"
              rowKey="id"
              loading={isSearching}
              dataSource={results}
              pagination={false}
              locale={{ emptyText: 'No entity matches this search.' }}
              onRow={(row) => ({
                onClick: () => choose(row.id),
                className: row.id === selectedId ? 'lari-data-table__row--active lari-data-table__row--selectable' : 'lari-data-table__row--selectable',
                tabIndex: 0,
                'aria-selected': row.id === selectedId,
                onKeyDown: (event) => {
                  if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) {
                    event.preventDefault();
                    choose(row.id);
                  }
                },
              })}
              columns={[
                { title: 'Entity', dataIndex: 'name', ellipsis: true, sorter: (a, b) => a.name.localeCompare(b.name) },
                { title: 'Type', dataIndex: 'type', width: 120, render: (value: string) => value || '—', sorter: (a, b) => a.type.localeCompare(b.type) },
                { title: 'Mentions', dataIndex: 'mentions', width: 100, align: 'right', sorter: (a, b) => a.mentions - b.mentions },
              ]}
            />
            {hasMore && (
              <Button onClick={() => void search(true, results.length)} loading={isSearching}>Load more</Button>
            )}
          </Flex>
        </Col>

        <Col xs={24} lg={14}>
          {isOpening ? (
            <LariLoader variant="page" label="Loading entity" />
          ) : !detail ? (
            <LariEmptyState description="Select an entity to see its neighbors and the chunks that mention it." />
          ) : (
            <Card title={detail.entity.name} extra={<Tag>{detail.entity.type || 'No type'}</Tag>}>
              <Flex vertical gap="large">
                <Descriptions size="small" column={2}>
                  <Descriptions.Item label="Mentions">{formatNumber(detail.entity.mentions)}</Descriptions.Item>
                  <Descriptions.Item label="Neighbors">{formatNumber(detail.totalNeighbors)}</Descriptions.Item>
                  <Descriptions.Item label="Normalized name">{detail.entity.normalizedName}</Descriptions.Item>
                  <Descriptions.Item label="Id"><Typography.Text code copyable>{detail.entity.id}</Typography.Text></Descriptions.Item>
                </Descriptions>

                {detail.truncated && (
                  <Alert type="warning" showIcon title="The counts stop at 1000: this entity has more neighbors or chunks than shown." />
                )}

                {detail.neighbors.length > 0 && <RagEntityNeighborhood detail={detail} onSelect={choose} />}

                <Typography.Title level={5} className="lari-u-margin-0">Neighbors</Typography.Title>
                <LariTable<GraphEntityDetail['neighbors'][number]>
                  size="small"
                  rowKey={(row) => row.entity.id}
                  dataSource={detail.neighbors}
                  pagination={{ pageSize: DETAIL_PAGE_SIZE, hideOnSinglePage: true, showSizeChanger: false }}
                  locale={{ emptyText: 'No other entity is mentioned in the same chunks.' }}
                  columns={[
                    {
                      title: 'Entity',
                      key: 'name',
                      sorter: (a, b) => a.entity.name.localeCompare(b.entity.name),
                      render: (_value, row) => (
                        <Button type="link" className="lari-u-padding-0" onClick={() => choose(row.entity.id)} aria-label={`Open ${row.entity.name}`}>{row.entity.name}</Button>
                      ),
                    },
                    { title: 'Type', key: 'type', width: 120, render: (_value, row) => row.entity.type || '—' },
                    { title: 'Shared chunks', dataIndex: 'sharedChunks', width: 130, align: 'right', sorter: (a, b) => a.sharedChunks - b.sharedChunks },
                  ]}
                />
                {detail.totalNeighbors > detail.neighbors.length && (
                  <Alert type="info" showIcon title={`Showing the ${detail.neighbors.length} strongest of ${detail.totalNeighbors} neighbors.`} />
                )}

                <Typography.Title level={5} className="lari-u-margin-0">Sources</Typography.Title>
                <LariTable<GraphEntityDetail['sources'][number]>
                  size="small"
                  rowKey="chunkId"
                  dataSource={detail.sources}
                  pagination={{ pageSize: DETAIL_PAGE_SIZE, hideOnSinglePage: true, showSizeChanger: false }}
                  locale={{ emptyText: 'No chunk mentions this entity.' }}
                  columns={[
                    { title: 'Document', dataIndex: 'documentTitle', width: 180, ellipsis: true, render: (value?: string | null) => value || '—' },
                    { title: 'Chunk', dataIndex: 'chunkIndex', width: 80, align: 'right' },
                    { title: 'Excerpt', dataIndex: 'excerpt', render: (value?: string | null) => value ? <Tooltip title={value}><span className="lari-cell-excerpt">{value}</span></Tooltip> : '—' },
                    ...(onOpenRagDocument ? [{
                      title: 'RAG',
                      key: 'rag',
                      width: 120,
                      render: (_value: unknown, row: GraphEntityDetail['sources'][number]) => (
                        row.collectionId && row.documentId ? (
                          <Button
                            type="link"
                            className="lari-u-padding-0"
                            aria-label={`Open chunk ${row.chunkIndex} of ${row.documentTitle || 'the document'} on the RAG screen`}
                            onClick={() => onOpenRagDocument(row.collectionId!, row.documentId!, row.chunkIndex)}
                          >
                            Open in RAG
                          </Button>
                        ) : '—'
                      ),
                    }] : []),
                  ]}
                />
                {detail.totalSources > detail.sources.length && (
                  <Alert type="info" showIcon title={`Showing ${detail.sources.length} of ${detail.totalSources} chunks.`} />
                )}
              </Flex>
            </Card>
          )}
        </Col>
      </Row>
    </Flex>
  );
}
