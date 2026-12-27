import React from 'react';
import { t } from '../../i18n';
import { Col, Flex, Row, Typography } from 'antd';
import { LariSkeleton, useDelayedVisible } from '../../design-system/components/LariLoader';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';

/** After this long without an answer the loading state says the wait is expected, not a hang. */
export const RAG_GRAPH_SLOW_NOTICE_MS = 3000;

/**
 * The Graph tab while a collection loads: placeholders in the shape of the finished view (the document list and the document pane)
 * instead of a bare text, so the page does not jump when the data arrives. The first load of a collection reads its graph from the
 * database and can take several seconds; once it has lasted a while the state says so.
 */
export function RagGraphLoading({ label = t('Loading collection') }: { label?: string }) {
  const slow = useDelayedVisible(true, RAG_GRAPH_SLOW_NOTICE_MS);
  return (
    <Flex vertical gap="middle" data-testid="rag-graph-loading" role="status" aria-busy="true" aria-live="polite">
      <Row gutter={[24, 24]}>
        <Col xs={24} lg={9}>
          <Flex vertical gap="small">
            <LariSectionTitle className="lari-u-margin-0">{t('Documents')}</LariSectionTitle>
            <LariSkeleton rows={6} label={t('{label}: documents', { label })} />
          </Flex>
        </Col>
        <Col xs={24} lg={15}>
          <LariSkeleton rows={8} label={t('{label}: chunks', { label })} />
        </Col>
      </Row>
      <Typography.Text type="secondary">
        {slow
          ? t('Still loading. The first load of a collection reads its graph from the database and can take several seconds; the next ones are fast.')
          : `${label}…`}
      </Typography.Text>
    </Flex>
  );
}
