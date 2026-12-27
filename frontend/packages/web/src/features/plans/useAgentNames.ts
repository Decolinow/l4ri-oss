import { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { agentDisplayName } from '../../utils/agentName';
import { t } from '../../i18n';
import { readItems, type PlanTask } from './plansApi';

export interface PlanAgent { id: string; name: string; isEnabled?: boolean }

export function useAgents() {
  const request = useApiRequest();
  const [agents, setAgents] = useState<PlanAgent[]>([]);
  useEffect(() => {
    let active = true;
    request('/api/lari/agents')
      .then((data) => { if (active) setAgents(readItems<PlanAgent>(data)); })
      .catch(() => undefined);
    return () => { active = false; };
  }, [request]);
  return agents;
}

/** Who does a task, by name; never an id. */
export function assigneeText(task: PlanTask, agents: readonly PlanAgent[]): string {
  if (task.assigneeName) return agentDisplayName(task.assigneeName);
  const assignee = task.assignee;
  if (assignee?.kind === 'Human') return assignee.role ? t('A person ({role})', { role: assignee.role }) : t('A person');
  if (assignee?.kind === 'Self') return t('The agent that asked for the plan');
  const agent = agents.find((candidate) => candidate.id === assignee?.agentId);
  return agent ? agentDisplayName(agent.name) : t('Agent not available');
}
