import React, { useCallback, useEffect, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  LariFormSection,
} from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { LariAuditTrailPanel } from '../../design-system/components/LariAuditTrailPanel';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import {
  LariAdminCard,
  LariFormSelect as FormSelect,
  LariLoader,
  LariSettingToggle,
  LariTabs,
  lariIcons,
  LariUserLabel,
} from '../../design-system/components';
import { UserAccessProfile } from '../../types';
import { AdminAgent, AgentProvider, MemoryAuditEntry, MemoryGovernancePolicy, MemoryRankingPolicy, ModuleStatus } from '../../types';
import { ApiRequestError } from '../../services/http/apiError';
import { MemoryGraphExtractionSection } from './MemoryGraphExtractionSection';
import { MemoryRetrievalFields } from './MemoryRetrievalFields';
import { MemoryEmbeddingSection } from './MemoryEmbeddingSection';
import MemoryReindexPanel from './MemoryReindexPanel';
import { chatClientOptions } from '../admin/ChatClientSelect';
import {
  STRATEGIES,
  hasErrors,
  toRetrievalDraft,
  toRetrievalRequest,
  validateRetrieval,
  type RetrievalDraft,
  type StrategyInfo,
  type TierKey,
} from './memoryRetrieval';
import {
  EMBEDDING_CHANGE_REQUIRES_REINDEX,
  REINDEX_URL,
  isRunActive,
  sameEmbeddingDraft,
  toEmbeddingDraft,
  toEmbeddingRequest,
  validateEmbeddingDraft,
  type EmbeddingDraft,
  type MemoryEmbeddingStatus,
} from './memoryEmbeddingApi';
import { EMPTY_GRAPH_DRAFT, toGraphDraft, toGraphRequest, type GraphExtractionDraft } from './memoryGraphPolicy';
import { STATUS_URL } from './graph/memoryGraphApi';
import type { MemoryGraphStatus } from './graph/memoryGraphTypes';
import { Button, Input, Space } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { LoadingOutlined as Loader2, SaveOutlined as Save } from '@ant-design/icons';
import { describeMemoryAuditDetail } from './memoryAuditDetail';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { msg, t } from '../../i18n';

type MemoryTab = 'tenant' | 'agent' | 'audit';

const PolicyIcon = lariIcons.policy;
const AuditIcon = lariIcons.audit;

interface PolicyDraft { isEnabled: boolean; isPrivate: boolean; retentionDays: string; }
type RankingDraft = RetrievalDraft;

const toDraft = (policy: MemoryGovernancePolicy | null): PolicyDraft => ({
  isEnabled: policy?.isEnabled ?? true,
  isPrivate: policy?.scope === 'Agent',
  retentionDays: policy?.retentionDays != null ? String(policy.retentionDays) : '',
});

const toRankingDraft = (policy: MemoryRankingPolicy | null): RankingDraft => toRetrievalDraft(policy);

/** The memory-policy PUT saves the embedding, the ranking PUT the retrieval settings; this is what the tenant form shows of the embedding. */
interface EmbeddingState {
  draft: EmbeddingDraft;
  guardMessage: string | null;
  busy: boolean;
  status: MemoryEmbeddingStatus | null;
  refreshKey: number;
}

const HOST_DEFAULT_WARNING = msg('The server default embedding (Rag:DefaultEmbeddingModule, Memory:EmbeddingDimensions) is no longer the one the vectors of this organization were made with. The recorded embedding stays in use. Restore the server setting, or set the embedding in this policy and start a re-embedding to adopt the new one.');

