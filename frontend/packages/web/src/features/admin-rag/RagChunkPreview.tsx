import React, { useState } from 'react';
import { t } from '../../i18n';
import { RagDocumentPreview } from '../../types';
import { RagDocumentPreviewStatus } from '../../hooks/useRagDocumentPreview';
import { Button, Collapse, Descriptions } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFormSection } from '../../design-system/components/LariForm';
import { WarningOutlined as AlertTriangle, LoadingOutlined as Loader2 } from '@ant-design/icons';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { formatBytes } from '../admin-status/storageFormat';

export function RagChunkPreview({ preview, status, error, onRetry }: {
  preview: RagDocumentPreview | null;
  status: RagDocumentPreviewStatus;
  error: string | null;
  onRetry: () => void;
}) {
  const { formatNumber } = useAdminFormatters();
  const [expandedIndex, setExpandedIndex] = useState<number | null>(null);
  if (status === 'empty') return null;
  if (status === 'parsing') return <div className="rag-chunk-preview" aria-busy="true" aria-label={t('Parsing document')}><Loader2 aria-hidden  className="spin lari-u-font-size-15px" /><span>{t('Parsing document…')}</span></div>;
  if (status === 'error') return <div className="rag-chunk-preview" role="alert"><AlertTriangle aria-hidden className="lari-u-font-size-15px" /><span>{error || t('Failed to preview the document.')}</span><Button aria-label={t('Retry document preview')} onClick={onRetry}>{t('Retry preview')}</Button></div>;
  if (!preview) return null;
  return (
    <div className="rag-chunk-preview" aria-live="polite">
      {status === 'stale' && <LariAlert tone="warning" action={{ label: t('Refresh preview'), onClick: onRetry }}>{t('This preview is out of date. Request a new preview before indexing.')}</LariAlert>}
      <LariFormSection title={t('Extracted document')}>
      <Descriptions className="rag-chunk-preview__stats" bordered size="small" column={2}>
        <Descriptions.Item label={t('File')}>{preview.fileName}</Descriptions.Item>
        <Descriptions.Item label={t('Type')}>{preview.contentType}</Descriptions.Item>
        <Descriptions.Item label={t('Size')}>{formatBytes(preview.fileSizeBytes, formatNumber)}</Descriptions.Item>
        <Descriptions.Item label={t('Characters')}>{formatNumber(preview.extractedCharacterCount)}</Descriptions.Item>
        <Descriptions.Item label={t('Estimated tokens')}>{formatNumber(preview.estimatedTokenCount)}</Descriptions.Item>
        <Descriptions.Item label={t('Chunks')}>{preview.chunkCount}</Descriptions.Item>
      </Descriptions>
      {preview.warnings.length > 0 && <LariAlert tone="warning"><ul className="rag-chunk-preview__warnings" aria-label={t('Preview warnings')}>{preview.warnings.map((warning) => <li key={warning}>{warning}</li>)}</ul></LariAlert>}
      </LariFormSection>
      <LariFormSection title={t('Chunk preview')}>
      <Collapse className="rag-chunk-preview__list" accordion activeKey={expandedIndex == null ? undefined : String(expandedIndex)} onChange={(key) => { const next = Array.isArray(key) ? key[0] : key; setExpandedIndex(next ? Number(next) : null); }} items={preview.chunks.map((chunk) => ({ key: String(chunk.index), label: <span aria-label={t('Chunk {index}, {count} tokens', { index: chunk.index + 1, count: chunk.tokenCount })}>{t('Chunk {index}', { index: chunk.index + 1 })} <small>{t('{count} tokens', { count: chunk.tokenCount })}{chunk.sectionPath ? ` · ${chunk.sectionPath}` : ''}{chunk.isTruncated ? ` · ${t('truncated')}` : ''}</small></span>, children: <p>{chunk.content}</p> }))} />
      </LariFormSection>
    </div>
  );
}






