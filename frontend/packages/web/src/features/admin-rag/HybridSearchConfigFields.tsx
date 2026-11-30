import React from 'react';
import {
  LariFormCheckbox as FormCheckbox,
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSelect as FormSelect,
} from '../../design-system/components';
import {
  FusionStrategyKind,
  HybridSearchConfig,
  RerankerKind,
} from '../../types';
import { Input } from 'antd';
import { ChatClientOption, ChatClientSelect } from '../admin/ChatClientSelect';

const FLOOR_IS_OPTIONAL = 'Optional; leave empty for no floor.';

/**
 * Explains the scale of the final score a relevance floor is compared with. The scale depends on how the
 * search runs (see "Relevance floor" in the RAG guide), so the hint follows the current configuration.
 */
export function minScoreHint(value: HybridSearchConfig): string {
  if (value.rerankerEnabled && value.rerankerKind !== 'None') {
    return `${FLOOR_IS_OPTIONAL} The reranker's own score replaces the fused score, so choose the floor from scores observed in the query log.`;
  }
  const sources = [value.vectorEnabled, value.keywordEnabled, value.graphEnabled].filter(Boolean).length;
  if (value.vectorEnabled && sources === 1) {
    return `${FLOOR_IS_OPTIONAL} Vector only: scores run from 0 to 1 and never fall below 0.075 for a default-importance chunk. Pick a value between in-scope and out-of-scope questions in the query log.`;
  }
  if (value.fusionType === 'ReciprocalRankFusion') {
    const perSource = 1 / (Math.max(value.rrfK, 0) + 1);
    return `${FLOOR_IS_OPTIONAL} Reciprocal rank fusion scores depend on rank, not similarity: at most about ${perSource.toPrecision(2)} per source. A floor only removes tail results.`;
  }
  if (value.fusionType === 'GraphVector') {
    return `${FLOOR_IS_OPTIONAL} Graph + vector scores run from 0 to about 1.1. The best result of each source is normalized, so a floor only cuts the tail.`;
  }
  return `${FLOOR_IS_OPTIONAL} Weighted linear scores run from 0 to the sum of the weights. The best result of each source is normalized to 1, so a floor only cuts the tail.`;
}

/**
 * Editable form fields for a {@link HybridSearchConfig}, shared by the RAG
 * policy editor (R6.1) and the collection editor (R6.2). Mirrors the backend
 * contract in HybridSearchConfig.cs.
 */
export function HybridSearchConfigFields({
  value,
  onChange,
  chatClients,
}: {
  value: HybridSearchConfig;
  onChange: (patch: Partial<HybridSearchConfig>) => void;
  /** Enabled model providers that can run the rerank model. Omitted: the field is free text. */
  chatClients?: ChatClientOption[];
}) {
  const numberValue = (current: number) =>
    current === 0 || current ? current : 0;

  return (
    <>
      <FormGrid columns={2}>
        <FormCheckbox
            checked={value.vectorEnabled}
            onChange={(event) => onChange({ vectorEnabled: event.target.checked })}
        >Vector search</FormCheckbox>
        <FormCheckbox
            checked={value.keywordEnabled}
            onChange={(event) => onChange({ keywordEnabled: event.target.checked })}
        >Keyword search</FormCheckbox>
        <FormCheckbox
            checked={value.graphEnabled}
            onChange={(event) => onChange({ graphEnabled: event.target.checked })}
        >Graph search</FormCheckbox>
      </FormGrid>
      <FormGrid columns={2}>
        <FormField label="Fusion strategy">
          <FormSelect
            aria-label="Fusion strategy"
            value={value.fusionType}
            onChange={(event) => onChange({
              fusionType: event.target.value as FusionStrategyKind,
            })}
          >
            <option value="ReciprocalRankFusion">Reciprocal rank fusion</option>
            <option value="WeightedLinear">Weighted linear</option>
            <option value="GraphVector">Graph + vector</option>
          </FormSelect>
        </FormField>
        <FormField label="Max results">
          <Input
            type="number"
            min={1}
            value={numberValue(value.maxResults)}
            onChange={(event) => onChange({
              maxResults: Number(event.target.value),
            })}
          />
        </FormField>
        {value.fusionType === 'ReciprocalRankFusion' && (
          <FormField label="RRF k">
            <Input
              type="number"
              min={1}
              step="any"
              value={numberValue(value.rrfK)}
              onChange={(event) => onChange({ rrfK: Number(event.target.value) })}
            />
          </FormField>
        )}
        {(value.fusionType === 'WeightedLinear' || value.fusionType === 'GraphVector') && (
          <>
            <FormField label="Vector weight">
              <Input
                type="number"
                min={0}
                step="0.05"
                value={numberValue(value.weightVector)}
                onChange={(event) => onChange({
                  weightVector: Number(event.target.value),
                })}
              />
            </FormField>
            {value.fusionType === 'WeightedLinear' && (
              <FormField label="Keyword weight">
                <Input
                  type="number"
                  min={0}
                  step="0.05"
                  value={numberValue(value.weightKeyword)}
                  onChange={(event) => onChange({
                    weightKeyword: Number(event.target.value),
                  })}
                />
              </FormField>
            )}
            <FormField label="Graph weight">
              <Input
                type="number"
                min={0}
                step="0.05"
                value={numberValue(value.weightGraph)}
                onChange={(event) => onChange({
                  weightGraph: Number(event.target.value),
                })}
              />
            </FormField>
          </>
        )}
      </FormGrid>
      <FormGrid columns={2}>
        <FormCheckbox
            checked={value.rerankerEnabled}
            onChange={(event) => onChange({ rerankerEnabled: event.target.checked })}
        >Rerank results</FormCheckbox>
        <FormField label="Reranker">
          <FormSelect
            aria-label="Reranker"
            value={value.rerankerKind}
            disabled={!value.rerankerEnabled}
            onChange={(event) => onChange({
              rerankerKind: event.target.value as RerankerKind,
            })}
          >
            <option value="Heuristic">Heuristic</option>
            <option value="ChatModel">Chat model</option>
          </FormSelect>
        </FormField>
        {value.rerankerEnabled && value.rerankerKind === 'ChatModel' && (
          <FormField
            label="Rerank model"
            span={2}
            hint="The registered chat client that reranks (the chat module id). Leave empty to use the host default."
          >
            <ChatClientSelect
              aria-label="Rerank model"
              value={value.rerankModelId}
              options={chatClients}
              onChange={(rerankModelId) => onChange({ rerankModelId })}
              placeholder="Chat client name, e.g. openai"
            />
          </FormField>
        )}
        <FormField label="Minimum score" span={2} hint={minScoreHint(value)}>
          <Input
            type="number"
            step="any"
            placeholder="No floor"
            value={value.minScore ?? ''}
            onChange={(event) => {
              const next = event.target.value.trim();
              onChange({ minScore: next === '' || !Number.isFinite(Number(next)) ? null : Number(next) });
            }}
          />
        </FormField>
      </FormGrid>
    </>
  );
}
