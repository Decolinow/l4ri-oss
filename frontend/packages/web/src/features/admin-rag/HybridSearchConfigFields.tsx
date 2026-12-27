import React from 'react';
import { t } from '../../i18n';
import {
  LariAlert,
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

/**
 * Explains the scale of the final score a relevance floor is compared with. The scale depends on how the
 * search runs (see "Relevance floor" in the RAG guide), so the hint follows the current configuration.
 */
export function minScoreHint(value: HybridSearchConfig): string {
  if (value.rerankerEnabled && value.rerankerKind !== 'None') {
    return t("Optional; leave empty for no floor. The reranker's own score replaces the fused score, so choose the floor from scores observed in the query log.");
  }
  const sources = [value.vectorEnabled, value.keywordEnabled, value.graphEnabled].filter(Boolean).length;
  if (value.vectorEnabled && sources === 1) {
    return t('Optional; leave empty for no floor. Vector only: scores run from 0 to 1 and never fall below 0.075 for a default-importance chunk. Pick a value between in-scope and out-of-scope questions in the query log.');
  }
  if (value.fusionType === 'ReciprocalRankFusion') {
    const perSource = 1 / (Math.max(value.rrfK, 0) + 1);
    return t('Optional; leave empty for no floor. Reciprocal rank fusion scores depend on rank, not similarity: at most about {score} per source. A floor only removes tail results.', { score: perSource.toPrecision(2) });
  }
  if (value.fusionType === 'GraphVector') {
    return t('Optional; leave empty for no floor. Graph + vector scores run from 0 to about 1.1. The best result of each source is normalized, so a floor only cuts the tail.');
  }
  return t('Optional; leave empty for no floor. Weighted linear scores run from 0 to the sum of the weights. The best result of each source is normalized to 1, so a floor only cuts the tail.');
}

const optionalNumber = (text: string) => (text.trim() === '' || !Number.isFinite(Number(text)) ? null : Number(text));

/**
 * Editable form fields for a {@link HybridSearchConfig}, shared by the RAG
 * policy editor (R6.1) and the collection editor (R6.2). Mirrors the backend
 * contract in HybridSearchConfig.cs.
 */
export function HybridSearchConfigFields({
  value,
  onChange,
  chatClients,
  hydeAvailable,
}: {
  value: HybridSearchConfig;
  onChange: (patch: Partial<HybridSearchConfig>) => void;
  /** Enabled model providers that can run the rerank model. Omitted: the field is free text. */
  chatClients?: ChatClientOption[];
  /** False when this server cannot write hypothetical answers; absent while unknown. */
  hydeAvailable?: boolean;
}) {
  const numberValue = (current: number) =>
    current === 0 || current ? current : 0;

  return (
    <>
      <FormGrid columns={2}>
        <FormCheckbox
            checked={value.vectorEnabled}
            onChange={(event) => onChange({ vectorEnabled: event.target.checked })}
        >{t('By meaning')}</FormCheckbox>
        <FormCheckbox
            checked={value.keywordEnabled}
            onChange={(event) => onChange({ keywordEnabled: event.target.checked })}
        >{t('Keyword search')}</FormCheckbox>
        <FormCheckbox
            checked={value.graphEnabled}
            onChange={(event) => onChange({ graphEnabled: event.target.checked })}
        >{t('Graph search')}</FormCheckbox>
      </FormGrid>
      <FormGrid columns={2}>
        <FormField label={t('Fusion strategy')}>
          <FormSelect
            aria-label={t('Fusion strategy')}
            value={value.fusionType}
            onChange={(event) => onChange({
              fusionType: event.target.value as FusionStrategyKind,
            })}
          >
            <option value="ReciprocalRankFusion">{t('Reciprocal rank fusion')}</option>
            <option value="WeightedLinear">{t('Weighted linear')}</option>
            <option value="GraphVector">{t('Graph + vector')}</option>
          </FormSelect>
        </FormField>
        <FormField label={t('Max results')}>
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
          <FormField label={t('RRF k')}>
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
            <FormField label={t('Vector weight')}>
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
              <FormField label={t('Keyword weight')}>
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
            <FormField label={t('Graph weight')}>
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
        >{t('Rerank results')}</FormCheckbox>
        <FormField label={t('Reranker')}>
          <FormSelect
            aria-label={t('Reranker')}
            value={value.rerankerKind}
            disabled={!value.rerankerEnabled}
            onChange={(event) => onChange({
              rerankerKind: event.target.value as RerankerKind,
            })}
          >
            <option value="Heuristic">{t('Heuristic')}</option>
            <option value="ChatModel">{t('Chat model')}</option>
          </FormSelect>
        </FormField>
        {value.rerankerEnabled && value.rerankerKind === 'ChatModel' && (
          <FormField
            label={t('Rerank model')}
            span={2}
            hint={t('The registered chat client that reranks (the chat module id). Leave empty to use the server default.')}
          >
            <ChatClientSelect
              aria-label={t('Rerank model')}
              value={value.rerankModelId}
              options={chatClients}
              onChange={(rerankModelId) => onChange({ rerankModelId })}
              placeholder={t('Chat client name, e.g. openai')}
            />
          </FormField>
        )}
        {value.rerankerEnabled && value.rerankerKind === 'ChatModel' && (
          <>
            <FormField label={t('Rerank time limit (ms)')} hint={t('Empty uses the server default.')}>
              <Input
                type="number"
                min={1}
                aria-label={t('Rerank time limit (ms)')}
                value={value.rerankTimeoutMilliseconds ?? ''}
                onChange={(event) => onChange({ rerankTimeoutMilliseconds: optionalNumber(event.target.value) })}
              />
            </FormField>
            <FormField label={t('Passages sent to reorder')} hint={t('Empty uses the server default.')}>
              <Input
                type="number"
                min={1}
                aria-label={t('Passages sent to reorder')}
                value={value.rerankCandidateLimit ?? ''}
                onChange={(event) => onChange({ rerankCandidateLimit: optionalNumber(event.target.value) })}
              />
            </FormField>
            <FormCheckbox
                checked={value.rerankLanguageNeutralPrompt === true}
                onChange={(event) => onChange({ rerankLanguageNeutralPrompt: event.target.checked })}
            >{t('Reorder instructions that fit any language')}</FormCheckbox>
            <FormCheckbox
                checked={value.rerankBoundedOutput === true}
                onChange={(event) => onChange({ rerankBoundedOutput: event.target.checked })}
            >{t('Keep the reorder answer short')}</FormCheckbox>
          </>
        )}
        <FormCheckbox
            checked={value.hyDEEnabled === true}
            onChange={(event) => onChange({ hyDEEnabled: event.target.checked })}
        >{t('Search with a hypothetical answer (HyDE)')}</FormCheckbox>
        {value.hyDEEnabled && (
          <FormField label={t('Hypothetical answers')}>
            <Input
              type="number"
              min={1}
              aria-label={t('Hypothetical answers')}
              value={value.hyDECount ?? 3}
              onChange={(event) => onChange({ hyDECount: Number(event.target.value) })}
            />
          </FormField>
        )}
        <FormCheckbox
            checked={value.keywordDropStopWords === true}
            onChange={(event) => onChange({ keywordDropStopWords: event.target.checked })}
        >{t('Ignore common words in exact-word search')}</FormCheckbox>
        <FormCheckbox
            checked={value.lexicalIncludesContent === true}
            onChange={(event) => onChange({ lexicalIncludesContent: event.target.checked })}
        >{t('Match exact words in the passage text too')}</FormCheckbox>
        <FormCheckbox
            checked={value.compactPassages === true}
            onChange={(event) => onChange({ compactPassages: event.target.checked })}
        >{t('Join neighbouring passages')}</FormCheckbox>
      </FormGrid>
      {value.hyDEEnabled && hydeAvailable === false && (
        <LariAlert tone="warning">{t('This server cannot write hypothetical answers, so this option has no effect here.')}</LariAlert>
      )}
      <FormGrid columns={2}>
        <FormField label={t('Minimum score')} span={2} hint={minScoreHint(value)}>
          <Input
            type="number"
            step="any"
            placeholder={t('No floor')}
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
