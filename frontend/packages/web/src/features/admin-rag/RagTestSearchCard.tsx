import React, { useState } from 'react';
import { Button, Flex, Input, Select, Tag, Typography } from 'antd';
import { t } from '../../i18n';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { LariAdminCard, LariAlert, LariFormField as FormField, LariFormGrid as FormGrid, LariTechnicalDetails } from '../../design-system/components';
import { lariIcons } from '../../design-system/icons/lariIcons';
import type { RagCollection, RagExplainedOutcome, RagExplainedResult } from '../../types';
import { agentsUsing, useListedAgents } from './ragAgents';
import { degradationText, isHydeIgnored, resultStrength, settingsSentence, sourceLabels, strengthLabels } from './ragSearchExplain';
import { formatRagScore, stripFixtureMarkers } from './ragDisplay';
import { RagChunkDrawer } from './RagChunkDrawer';

const Search = lariIcons.search;
const RESULT_COUNTS = [5, 10, 20];

/** Asks the collection a question and says why each passage came back. */
export function RagTestSearchCard({
  collection,
  tags,
  onError,
}: {
  collection: RagCollection;
  /** Tags of the collection's documents, offered as a filter. */
  tags: string[];
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { locale } = useAdminFormatters();
  const listed = useListedAgents();
  const agents = listed ? agentsUsing(listed, collection) : [];
  const [query, setQuery] = useState('');
  const [agentId, setAgentId] = useState('');
  const [selectedTags, setSelectedTags] = useState<string[]>([]);
  const [limit, setLimit] = useState(5);
  const [outcome, setOutcome] = useState<(RagExplainedOutcome & { agentName?: string }) | null>(null);
  const [isSearching, setIsSearching] = useState(false);
  const [hint, setHint] = useState('');
  const [passage, setPassage] = useState<{ documentId: string; index: number } | null>(null);

  const search = async () => {
    if (isSearching) return;
    if (!query.trim()) {
      setHint(t('Type a question first to test the search.'));
      return;
    }
    setIsSearching(true);
    onError(null);
    try {
      const answer = await requestJson(`/api/admin/rag/collections/${collection.id}/search?explain=true`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          query,
          limit,
          ...(agentId ? { agentId } : {}),
          ...(selectedTags.length > 0 ? { tags: selectedTags } : {}),
        }),
      }) as RagExplainedOutcome;
      setOutcome({ ...answer, agentName: agents.find((agent) => agent.id === agentId)?.name });
    } catch (error) {
      setOutcome(null);
      onError(error instanceof Error ? error.message : t('Failed to test search.'));
    } finally {
      setIsSearching(false);
    }
  };

  const degradations = outcome ? [...new Set(outcome.summary.degradations.map(degradationText))] : [];
  const hydeReported = outcome?.summary.degradations.some((item) => item.startsWith('hyde:')) ?? false;

  const renderResult = (result: RagExplainedResult, index: number, count: number) => {
    const documentId = String(result.metadata.documentId ?? '');
    const chunkIndex = Number(result.metadata.chunkIndex);
    const place = [result.section, result.page ? t('page {page}', { page: result.page }) : null].filter(Boolean).join(' · ');
    return (
      <article key={`${documentId}-${index}`}>
        <div>
          <strong>{stripFixtureMarkers(String(result.metadata.title || t('Document')))}</strong>
          <Tag>{t(strengthLabels[resultStrength(index, count)])}</Tag>
        </div>
        {place && <Typography.Text type="secondary">{place}</Typography.Text>}
        <Flex gap={4} wrap className="rag-results__sources">
          {(result.sources ?? []).map((source) => <Tag key={source.source}>{t(sourceLabels[source.source] ?? source.source)}</Tag>)}
          {result.rerankScore != null && <Tag>{t('Reordered')}</Tag>}
        </Flex>
        <p>{result.content}</p>
        <LariTechnicalDetails>
          <Flex vertical gap={4}>
            <span>{t('Position {rank} of {count}', { rank: index + 1, count })}</span>
            {(result.sources ?? []).map((source) => (
              <span key={source.source}>
                {t('{source}: position {rank}', { source: t(sourceLabels[source.source] ?? source.source), rank: source.rank })}
              </span>
            ))}
            <span>{t('Score {score}', { score: formatRagScore(result.score, locale) })}</span>
            {(result.sources ?? []).map((source) => (
              <span key={source.source}>
                {t('{source}: score {score}', { source: t(sourceLabels[source.source] ?? source.source), score: formatRagScore(source.score, locale) })}
              </span>
            ))}
            {result.rerankScore != null && <span>{t('Reorder score {score}', { score: formatRagScore(result.rerankScore, locale) })}</span>}
          </Flex>
        </LariTechnicalDetails>
        {documentId && Number.isInteger(chunkIndex) && (
          <Button type="link" className="lari-u-padding-0" onClick={() => setPassage({ documentId, index: chunkIndex })}>
            {t('See the passage in the document')}
          </Button>
        )}
      </article>
    );
  };

  return (
    <LariAdminCard
      className="rag-search-card"
      title={t('Test search')}
      description={t('Ask a question to see which passages the assistant would retrieve from this collection.')}
    >
      <Flex gap="small" className="rag-search__row">
        <Input
          className="rag-search__input"
          aria-label={t('Test search question')}
          prefix={<Search aria-hidden className="lari-u-font-size-17px" />}
          value={query}
          allowClear
          onChange={(event) => {
            setQuery(event.target.value);
            setHint('');
          }}
          onPressEnter={() => { void search(); }}
          placeholder={t('Ask a question')}
        />
        <Button type="primary" loading={isSearching} onClick={() => { void search(); }}>
          {t('Search')}
        </Button>
      </Flex>
      {hint && <Typography.Text type="secondary" className="rag-search__hint" role="status">{hint}</Typography.Text>}
      <FormGrid columns={2}>
        {agents.length > 0 && (
          <FormField label={t('See it as the assistant…')}>
            <Select
              aria-label={t('See it as the assistant…')}
              virtual={false}
              className="lari-form-control lari-form-control--full-width"
              value={agentId}
              options={[{ value: '', label: t('No assistant (standard settings)') }, ...agents.map((agent) => ({ value: agent.id, label: agent.name }))]}
              onChange={setAgentId}
            />
          </FormField>
        )}
        <FormField label={t('Results')}>
          <Select
            aria-label={t('Results')}
            virtual={false}
            className="lari-form-control lari-form-control--full-width"
            value={limit}
            options={RESULT_COUNTS.map((count) => ({ value: count, label: String(count) }))}
            onChange={setLimit}
          />
        </FormField>
        {tags.length > 0 && (
          <FormField label={t('Only documents tagged')}>
            <Select
              mode="multiple"
              aria-label={t('Only documents tagged')}
              virtual={false}
              className="lari-form-control lari-form-control--full-width"
              value={selectedTags}
              options={tags.map((tag) => ({ value: tag, label: tag }))}
              onChange={setSelectedTags}
            />
          </FormField>
        )}
      </FormGrid>
      {outcome && (
        <Flex vertical gap="small">
          <Typography.Text type="secondary" role="status">{settingsSentence(outcome.settings, outcome.agentName)}</Typography.Text>
          {isHydeIgnored(outcome.settings) && !hydeReported && (
            <LariAlert tone="warning">{t('These settings ask for a hypothetical answer, but this server cannot write one. The question is searched as typed.')}</LariAlert>
          )}
          {degradations.map((text) => <LariAlert key={text} tone="warning">{text}</LariAlert>)}
          {outcome.results.length === 0 && <Typography.Text>{t('No passage was found for this question.')}</Typography.Text>}
          {outcome.results.length > 0 && (
            <div className="rag-results">
              {outcome.results.map((result, index) => renderResult(result, index, outcome.results.length))}
            </div>
          )}
        </Flex>
      )}
      {passage && (
        <RagChunkDrawer
          documentId={passage.documentId}
          chunkIndex={passage.index}
          onClose={() => setPassage(null)}
          onOpenChunk={(index) => setPassage({ ...passage, index })}
          onError={onError}
        />
      )}
    </LariAdminCard>
  );
}