function MemoryPolicyForm({
  scope,
  policy,
  ranking,
  graphRecallEnabled,
  draft,
  rankingDraft,
  availableStrategies,
  activeTiers,
  chatClients,
  isSaving,
  onDraftChange,
  onRankingChange,
  onSave,
  users,
  graph,
  embedding,
}: {
  scope: 'tenant' | 'agent';
  policy: MemoryGovernancePolicy | null;
  /** The ranking policy as the server returned it: its limits, effective values and optional host facts. */
  ranking: MemoryRankingPolicy | null;
  /** Whether the host memory graph recall is on: the ranking policy says so when the server reports it, else the graph status does. */
  graphRecallEnabled: boolean | null;
  draft: PolicyDraft;
  rankingDraft: RankingDraft;
  availableStrategies: StrategyInfo[];
  activeTiers: TierKey[];
  chatClients: ReturnType<typeof chatClientOptions>;
  isSaving: boolean;
  onDraftChange: (patch: Partial<PolicyDraft>) => void;
  onRankingChange: (patch: Partial<RankingDraft>) => void;
  onSave: () => void;
  /** The tenant users, to name who last updated the policy. */
  users?: UserAccessProfile[];
  /** The memory graph extraction section; the tenant policy only (the extraction is chosen for the whole tenant). */
  graph?: {
    draft: GraphExtractionDraft;
    providers: AgentProvider[] | null;
    status: MemoryGraphStatus | null;
    onChange: (patch: Partial<GraphExtractionDraft>) => void;
  };
  /** The memory embedding section; the tenant policy only. */
  embedding?: {
    draft: EmbeddingDraft;
    view: MemoryGovernancePolicy['embedding'] | null;
    embeddingModules: ReturnType<typeof chatClientOptions>;
    guardMessage: string | null;
    busy: boolean;
    canStartReindex: boolean;
    onChange: (patch: Partial<EmbeddingDraft>) => void;
    onStartReindex: () => void;
  };
}) {
  const { formatDate } = useAdminFormatters();
  const isTenant = scope === 'tenant';
  const errors = validateRetrieval(rankingDraft, {
    limits: ranking?.limits,
    activeTiers,
    registeredClients: ranking?.rerankClients ?? null,
  });
  return (
    <LariAdminCard
      title={<Space><PolicyIcon aria-hidden /> {isTenant ? t('Organization memory policy') : t('Per-agent override (optional)')}</Space>}
      description={isTenant
        ? t('Controls whether agents can save and recall durable per-user memories, and how long they are retained before expiring automatically.')
        : t('An agent without its own override inherits the organization policy above. Configure a policy specific to the selected agent.')}
    >
      <LariFormSection title={t('Retention')}>
        <div className="memory-policy__stack">
          <LariSettingToggle
            title={isTenant ? t('Durable memory enabled') : t('Durable memory enabled for this agent')}
            description={isTenant ? t('Agents can save and recall memories for each user.') : t('Turn off to stop this agent from saving and recalling memories.')}
            checked={draft.isEnabled}
            onChange={(isEnabled) => onDraftChange({ isEnabled })}
          />
          <LariSettingToggle
            title={isTenant ? t('Keep memories private to each agent') : t("Keep this agent's memories private")}
            description={isTenant
              ? t('A memory saved from now on is recalled only by the agent that saved it. Memories already saved stay shared.')
              : t('A memory this agent saves from now on is recalled only by it. Memories already saved stay shared.')}
            checked={draft.isPrivate}
            onChange={(isPrivate) => onDraftChange({ isPrivate })}
          />
          <FormGrid columns={2}>
            <FormField label={t('Retention (days)')} hint={isTenant ? t('How long a memory is kept before it expires.') : t('Leave empty to use the organization value.')}>
              <Input type="number" min={1} value={draft.retentionDays} onChange={(event) => onDraftChange({ retentionDays: event.target.value })} placeholder={isTenant ? t('No expiration') : t('Inherit from organization')} />
            </FormField>
          </FormGrid>
        </div>
      </LariFormSection>

      <MemoryRetrievalFields
        draft={rankingDraft}
        onChange={onRankingChange}
        errors={errors}
        limits={ranking?.limits}
        effective={ranking?.effective}
        strategies={availableStrategies}
        activeTiers={activeTiers}
        chatClients={chatClients}
        rerankClients={ranking?.rerankClients}
        graphRecallEnabled={graphRecallEnabled}
        rankingTitle={isTenant ? t('Ranking strategy') : t('Ranking strategy override')}
        rankingDescription={isTenant ? t('How memory search results are ranked and fused across active tiers.') : t('Override the organization ranking strategy for this agent. Leave as default to inherit.')}
      />

      {isTenant && embedding && (
        <MemoryEmbeddingSection
          draft={embedding.draft}
          view={embedding.view ?? null}
          embeddingModules={embedding.embeddingModules}
          guardMessage={embedding.guardMessage}
          hostDefaultWarning={embedding.view?.hostDefaultChanged ? t(HOST_DEFAULT_WARNING) : null}
          busy={embedding.busy}
          canStartReindex={embedding.canStartReindex}
          onChange={embedding.onChange}
          onStartReindex={embedding.onStartReindex}
        />
      )}

      {isTenant && graph && <MemoryGraphExtractionSection draft={graph.draft} providers={graph.providers} status={graph.status} onChange={graph.onChange} />}

      {isTenant && policy && !policy.updatedAt && <p className="admin-card__meta">{t('Using the default settings. Nobody has changed them.')}</p>}
      {policy?.updatedAt && <p className="admin-card__meta">{t('Last updated: {date}', { date: formatDate(policy.updatedAt) })}{policy.updatedBy ? <> {t('by')} <LariUserLabel userId={policy.updatedBy} users={users} /></> : null}</p>}
      <FormFooter sticky><Button type="primary" icon={isSaving ? <Loader2 aria-hidden  className="spin lari-u-font-size-16px" /> : <Save aria-hidden className="lari-u-font-size-16px" />} onClick={onSave} disabled={isSaving}>{isTenant ? t('Save organization policy') : t('Save agent override')}</Button></FormFooter>
    </LariAdminCard>
  );
}

