import { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { MemoryRankingPolicy } from '../../types';
import { t } from '../../i18n';

const URL = '/api/admin/memory/ranking-policy';

/** The per-agent memory settings the agent editor shows. */
export interface AgentMemoryDraft {
  /** False follows the organization's default. */
  own: boolean;
  autoInject: boolean;
  minScore: number | null;
  finalTopK: number | null;
  importanceWeight: number | null;
  /** Days a memory of this agent is kept; null follows the organization. Absent when the retention rule could not be read. */
  retentionDays?: number | null;
}

const RETENTION_URL = '/api/admin/memory-policy';

interface RetentionRule { isEnabled: boolean; scope: string; retentionDays: number | null }

const isRetentionRule = (value: unknown): value is RetentionRule =>
  Boolean(value) && typeof (value as RetentionRule).isEnabled === 'boolean';

const draftOf = (policy: MemoryRankingPolicy): AgentMemoryDraft => ({
  own: Boolean(policy.agentId),
  autoInject: policy.autoInjectIntoContext,
  minScore: policy.autoInjectMinScore ?? null,
  finalTopK: policy.finalTopK,
  importanceWeight: policy.importanceWeight,
});

const isPolicy = (value: unknown): value is MemoryRankingPolicy =>
  Boolean(value) && typeof (value as MemoryRankingPolicy).strategy === 'string';

/** Why these settings cannot be saved, or null. */
export function memoryProblem(draft: AgentMemoryDraft): string | null {
  const days = draft.retentionDays;
  if (days !== undefined && days !== null && (!Number.isInteger(days) || days < 1 || days > 36500)) {
    return t('Days to keep a memory: a whole number from 1 to 36500.');
  }
  if (!draft.own) return null;
  if (draft.finalTopK === null || !Number.isInteger(draft.finalTopK) || draft.finalTopK < 1 || draft.finalTopK > 20) {
    return t('Memories per search: a whole number from 1 to 20.');
  }
  if (draft.minScore !== null && (draft.minScore < 0 || draft.minScore > 1)) return t('Minimum score: a value from 0 to 1.');
  if (draft.importanceWeight === null || draft.importanceWeight < 0 || draft.importanceWeight > 1) {
    return t('Weight of importance: a value from 0 to 1.');
  }
  return null;
}

/** The retention rule of one agent, read and written beside its recall settings. A new agent has none until it is saved. */
function useAgentRetention(open: boolean, agentId: string | null) {
  const requestJson = useApiRequest();
  const [state, setState] = useState<{ rule: RetentionRule | null; days: number | null } | null>(null);

  useEffect(() => {
    setState(null);
    if (!open) return undefined;
    if (!agentId) {
      setState({ rule: null, days: null });
      return undefined;
    }
    let current = true;
    Promise.resolve(requestJson(`${RETENTION_URL}?agentId=${agentId}`))
      .then((rule) => {
        if (current && isRetentionRule(rule)) setState({ rule, days: rule.retentionDays ?? null });
      })
      .catch(() => undefined);
    return () => { current = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, agentId]);

  const isDirty = Boolean(state) && state!.days !== (state!.rule?.retentionDays ?? null);

  const save = async (savedAgentId: string) => {
    if (!state || !isDirty) return;
    const url = `${RETENTION_URL}?agentId=${savedAgentId}`;
    // A new agent's rule is read now, so that saving the days changes nothing else of it.
    const rule = state.rule ?? await requestJson(url) as RetentionRule;
    await requestJson(url, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ isEnabled: rule.isEnabled, scope: rule.scope, retentionDays: state.days }),
    });
  };

  return {
    days: state ? state.days : undefined,
    isDirty,
    setDays: (days: number | null) => setState((value) => (value ? { ...value, days } : value)),
    save,
  };
}

/**
 * Reads the memory settings of the agent being edited (the organization's ones for a new agent) and writes them after the agent
 * is saved. Without the permission to manage knowledge, or on a host without the route, there is nothing to show.
 */
export function useAgentMemory(open: boolean, agentId: string | null) {
  const requestJson = useApiRequest();
  const [state, setState] = useState<{ policy: MemoryRankingPolicy; tenant: MemoryRankingPolicy; draft: AgentMemoryDraft } | null>(null);

  useEffect(() => {
    setState(null);
    if (!open) return undefined;
    let current = true;
    Promise.all([requestJson(agentId ? `${URL}?agentId=${agentId}` : URL), requestJson(URL)])
      .then(([policy, tenant]) => {
        if (current && isPolicy(policy) && isPolicy(tenant)) setState({ policy, tenant, draft: draftOf(policy) });
      })
      .catch(() => undefined);
    return () => { current = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, agentId]);

  const retention = useAgentRetention(open, agentId);
  const recallDirty = Boolean(state) && JSON.stringify(state!.draft) !== JSON.stringify(draftOf(state!.policy));

  const change = ({ retentionDays, ...patch }: Partial<AgentMemoryDraft>) => setState((value) => {
    if (retentionDays !== undefined) retention.setDays(retentionDays);
    if (!value || Object.keys(patch).length === 0) return value;
    // Going back to the default shows the default's values, not the ones being discarded.
    const draft = patch.own === false ? { ...draftOf(value.tenant), own: false } : { ...value.draft, ...patch };
    return { ...value, draft };
  });

  const save = async (savedAgentId: string) => {
    await retention.save(savedAgentId);
    if (!state || !recallDirty) return;
    const { draft, policy } = state;
    const url = `${URL}?agentId=${savedAgentId}`;
    if (!draft.own) {
      await requestJson(url, { method: 'DELETE' });
      return;
    }
    const { agentId: _agent, tenantId: _tenant, updatedAt: _at, updatedBy: _by, effective: _effective, limits: _limits,
      graphRecall: _graph, rerankClients: _clients, ...stored } = policy;
    await requestJson(url, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        ...stored,
        autoInjectIntoContext: draft.autoInject,
        autoInjectMinScore: draft.minScore,
        finalTopK: draft.finalTopK,
        importanceWeight: draft.importanceWeight,
      }),
    });
  };

  return {
    draft: state ? { ...state.draft, retentionDays: retention.days } : null,
    isDirty: recallDirty || retention.isDirty,
    change,
    save,
  };
}
