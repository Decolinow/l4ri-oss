import React, { useState } from 'react';
import { RagDocumentPreview } from '../../types';
import { RagDocumentPreviewStatus } from '../../hooks/useRagDocumentPreview';
import { Button, Collapse, Descriptions } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFormSection } from '../../design-system/components/LariForm';
import { WarningOutlined as AlertTriangle, LoadingOutlined as Loader2 } from '@ant-design/icons';
import { useFormatters } from '../../hooks/useFormatters';

export function RagChunkPreview({ preview, status, error, onRetry }: {
  preview: RagDocumentPreview | null;
  status: RagDocumentPreviewStatus;
  error: string | null;
  onRetry: () => void;
}) {
  const { formatNumber } = useFormatters();
  const [expandedIndex, setExpandedIndex] = useState<number | null>(null);
  if (status === 'empty') return null;
  if (status === 'parsing') return <div className="rag-chunk-preview" aria-busy="true" aria-label="Parsing document"><Loader2  className="spin lari-u-font-size-15px" /><span>Parsing document…</span></div>;
  if (status === 'error') return <div className="rag-chunk-preview" role="alert"><AlertTriangle className="lari-u-font-size-15px" /><span>{error || 'Failed to preview the document.'}</span><Button aria-label="Retry document preview" onClick={onRetry}>Retry preview</Button></div>;
  if (!preview) return null;
  return (
    <div className="rag-chunk-preview" aria-live="polite">
      {status === 'stale' && <LariAlert tone="warning" action={{ label: 'Refresh preview', onClick: onRetry }}>This preview is out of date. Request a new preview before indexing.</LariAlert>}
      <LariFormSection title="Extracted document">
      <Descriptions className="rag-chunk-preview__stats" bordered size="small" column={2}>
        <Descriptions.Item label="File">{preview.fileName}</Descriptions.Item>
        <Descriptions.Item label="Type">{preview.contentType}</Descriptions.Item>
        <Descriptions.Item label="Size">{(preview.fileSizeBytes / 1024).toFixed(0)} KB</Descriptions.Item>
        <Descriptions.Item label="Characters">{formatNumber(preview.extractedCharacterCount)}</Descriptions.Item>
        <Descriptions.Item label="Estimated tokens">{formatNumber(preview.estimatedTokenCount)}</Descriptions.Item>
        <Descriptions.Item label="Chunks">{preview.chunkCount}</Descriptions.Item>
      </Descriptions>
      {preview.warnings.length > 0 && <LariAlert tone="warning"><ul className="rag-chunk-preview__warnings" aria-label="Preview warnings">{preview.warnings.map((warning) => <li key={warning}>{warning}</li>)}</ul></LariAlert>}
      </LariFormSection>
      <LariFormSection title="Chunk preview">
      <Collapse className="rag-chunk-preview__list" accordion activeKey={expandedIndex == null ? undefined : String(expandedIndex)} onChange={(key) => { const next = Array.isArray(key) ? key[0] : key; setExpandedIndex(next ? Number(next) : null); }} items={preview.chunks.map((chunk) => ({ key: String(chunk.index), label: <span aria-label={`Chunk ${chunk.index + 1}, ${chunk.tokenCount} tokens`}>Chunk {chunk.index + 1} <small>{chunk.tokenCount} tokens{chunk.sectionPath ? ` · ${chunk.sectionPath}` : ''}{chunk.isTruncated ? ' · truncated' : ''}</small></span>, children: <p>{chunk.content}</p> }))} />
      </LariFormSection>
    </div>
  );
}