export default function MemoryPolicyAdminPanel({ modules, onNotice, onError }: { modules: ModuleStatus[]; onNotice: (message: string) => void; onError: (message: string | null) => void }) {
  const { formatDate } = useAdminFormatters();
  const [agents, setAgents] = useState<AdminAgent[]>([]);
  const [selectedAgentId, setSelectedAgentId] = useState('');
  const [tenantPolicy, setTenantPolicy] = useState<MemoryGovernancePolicy | null>(null);
  const [agentPolicy, setAgentPolicy] = useState<MemoryGovernancePolicy | null>(null);
  const [tenantRanking, setTenantRanking] = useState<MemoryRankingPolicy | null>(null);
  const [agentRanking, setAgentRanking] = useState<MemoryRankingPolicy | null>(null);
  const [tenantDraft, setTenantDraft] = useState<PolicyDraft>(toDraft(null));
  const [agentDraft, setAgentDraft] = useState<PolicyDraft>(toDraft(null));
  const [tenantRankingDraft, setTenantRankingDraft] = useState<RankingDraft>(toRankingDraft(null));
  const [agentRankingDraft, setAgentRankingDraft] = useState<RankingDraft>(toRankingDraft(null));
  const [graphDraft, setGraphDraft] = useState<GraphExtractionDraft>(EMPTY_GRAPH_DRAFT);
  const [graphProviders, setGraphProviders] = useState<AgentProvider[] | null>(null);
  const [graphStatus, setGraphStatus] = useState<MemoryGraphStatus | null>(null);
  const [embedding, setEmbedding] = useState<EmbeddingState>({ draft: toEmbeddingDraft(null), guardMessage: null, busy: false, status: null, refreshKey: 0 });
  const [auditEntries, setAuditEntries] = useState<MemoryAuditEntry[]>([]);
  const [auditUserId, setAuditUserId] = useState('');
  const [auditLimit, setAuditLimit] = useState(50);
  const [isLoading, setIsLoading] = useState(true);
  const [isLoadingAgentPolicy, setIsLoadingAgentPolicy] = useState(false);
  const [isSavingTenant, setIsSavingTenant] = useState(false);
  const [isSavingAgent, setIsSavingAgent] = useState(false);
  const [isLoadingAudit, setIsLoadingAudit] = useState(false);
  const [activeTab, setActiveTab] = useState<MemoryTab>('tenant');
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const auditUsers = useTenantUserOptions();

  const hasEnabledModuleOfCategory = (category: ModuleStatus['category']) => modules.some((module) => module.category === category && module.isEnabled);
  const hasVector = hasEnabledModuleOfCategory('VectorStorage');
  const hasGraph = hasEnabledModuleOfCategory('GraphStorage');
  const memoryTiers = [
    { label: t('Full-text'), detail: t('always on'), active: true },
    { label: t('Vector (semantic search)'), detail: modules.find((module) => module.category === 'VectorStorage' && module.isEnabled)?.displayName ?? t('no module enabled'), active: hasVector },
    { label: t('Graph'), detail: modules.find((module) => module.category === 'GraphStorage' && module.isEnabled)?.displayName ?? t('no module enabled'), active: hasGraph },
  ];
  const availableStrategies = STRATEGIES.filter((strategy) => (!strategy.requiresGraph || hasGraph) && (!strategy.requiresVector || hasVector));
  const activeTiers: TierKey[] = ['fulltext', ...(hasVector ? ['vector' as const] : []), ...(hasGraph ? ['graph' as const] : [])];
  const chatClients = chatClientOptions(modules);

  const loadAudit = useCallback(async (userIdFilter: string = auditUserId) => {
    setIsLoadingAudit(true);
    try {
      const query = new URLSearchParams({ limit: String(auditLimit) });
      if (userIdFilter.trim()) query.set('userId', userIdFilter.trim());
      setAuditEntries(await requestJson(`/api/admin/memory-policy/audit?${query.toString()}`) as MemoryAuditEntry[]);
    } catch (error) { onError(error instanceof Error ? error.message : t('Failed to load the audit trail.')); }
    finally { setIsLoadingAudit(false); }
  }, [auditLimit, auditUserId, onError, requestJson]);

  useEffect(() => {
    setIsLoading(true);
    Promise.all([
      requestJson('/api/admin/memory-policy') as Promise<MemoryGovernancePolicy>,
      requestJson('/api/admin/memory/ranking-policy') as Promise<MemoryRankingPolicy>,
      requestJson('/api/admin/agents') as Promise<AdminAgent[]>,
    ]).then(([policy, ranking, agentList]) => {
      setTenantPolicy(policy); setTenantDraft(toDraft(policy)); setTenantRanking(ranking); setTenantRankingDraft(toRankingDraft(ranking)); setAgents(agentList);
      setGraphDraft(toGraphDraft(policy.graphExtraction));
      setEmbedding((current) => ({ ...current, draft: toEmbeddingDraft(policy.embedding) }));
    }).catch(loadFailure.fail).finally(() => setIsLoading(false));
    // The provider list and the graph status only decorate the extraction section: a caller who cannot read them still saves the policy.
    (requestJson('/api/admin/agent-providers') as Promise<AgentProvider[]>)
      .then((list) => setGraphProviders(Array.isArray(list) ? list : null)).catch(() => setGraphProviders(null));
    (requestJson(STATUS_URL) as Promise<MemoryGraphStatus>).then(setGraphStatus).catch(() => setGraphStatus(null));
    // Initial policy load is intentionally tenant-scoped; it runs again only on retry.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loadFailure.attempt]);

  // Re-fetch when the limit changes; the user filter applies when a user is picked, and on blur or Enter for a typed id.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { loadAudit(); }, [auditLimit]);

  useEffect(() => {
    if (!selectedAgentId) { setAgentPolicy(null); setAgentRanking(null); setAgentDraft(toDraft(null)); setAgentRankingDraft(toRankingDraft(null)); return; }
    setIsLoadingAgentPolicy(true);
    Promise.all([
      requestJson(`/api/admin/memory-policy?agentId=${selectedAgentId}`) as Promise<MemoryGovernancePolicy>,
      requestJson(`/api/admin/memory/ranking-policy?agentId=${selectedAgentId}`) as Promise<MemoryRankingPolicy>,
    ]).then(([policy, ranking]) => { setAgentPolicy(policy); setAgentDraft(toDraft(policy)); setAgentRanking(ranking); setAgentRankingDraft(toRankingDraft(ranking)); })
      .catch((error) => onError(error instanceof Error ? error.message : t('Failed to load the agent policy.')))
      .finally(() => setIsLoadingAgentPolicy(false));
  }, [onError, requestJson, selectedAgentId]);

  const handleReindexStatus = useCallback((status: MemoryEmbeddingStatus | null) => setEmbedding((current) => (current.status === status ? current : { ...current, status })), []);

  const recallEnabled = (ranking: MemoryRankingPolicy | null): boolean | null =>
    ranking?.graphRecall ? ranking.graphRecall.enabled : (graphStatus ? graphStatus.recallEnabled : null);

  const savedEmbeddingDraft = toEmbeddingDraft(tenantPolicy?.embedding);
  const embeddingChanged = Boolean(tenantPolicy?.embedding) && !sameEmbeddingDraft(embedding.draft, savedEmbeddingDraft);
  const runActive = isRunActive(embedding.status?.run);

  const savePolicy = async (scope: 'tenant' | 'agent') => {
    const isTenant = scope === 'tenant';
    const draft = isTenant ? tenantDraft : agentDraft;
    const rankingDraft = isTenant ? tenantRankingDraft : agentRankingDraft;
    const rankingSource = isTenant ? tenantRanking : agentRanking;
    if (!isTenant && !selectedAgentId) return;
    // The same checks, with the same words, as the server: a value it would refuse is stopped here.
    const problems = validateRetrieval(rankingDraft, { limits: rankingSource?.limits, activeTiers, registeredClients: rankingSource?.rerankClients ?? null });
    const embeddingProblem = isTenant && embeddingChanged ? validateEmbeddingDraft(embedding.draft) : null;
    if (hasErrors(problems) || embeddingProblem) {
      onError(Object.values(problems)[0] ?? embeddingProblem);
      return;
    }
    const query = !isTenant ? `?agentId=${selectedAgentId}` : '';
    isTenant ? setIsSavingTenant(true) : setIsSavingAgent(true);
    onError(null);
    setEmbedding((current) => ({ ...current, guardMessage: null }));
    let policySaved = false;
    try {
      // The embedding goes only when the form changed it: an untouched section keeps what is stored.
      const policy = await requestJson(`/api/admin/memory-policy${query}`, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ isEnabled: draft.isEnabled, scope: draft.isPrivate ? 'Agent' : 'Shared', retentionDays: draft.retentionDays.trim() ? Number(draft.retentionDays) : null, ...(isTenant ? { graphExtraction: toGraphRequest(graphDraft) } : {}), ...(isTenant && embeddingChanged ? { embedding: toEmbeddingRequest(embedding.draft) } : {}) }) }) as MemoryGovernancePolicy;
      // The policy is saved now: the form shows it before the second request, so a failure of that one leaves the screen true to what is stored.
      policySaved = true;
      if (isTenant) {
        setTenantPolicy(policy); setTenantDraft(toDraft(policy)); setGraphDraft(toGraphDraft(policy.graphExtraction));
        setEmbedding((current) => ({ ...current, draft: policy.embedding ? toEmbeddingDraft(policy.embedding) : current.draft, refreshKey: current.refreshKey + 1 }));
      } else { setAgentPolicy(policy); setAgentDraft(toDraft(policy)); }
      // The route replaces the whole ranking policy: every field of the form goes with it, so nothing is reset to a default.
      const ranking = await requestJson(`/api/admin/memory/ranking-policy${query}`, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(toRetrievalRequest(rankingDraft)) }) as MemoryRankingPolicy;
      if (isTenant) {
        setTenantRanking(ranking); setTenantRankingDraft(toRankingDraft(ranking));
        (requestJson(STATUS_URL) as Promise<MemoryGraphStatus>).then(setGraphStatus).catch(() => undefined);
      } else { setAgentRanking(ranking); setAgentRankingDraft(toRankingDraft(ranking)); }
      onNotice(isTenant ? t('Organization memory policy saved.') : t('Agent memory policy saved.'));
    } catch (error) {
      if (isTenant && error instanceof ApiRequestError && error.code === EMBEDDING_CHANGE_REQUIRES_REINDEX) {
        // Not a failure of the form: the change needs a re-embedding, which the section offers.
        setEmbedding((current) => ({ ...current, guardMessage: error.message }));
      } else {
        const reason = error instanceof Error ? error.message : t('Failed to save the policy.');
        onError(policySaved ? t('The memory policy was saved, but the retrieval settings were not: {reason}', { reason }) : reason);
      }
    }
    finally { isTenant ? setIsSavingTenant(false) : setIsSavingAgent(false); }
  };

  /** Starts the re-embedding. A changed embedding in the form goes with the request (the server saves it into the policy once the run is recorded). */
  const startReindex = async () => {
    const problem = embeddingChanged ? validateEmbeddingDraft(embedding.draft) : null;
    if (problem) { onError(problem); return; }
    setEmbedding((current) => ({ ...current, busy: true }));
    onError(null);
    try {
      await requestJson(REINDEX_URL, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ mode: 'reindex', ...(embeddingChanged ? { embedding: toEmbeddingRequest(embedding.draft) } : {}) }) });
      const policy = await requestJson('/api/admin/memory-policy') as MemoryGovernancePolicy;
      setTenantPolicy(policy);
      setEmbedding((current) => ({ ...current, draft: toEmbeddingDraft(policy.embedding), guardMessage: null, refreshKey: current.refreshKey + 1 }));
      onNotice(t('Re-embedding started. Memories keep being searched with the current vectors until it completes.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('The re-embedding could not be started.'));
    } finally {
      setEmbedding((current) => ({ ...current, busy: false }));
    }
  };

  if (isLoading) return <div className="admin-stack"><LariLoader variant="page" delayMs={0} label={t('Loading memory policy...')} /></div>;
  if (loadFailure.failure) return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Memory policy')} onRetry={loadFailure.retry} />;

  return <div className="admin-stack">
    <LariTabs level="secondary" ariaLabel={t('Memory policy views')} tabs={[{ id: 'tenant', label: t('Organization policy') }, { id: 'agent', label: t('Agent override') }, { id: 'audit', label: t('Audit trail') }]} activeId={activeTab} onChange={(id) => setActiveTab(id as MemoryTab)} />
    <div className="memory-tier-summary" role="group" aria-label={t('Active memory tiers')}><span className="memory-tier-summary__label">{t('Active memory tiers')}</span>{memoryTiers.map((tier) => <LariStatusTag key={tier.label} status={tier.active ? tier.label : `${tier.label} (${t('no module enabled')})`} tone={tier.active ? 'success' : 'neutral'} />)}</div>
    {/* The products behind the tiers are for who runs the server. */}
    <LariTechnicalDetails>{memoryTiers.filter((tier) => tier.active).map((tier) => `${tier.label}: ${tier.detail}`).join(' · ')}</LariTechnicalDetails>
    {activeTab === 'tenant' && <>
      <MemoryPolicyForm
        scope="tenant"
        policy={tenantPolicy}
        ranking={tenantRanking}
        graphRecallEnabled={recallEnabled(tenantRanking)}
        draft={tenantDraft}
        rankingDraft={tenantRankingDraft}
        availableStrategies={availableStrategies}
        activeTiers={activeTiers}
        chatClients={chatClients}
        isSaving={isSavingTenant}
        onDraftChange={(patch) => setTenantDraft((current) => ({ ...current, ...patch }))}
        onRankingChange={(patch) => setTenantRankingDraft((current) => ({ ...current, ...patch }))}
        onSave={() => savePolicy('tenant')}
        users={auditUsers}
        graph={{ draft: graphDraft, providers: graphProviders, status: graphStatus, onChange: (patch) => setGraphDraft((current) => ({ ...current, ...patch })) }}
        embedding={tenantPolicy?.embedding ? {
          draft: embedding.draft,
          view: tenantPolicy.embedding,
          embeddingModules: chatClients,
          guardMessage: embedding.guardMessage,
          busy: embedding.busy,
          canStartReindex: !runActive,
          onChange: (patch) => setEmbedding((current) => ({ ...current, draft: { ...current.draft, ...patch } })),
          onStartReindex: () => void startReindex(),
        } : undefined}
      />
      <MemoryReindexPanel
        onNotice={onNotice}
        onError={onError}
        refreshKey={embedding.refreshKey}
        onStatusChange={handleReindexStatus}
        onChanged={() => {
          void (requestJson('/api/admin/memory-policy') as Promise<MemoryGovernancePolicy>)
            .then((policy) => { setTenantPolicy(policy); if (!embeddingChanged) setEmbedding((current) => ({ ...current, draft: toEmbeddingDraft(policy.embedding) })); })
            .catch(() => undefined);
        }}
      />
    </>}
    {activeTab === 'agent' && <LariAdminCard title={t('Choose an agent')} description={t('Configure an override only when this agent should differ from the organization policy.')}><FormGrid columns={2}><FormField label={t('Agent')} span={2}><FormSelect aria-label={t('Agent policy target')} value={selectedAgentId} onChange={(event) => setSelectedAgentId(event.target.value)}><option value="">{t('— Select an agent —')}</option>{agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}</FormSelect></FormField></FormGrid>{selectedAgentId && (isLoadingAgentPolicy ? <LariLoader variant="page" delayMs={0} label={t('Loading agent policy...')} /> : <MemoryPolicyForm scope="agent" policy={agentPolicy} ranking={agentRanking} graphRecallEnabled={recallEnabled(agentRanking)} draft={agentDraft} rankingDraft={agentRankingDraft} availableStrategies={availableStrategies} activeTiers={activeTiers} chatClients={chatClients} isSaving={isSavingAgent} onDraftChange={(patch) => setAgentDraft((current) => ({ ...current, ...patch }))} onRankingChange={(patch) => setAgentRankingDraft((current) => ({ ...current, ...patch }))} onSave={() => savePolicy('agent')} users={auditUsers} />)}</LariAdminCard>}
    {activeTab === 'audit' && <LariAuditTrailPanel icon={<AuditIcon aria-hidden />} title={t('Audit trail')} description={t('Memory searches, writes, and deletions recorded for this organization.')} isRefreshing={isLoadingAudit} onRefresh={() => void loadAudit()} userIdFilter={auditUserId} onUserIdFilterChange={setAuditUserId} onFilterBlur={() => void loadAudit()} onFilterKeyDown={(event) => { if (event.key === 'Enter') void loadAudit(); }} users={auditUsers} onUserIdFilterCommit={(userId) => void loadAudit(userId)} limit={auditLimit} onLimitChange={setAuditLimit} entries={auditEntries} columns={[{ header: t('When'), render: (entry: MemoryAuditEntry) => formatDate(entry.timestamp) }, { header: t('User'), render: (entry: MemoryAuditEntry) => <LariUserLabel userId={entry.userId} users={auditUsers} /> }, { header: t('Action'), render: (entry: MemoryAuditEntry) => <LariStatusTag status={entry.action} tone="neutral" /> }, { header: t('Detail'), render: (entry: MemoryAuditEntry) => describeMemoryAuditDetail(entry) }]} />}
  </div>;
}
