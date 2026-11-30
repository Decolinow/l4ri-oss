import React from 'react';
import { Col, Flex, Row, Typography } from 'antd';
import { LariSkeleton, useDelayedVisible } from '../../design-system/components/LariLoader';

/** After this long without an answer the loading state says the wait is expected, not a hang. */
export const RAG_GRAPH_SLOW_NOTICE_MS = 3000;

/**
 * The Graph tab while a collection loads: placeholders in the shape of the finished view (the document list and the document pane)
 * instead of a bare text, so the page does not jump when the data arrives. The first load of a collection reads its graph from the
 * database and can take several seconds; once it has lasted a while the state says so.
 */
export function RagGraphLoading({ label = 'Loading collection' }: { label?: string }) {
  const slow = useDelayedVisible(true, RAG_GRAPH_SLOW_NOTICE_MS);
  return (
    <Flex vertical gap="middle" data-testid="rag-graph-loading" role="status" aria-busy="true" aria-live="polite">
      <Row gutter={[24, 24]}>
        <Col xs={24} lg={9}>
          <Flex vertical gap="small">
            <Typography.Title level={5} className="lari-u-margin-0">Documents</Typography.Title>
            <LariSkeleton rows={6} label={`${label}: documents`} />
          </Flex>
        </Col>
        <Col xs={24} lg={15}>
          <LariSkeleton rows={8} label={`${label}: chunks`} />
        </Col>
      </Row>
      <Typography.Text type="secondary">
        {slow
          ? 'Still loading. The first load of a collection reads its graph from the database and can take several seconds; the next ones are fast.'
          : `${label}…`}
      </Typography.Text>
    </Flex>
  );
}
