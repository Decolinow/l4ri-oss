import { chatClientOptions } from '../admin/ChatClientSelect';
import { MemoryRetrievalFields } from './MemoryRetrievalFields';
import { STATUS_URL } from './graph/memoryGraphApi';
import type { MemoryGraphStatus } from './graph/memoryGraphTypes';
import {
  STRATEGIES,
  hasErrors,
  tierKeyOf,
  toRetrievalDraft,
  toRetrievalRequest,
  validateRetrieval,
  type RetrievalDraft,
} from './memoryRetrieval';
import type { ModuleStatus } from '../../types';
import React, { useCallback, useEffect, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useAuth } from '../../app/AuthContext';
import { useLariConfirm } from '../../design-system/hooks';
import {
  LariDataTable as EntityTable,
  LariEmptyState as EmptyState,
  LariFormCheckbox as FormCheckbox,
  LariFormSection,
  LariModal as Modal,
  LariSettingToggle,
  lariIcons,
} from '../../design-system/components';
import { useTestRows } from '../admin/useTestRows';
import {
  MemoryConfig,
  MemoryPolicy,
  MemoryTierKind,
} from '../../types';
import { toggleValue } from '../admin/accessControl';
import { Button, Input } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { humanize } from '../../utils/labels';
import { LoadingOutlined as Loader2, SaveOutlined as Save } from '@ant-design/icons';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { msg, t } from '../../i18n';

const PolicyIcon = lariIcons.policy;

const MEMORY_TIERS: MemoryTierKind[] = ['FullText', 'Vector', 'Graph'];

const STRATEGY_LABELS: Record<string, string> = {
  ScoreMerge: msg('Score merge'),
  RecencyImportance: msg('Recency + importance'),
  WeightedFusion: msg('Weighted fusion'),
  ReciprocalRankFusion: msg('Reciprocal rank fusion'),
  GraphBoosted: msg('Graph boosted'),
};

const TIER_NAMES: Record<MemoryTierKind, string> = {
  FullText: msg('Full text'),
  Vector: msg('Vector'),
  Graph: msg('Graph'),
};

/** The tier as its checkbox names it (the stored value in English). */
const TIER_VALUES: Record<MemoryTierKind, string> = {
  FullText: msg('FullText'),
  Vector: msg('Vector'),
  Graph: msg('Graph'),
};

const emptyConfig: MemoryConfig = {
  activeTiers: ['FullText'],
  strategy: 'ScoreMerge',
  topKPerBackend: 20,
  finalTopK: 5,
  minScore: null,
  recencyHalfLifeHours: 0,
  importanceWeight: 0,
  enableCrossEncoderRerank: false,
  rerankModelId: null,
  autoInjectIntoContext: false,
  autoInjectTokenBudget: null,
  tierWeights: null,
  rrfK: null,
  rerankCandidates: null,
  autoInjectUsePreviousMessage: true,
};

interface PolicyDraft {
  name: string;
  description: string;
  customize: boolean;
  /** The tiers and the retrieval settings are edited apart: the tiers here, the rest through the shared retrieval fields. */
  config: MemoryConfig;
  retrieval: RetrievalDraft;
}

const emptyPolicy: PolicyDraft = {
  name: '',
  description: '',
  customize: false,
  config: emptyConfig,
  retrieval: toRetrievalDraft(emptyConfig),
};

const toDraft = (policy: MemoryPolicy): PolicyDraft => ({
  name: policy.name,
  description: policy.description,
  customize: true,
  config: policy.config,
  retrieval: toRetrievalDraft(policy.config),
});

