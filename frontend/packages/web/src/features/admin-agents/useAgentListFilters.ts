import { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminAgent } from '../../types';
import { useTestRows } from '../admin/useTestRows';
import { isNeverUsed, type AgentUsage } from './AgentUsageLine';

/** The one choice that narrows the agent list besides the search: all, turned on, turned off or never used. */
export type AgentSituation = 'all' | 'enabled' | 'disabled' | 'never';

/** What narrows the agent list: the test switch and the situation (the list opens on the agents that are turned on). */
export function useAgentListFilters(agents: AdminAgent[]) {
  const requestJson = useApiRequest();
  // Usage is a help to judge the list: without it (older server, no run store) the rows show what they always showed.
  const [usage, setUsage] = useState<ReadonlyMap<string, AgentUsage>>(new Map());
  useEffect(() => {
    void Promise.resolve(requestJson('/api/admin/agents/usage'))
      .then((list) => setUsage(new Map((Array.isArray(list) ? list as AgentUsage[] : []).map((entry) => [entry.agentId, entry]))))
      .catch(() => setUsage(new Map()));
  }, [requestJson, agents]);
  const agentRows = useTestRows(agents, (agent) => [agent.name]);
  const [situation, setSituation] = useState<AgentSituation>('enabled');
  const shownAgents = agentRows.visible.filter((agent) => {
    if (situation === 'never') return isNeverUsed(usage.get(agent.id));
    return situation === 'all' || agent.isEnabled === (situation === 'enabled');
  });

  return { usage, agentRows, situation, setSituation, shownAgents };
}
