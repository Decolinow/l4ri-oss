import React from 'react';
import { Input } from 'antd';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection,
} from '../../design-system/components/LariForm';
import { LariAlert, LariFormSelect as FormSelect, LariSettingToggle } from '../../design-system/components';
import type { MemoryRankingEffective, MemoryRankingLimits, MemoryRankingStrategyKind } from '../../types';
import { ChatClientSelect, type ChatClientOption } from '../admin/ChatClientSelect';
import {
  DEFAULT_AUTO_INJECT_BUDGET,
  DEFAULT_RERANK_CANDIDATES,
  DEFAULT_RRF_K,
  RRF_DEFAULTS,
  TIER_KEYS,
  TIER_LABELS,
  WEIGHTED_DEFAULTS,
  describeEffective,
  resolveLimits,
  strategyInfo,
  tierWeightErrorKey,
  type RetrievalDraft,
  type RetrievalErrors,
  type StrategyInfo,
  type TierKey,
} from './memoryRetrieval';
import { t } from '../../i18n';

const isBlank = (value: string) => value.trim() === '';

/** The tier weights in effect for a strategy: the ones set in the draft, the default of the strategy for the others. */
function effectiveWeights(draft: RetrievalDraft): Record<TierKey, number> {
  const defaults = draft.strategy === 'ReciprocalRankFusion' ? RRF_DEFAULTS : WEIGHTED_DEFAULTS;
  const result = { ...defaults };
  for (const key of TIER_KEYS) {
    if (!isBlank(draft.tierWeights[key]) && Number.isFinite(Number(draft.tierWeights[key]))) result[key] = Number(draft.tierWeights[key]);
  }
  return result;
}

/**
 * The retrieval settings of a memory policy: ranking strategy with its tier weights, candidate counts and relevance floor, the rerank
 * model and the auto-injection into the context. One component for the tenant and agent screen and for the template editor, so the
 * two offer the same knobs, the same limits and the same validation messages. Every knob names the value in effect.
 */