export default function MemoryPoliciesPanel({
  modules,
  onNotice,
  onError,
  readOnly = false,
}: {
  /** Lists only: no create, edit or delete. */
  readOnly?: boolean;
  /** Used to offer the enabled model providers where a chat client is chosen. */
  modules?: ModuleStatus[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const chatClients = chatClientOptions(modules);
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { apiFetch } = useAuth();
  const { confirm } = useLariConfirm();
  const [policies, setPolicies] = useState<MemoryPolicy[]>([]);
  const [editingPolicy, setEditingPolicy] = useState<MemoryPolicy | null>(null);
  const [draft, setDraft] = useState<PolicyDraft>(emptyPolicy);
  const [showEditor, setShowEditor] = useState(false);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const policyRows = useTestRows(policies, (policy) => [policy.name]);
  const [graphRecallEnabled, setGraphRecallEnabled] = useState<boolean | null>(null);

  const loadPolicies = useCallback(async () => {
    const data = await requestJson('/api/admin/memory/policies') as MemoryPolicy[];
    setPolicies(data);
  }, [requestJson]);

  // Decorates the graph-boosted strategy only: a caller who cannot read the graph status still edits the template.
  useEffect(() => {
    (requestJson(STATUS_URL) as Promise<MemoryGraphStatus>)
      .then((status) => setGraphRecallEnabled(typeof status?.recallEnabled === 'boolean' ? status.recallEnabled : null))
      .catch(() => setGraphRecallEnabled(null));
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    loadPolicies()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [loadPolicies, onError, loadFailure.attempt]);

  const beginPolicy = (policy?: MemoryPolicy) => {
    setEditingPolicy(policy || null);
    setDraft(policy ? toDraft(policy) : emptyPolicy);
    setShowEditor(true);
  };

  // The same rules, with the same words, as the server: a template is checked like the ranking policy of a tenant.
  const retrievalErrors = draft.customize
    ? validateRetrieval(draft.retrieval, { activeTiers: draft.config.activeTiers, requireTiers: true })
    : {};
  const blockedReason = describeMissingFields([!draft.name.trim() && t('Name')])
    ?? (hasErrors(retrievalErrors) ? Object.values(retrievalErrors)[0] : undefined);

  const savePolicy = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(
        editingPolicy
          ? `/api/admin/memory/policies/${editingPolicy.id}`
          : '/api/admin/memory/policies',
        {
          method: editingPolicy ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            name: draft.name,
            description: draft.description || null,
            config: draft.customize ? { activeTiers: draft.config.activeTiers, ...toRetrievalRequest(draft.retrieval) } : null,
          }),
        }
      ) as MemoryPolicy;
      await loadPolicies();
      setShowEditor(false);
      onNotice(t('Policy {name} saved.', { name: saved.name }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save policy.'));
    } finally {
      setIsSaving(false);
    }
  };

  const deletePolicy = async (policy: MemoryPolicy) => {
    if (!(await confirm(t('Delete the policy {name}?', { name: policy.name })))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/memory/policies/${policy.id}`, {
        method: 'DELETE',
      });
      if (!response.ok) throw new Error(t('Could not delete the policy.'));
      await loadPolicies();
      onNotice(t('Policy deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete policy.'));
    } finally {
      setIsSaving(false);
    }
  };

  if (isLoading) {
    return <LariPageSkeleton label={t('Loading memory policies')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Memory')} onRetry={loadFailure.retry} />;
  }

  return (
    <>
      <div className="admin-stack">
        {policyRows.testSwitch}
        <EntityTable
          newLabel={readOnly ? undefined : t('New policy')}
          onNew={() => beginPolicy()}
          items={policyRows.visible}
          getKey={(policy) => policy.id}
          onEdit={readOnly ? undefined : (policy) => beginPolicy(policy)}
          onDelete={readOnly ? undefined : (policy) => deletePolicy(policy)}
          getRowLabel={(policy) => policy.name}
          searchPlaceholder={t('Search policies…')}
          getSearchText={(policy) => `${policy.name} ${policy.description}`}
          emptyState={
            <EmptyState>{readOnly ? t('No memory policies yet.') : t('Create your first memory policy to reuse tier and ranking settings.')}</EmptyState>
          }
          columns={[
            {
              header: t('Policy'),
              render: (policy) => (
                <div className="entity-table__title">
                  <span className="entity-card__icon"><PolicyIcon aria-hidden /></span>
                  <div>
                    <strong>{policy.name}</strong>
                    <small>{policy.description || t('No description')}</small>
                  </div>
                </div>
              ),
            },
            {
              header: t('Active tiers'),
              render: (policy) => policy.config.activeTiers.map((tier) => (TIER_NAMES[tier] ? t(TIER_NAMES[tier]) : humanize(tier))).join(' + '),
            },
            {
              header: t('Ranking'),
              render: (policy) => `${STRATEGY_LABELS[policy.config.strategy] ? t(STRATEGY_LABELS[policy.config.strategy]) : humanize(policy.config.strategy)} · ${t('top {count}', { count: policy.config.finalTopK })}`,
            },
            {
              header: t('Auto-inject'),
              render: (policy) => (
                <LariStatusTag status={policy.config.autoInjectIntoContext ? t('On') : t('Off')} tone={policy.config.autoInjectIntoContext ? 'success' : 'neutral'} />
              ),
            },
          ]}
        />
      </div>

      {showEditor && (
        <Modal
          title={editingPolicy ? t('Edit memory policy') : t('New memory policy')}
          subtitle={editingPolicy?.name || t('Reusable memory configuration template')}
          icon={<PolicyIcon aria-hidden />}
          onClose={() => setShowEditor(false)}
          wide
          footer={(
            <FormFooter onCancel={() => setShowEditor(false)}
              blockedReason={blockedReason}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2 aria-hidden  className="spin lari-u-font-size-15px" /> : <Save aria-hidden className="lari-u-font-size-15px" />}
                disabled={isSaving || Boolean(blockedReason)}
                onClick={savePolicy}
              >
                {t('Save memory policy')}
              </Button>
            </FormFooter>
          )}
        >
          <div className="memory-policy__stack">
            <FormGrid columns={2}>
              <FormField label={t('Name')} required>
                <Input
                  autoFocus
                  value={draft.name}
                  onChange={(event) => setDraft({ ...draft, name: event.target.value })}
                />
              </FormField>
              <FormField label={t('Description')}>
                <Input
                  value={draft.description}
                  onChange={(event) => setDraft({ ...draft, description: event.target.value })}
                />
              </FormField>
            </FormGrid>
            <LariSettingToggle
              title={t('Customize memory configuration')}
              description={t('Off: the policy only has a name. On: choose the tiers, ranking and context settings below.')}
              checked={draft.customize}
              onChange={(customize) => setDraft({ ...draft, customize })}
            />
          </div>

          {draft.customize && (
            <>
              <LariFormSection title={t('Active tiers')}>
                <fieldset className="choice-group">
                  <legend>{t('Search backends')}</legend>
                  <div className="lari-u-display-flex lari-u-flex-wrap-wrap lari-u-gap-16px">
                    {MEMORY_TIERS.map((tier) => (
                      <FormCheckbox
                          key={tier}
                          checked={draft.config.activeTiers.includes(tier)}
                          onChange={(event) => setDraft({
                            ...draft,
                            config: {
                              ...draft.config,
                              activeTiers: toggleValue(
                                draft.config.activeTiers,
                                tier,
                                event.target.checked
                              ) as MemoryTierKind[],
                            },
                          })}
                        >{TIER_VALUES[tier] ? t(TIER_VALUES[tier]) : tier}</FormCheckbox>
                    ))}
                  </div>
                </fieldset>
              </LariFormSection>

              <MemoryRetrievalFields
                draft={draft.retrieval}
                onChange={(patch) => setDraft({ ...draft, retrieval: { ...draft.retrieval, ...patch } })}
                errors={retrievalErrors}
                strategies={STRATEGIES}
                activeTiers={draft.config.activeTiers.map(tierKeyOf)}
                chatClients={chatClients}
                graphRecallEnabled={graphRecallEnabled}
                rankingTitle={t('Ranking')}
                rankingDescription={t('How the results of the active tiers are ranked and fused.')}
              />
            </>
          )}
        </Modal>
      )}
    </>
  );
}





