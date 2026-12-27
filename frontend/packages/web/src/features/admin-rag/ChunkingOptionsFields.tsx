import React from 'react';
import { t } from '../../i18n';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSelect as FormSelect,
} from '../../design-system/components';
import { ChunkingOptions, ChunkingStrategyKind } from '../../types';
import { Input } from 'antd';

/**
 * Editable form fields for {@link ChunkingOptions}, shared by the RAG policy
 * editor (R6.1) and the batch import dialog (R6.3). Mirrors the backend
 * contract in ChunkingOptions.cs. The strategy takes a full row; the chunk size and the overlap sit side by side, because
 * the overlap only makes sense next to the size. The caller names the section ("Chunking").
 */
export function ChunkingOptionsFields({
  value,
  onChange,
}: {
  value: ChunkingOptions;
  onChange: (patch: Partial<ChunkingOptions>) => void;
}) {
  return (
    <FormGrid columns={2}>
      <FormField label={t('Chunking strategy')} span={2}>
        <FormSelect
          aria-label={t('Chunking strategy')}
          value={value.strategy}
          onChange={(event) => onChange({
            strategy: event.target.value as ChunkingStrategyKind,
          })}
        >
          <option value="MarkdownAware">{t('Markdown aware')}</option>
          <option value="RecursiveCharacter">{t('Recursive character')}</option>
          <option value="SemanticSimilarity">{t('Semantic similarity')}</option>
        </FormSelect>
      </FormField>
      <FormField label={t('Max tokens per chunk')}>
        <Input
          type="number"
          min={1}
          value={value.maxTokensPerChunk}
          onChange={(event) => onChange({
            maxTokensPerChunk: Number(event.target.value),
          })}
        />
      </FormField>
      <FormField label={t('Overlap tokens')} hint={t('Tokens shared between neighboring chunks.')}>
        <Input
          type="number"
          min={0}
          value={value.overlapTokens}
          onChange={(event) => onChange({
            overlapTokens: Number(event.target.value),
          })}
        />
      </FormField>
      {value.strategy === 'SemanticSimilarity' && (
        <FormField label={t('Semantic breakpoint percentile')} hint={t('From 0 to 1.')} span={2}>
          <Input
            type="number"
            min={0}
            max={1}
            step="0.05"
            value={value.semanticBreakpointPercentile}
            onChange={(event) => onChange({
              semanticBreakpointPercentile: Number(event.target.value),
            })}
          />
        </FormField>
      )}
    </FormGrid>
  );
}