export function MemoryRetrievalFields({
  draft,
  onChange,
  errors,
  limits,
  effective,
  strategies,
  activeTiers,
  chatClients,
  rerankClients,
  graphRecallEnabled,
  rankingTitle,
  rankingDescription,
}: {
  draft: RetrievalDraft;
  onChange: (patch: Partial<RetrievalDraft>) => void;
  errors: RetrievalErrors;
  limits?: MemoryRankingLimits | null;
  /** What the server filled in for the settings left empty. */
  effective?: MemoryRankingEffective | null;
  /** The strategies on offer; the one in the draft is always listed. */
  strategies: StrategyInfo[];
  /** The tiers the policy searches: a tier that is not active keeps its weight but cannot contribute. */
  activeTiers: TierKey[];
  /** The model providers enabled for the tenant, offered when the server does not list the chat clients. */
  chatClients?: ChatClientOption[];
  /** The registered chat clients when the server reports them. */
  rerankClients?: string[] | null;
  /** Whether the host memory graph recall is on; null when the server does not say. */
  graphRecallEnabled?: boolean | null;
  rankingTitle: string;
  rankingDescription: string;
}) {
  const resolved = resolveLimits(limits);
  const info = strategyInfo(draft.strategy);
  const listed = strategies.some((strategy) => strategy.value === draft.strategy) ? strategies : [info, ...strategies];
  const weights = effectiveWeights(draft);
  const weightsEnabled = info.usesTierWeights;
  const rerankOptions: ChatClientOption[] | undefined = rerankClients && rerankClients.length > 0
    ? rerankClients.map((name) => ({ value: name, label: name }))
    : chatClients;

  const effectiveRrfK = isBlank(draft.rrfK) ? (effective?.rrfK ?? DEFAULT_RRF_K) : draft.rrfK;
  const effectiveCandidates = isBlank(draft.rerankCandidates) ? (effective?.rerankCandidates ?? DEFAULT_RERANK_CANDIDATES) : draft.rerankCandidates;
  const effectiveBudget = isBlank(draft.autoInjectTokenBudget) ? (effective?.autoInjectTokenBudget ?? DEFAULT_AUTO_INJECT_BUDGET) : draft.autoInjectTokenBudget;

  return (
    <>
      <LariFormSection title={rankingTitle} description={rankingDescription}>
        {draft.strategy === 'GraphBoosted' && graphRecallEnabled === false && (
          <LariAlert tone="warning">{t('The memory graph recall is off in this server, so graph-boosted searches run as score merge. The audit trail shows the strategy that ran.')}</LariAlert>
        )}
        <FormGrid columns={2}>
          <FormField label={t('Strategy')} span={2} hint={t(info.help)}>
            <FormSelect
              aria-label={t('Strategy')}
              value={draft.strategy}
              onChange={(event) => onChange({ strategy: event.target.value as MemoryRankingStrategyKind })}
            >
              {listed.map((strategy) => <option key={strategy.value} value={strategy.value}>{t(strategy.label)}</option>)}
            </FormSelect>
          </FormField>
          <FormField
            label={t('Recency half-life (hours)')}
            error={errors.recencyHalfLifeHours}
            hint={info.usesRecencyImportance
              ? t('0 turns recency weighting off. A memory loses half of its recency boost after this many hours.')
              : t('Used by Recency + importance only.')}
          >
            <Input
              type="number"
              min={0}
              step="any"
              aria-label={t('Recency half-life (hours)')}
              disabled={!info.usesRecencyImportance}
              value={draft.recencyHalfLifeHours}
              onChange={(event) => onChange({ recencyHalfLifeHours: event.target.value })}
            />
          </FormField>
          <FormField
            label={t('Importance weight')}
            error={errors.importanceWeight}
            hint={info.usesRecencyImportance
              ? t('From 0 to 1: the share of the boost that comes from importance (scale 1 to 5), the rest comes from recency. 0 is recency only, 1 is importance only.')
              : t('Used by Recency + importance only.')}
          >
            <Input
              type="number"
              min={0}
              max={1}
              step={0.05}
              aria-label={t('Importance weight')}
              disabled={!info.usesRecencyImportance}
              value={draft.importanceWeight}
              onChange={(event) => onChange({ importanceWeight: event.target.value })}
            />
          </FormField>
        </FormGrid>

        <fieldset className="memory-tier-weights" aria-label={t('Tier weights')} disabled={!weightsEnabled}>
          <legend>{t('Tier weights')}</legend>
          <p className="admin-card__meta">
            {weightsEnabled
              ? t('From 0 to 1 for each tier; leave empty for the default of {strategy}. At least one active tier needs a weight above 0.', { strategy: t(info.label).replace(` ${t('(default)')}`, '').toLowerCase() })
              : t('Used by weighted fusion and reciprocal rank fusion only; this strategy ignores them. The values are kept.')}
          </p>
          <FormGrid columns={3}>
            {TIER_KEYS.map((key) => {
              const active = activeTiers.includes(key);
              return (
                <FormField
                  key={key}
                  label={t('{tier} weight', { tier: t(TIER_LABELS[key]) })}
                  error={errors.tierWeights && tierWeightErrorKey(errors.tierWeights) === key ? errors.tierWeights : undefined}
                  hint={active ? undefined : t('This tier is not active here.')}
                >
                  <Input
                    type="number"
                    min={0}
                    max={1}
                    step={0.05}
                    aria-label={t('{tier} weight', { tier: t(TIER_LABELS[key]) })}
                    disabled={!weightsEnabled}
                    value={draft.tierWeights[key]}
                    placeholder={String((draft.strategy === 'ReciprocalRankFusion' ? RRF_DEFAULTS : WEIGHTED_DEFAULTS)[key])}
                    onChange={(event) => onChange({ tierWeights: { ...draft.tierWeights, [key]: event.target.value } })}
                  />
                </FormField>
              );
            })}
          </FormGrid>
          {weightsEnabled && (
            <p className="admin-card__meta" aria-label={t('Effective tier weights')}>
              {t('In effect: {weights}', { weights: TIER_KEYS.map((key) => `${t(TIER_LABELS[key]).toLowerCase()} ${weights[key]}`).join(', ') })}
            </p>
          )}
        </fieldset>

        <FormGrid columns={2}>
          <FormField
            label={t('RRF k')}
            error={errors.rrfK}
            hint={info.usesRrfK
              ? `${t('From {min} to {max}. A larger k flattens the difference between ranks.', { min: resolved.minRrfK, max: resolved.maxRrfK })} ${describeEffective(effectiveRrfK, isBlank(draft.rrfK) ? 'default' : 'policy')}`
              : t('Used by reciprocal rank fusion only.')}
          >
            <Input
              type="number"
              min={resolved.minRrfK}
              max={resolved.maxRrfK}
              aria-label={t('RRF k')}
              disabled={!info.usesRrfK}
              value={draft.rrfK}
              placeholder={String(DEFAULT_RRF_K)}
              onChange={(event) => onChange({ rrfK: event.target.value })}
            />
          </FormField>
        </FormGrid>
      </LariFormSection>

      <LariFormSection title={t('Results and relevance')} description={t('How many candidates each tier returns, how many memories are kept, and the relevance floor.')}>
        <FormGrid columns={2}>
          <FormField label={t('Candidates per backend')} error={errors.topKPerBackend} hint={t('From 1 to {max}. How many memories each tier returns before ranking.', { max: resolved.maxTopKPerBackend })}>
            <Input
              type="number"
              min={1}
              max={resolved.maxTopKPerBackend}
              aria-label={t('Candidates per backend')}
              value={draft.topKPerBackend}
              onChange={(event) => onChange({ topKPerBackend: event.target.value })}
            />
          </FormField>
          <FormField label={t('Final results')} error={errors.finalTopK} hint={t('From 1 to {max}. How many memories a search returns at most.', { max: resolved.maxFinalTopK })}>
            <Input
              type="number"
              min={1}
              max={resolved.maxFinalTopK}
              aria-label={t('Final results')}
              value={draft.finalTopK}
              onChange={(event) => onChange({ finalTopK: event.target.value })}
            />
          </FormField>
          <FormField
            label={t('Minimum score')}
            error={errors.minScore}
            hint={t('From 0 to 1. A memory is kept only when its best raw score in a tier reaches it, checked before ranking (fused scores are on another scale). Leave empty for no minimum.')}
          >
            <Input
              type="number"
              min={0}
              max={1}
              step={0.05}
              aria-label={t('Minimum score')}
              value={draft.minScore}
              placeholder={t('No minimum')}
              onChange={(event) => onChange({ minScore: event.target.value })}
            />
          </FormField>
        </FormGrid>
      </LariFormSection>

      <LariFormSection title={t('Rerank with a model')} description={t('A chat model reads the best candidates and puts them in order of relevance.')}>
        <div className="memory-policy__stack">
          <LariSettingToggle
            title={t('Rerank with a model')}
            description={t('Costs one model call per search. The model changes the order only: every memory keeps its retrieval score. If the call fails, the search keeps the original order.')}
            checked={draft.enableRerank}
            onChange={(enableRerank) => onChange({ enableRerank })}
          />
          {(draft.enableRerank || errors.rerankModelId || errors.rerankCandidates) && (
            <FormGrid columns={2}>
              <FormField
                label={t('Rerank model')}
                error={errors.rerankModelId}
                hint={rerankOptions && rerankOptions.length > 0
                  ? t('The model provider that runs the ranking. Empty uses the server default.')
                  : t('Name of a registered chat client, for example openai. Empty uses the server default.')}
              >
                <ChatClientSelect
                  aria-label={t('Rerank model')}
                  value={draft.rerankModelId || null}
                  options={rerankOptions}
                  placeholder={t('Chat client name, e.g. openai')}
                  onChange={(rerankModelId) => onChange({ rerankModelId: rerankModelId ?? '' })}
                />
              </FormField>
              <FormField
                label={t('Candidates to rerank')}
                error={errors.rerankCandidates}
                hint={`${t('From 1 to {max}; never fewer than the final results. The first candidates of the ranking go to the model, the rest follow in their order.', { max: resolved.maxRerankCandidates })} ${describeEffective(effectiveCandidates, isBlank(draft.rerankCandidates) ? 'default' : 'policy')}`}
              >
                <Input
                  type="number"
                  min={1}
                  max={resolved.maxRerankCandidates}
                  aria-label={t('Candidates to rerank')}
                  value={draft.rerankCandidates}
                  placeholder={String(DEFAULT_RERANK_CANDIDATES)}
                  onChange={(event) => onChange({ rerankCandidates: event.target.value })}
                />
              </FormField>
            </FormGrid>
          )}
        </div>
      </LariFormSection>

      <LariFormSection title={t('Context auto-injection')} description={t('Memories added to the conversation without the agent asking for them. Off by default.')}>
        <div className="memory-policy__stack">
          <LariSettingToggle
            title={t('Auto-inject into context')}
            description={t('Add the best matching memories to the conversation at the start of a run. They count against the token budget below.')}
            checked={draft.autoInjectIntoContext}
            onChange={(autoInjectIntoContext) => onChange({ autoInjectIntoContext })}
          />
          {(draft.autoInjectIntoContext || errors.autoInjectTokenBudget) && (
            <FormGrid columns={2}>
              <FormField
                label={t('Auto-inject token budget')}
                error={errors.autoInjectTokenBudget}
                hint={`${t('From 1 to {max} tokens (an estimate of one token per 4 characters). Whole memories only.', { max: resolved.maxAutoInjectTokenBudget })} ${describeEffective(effectiveBudget, isBlank(draft.autoInjectTokenBudget) ? 'default' : 'policy')}`}
              >
                <Input
                  type="number"
                  min={1}
                  max={resolved.maxAutoInjectTokenBudget}
                  aria-label={t('Auto-inject token budget')}
                  value={draft.autoInjectTokenBudget}
                  placeholder={String(DEFAULT_AUTO_INJECT_BUDGET)}
                  onChange={(event) => onChange({ autoInjectTokenBudget: event.target.value })}
                />
              </FormField>
            </FormGrid>
          )}
          {draft.autoInjectIntoContext && (
            <LariSettingToggle
              title={t('Use the previous message for short follow-ups')}
              description={t("When the new message is short (under 60 characters), the search also uses the previous user message of the conversation, so a follow-up such as 'and the other one?' still finds its memories.")}
              checked={draft.autoInjectUsePreviousMessage}
              onChange={(autoInjectUsePreviousMessage) => onChange({ autoInjectUsePreviousMessage })}
            />
          )}
        </div>
      </LariFormSection>
    </>
  );
}
