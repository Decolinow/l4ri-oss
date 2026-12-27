import { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { AdminAgent, RagCollection } from '../../types';

/**
 * The agents the person may list. Null while unknown or when the person may not list them: the screen then leaves out what
 * depends on them.
 */
export function useListedAgents(): AdminAgent[] | null {
  const requestJson = useApiRequest();
  const [agents, setAgents] = useState<AdminAgent[] | null>(null);
  useEffect(() => {
    let active = true;
    const load = async () => {
      try {
        const data = await requestJson('/api/admin/agents') as unknown;
        if (active && Array.isArray(data)) setAgents(data as AdminAgent[]);
      } catch {
        // Not allowed, or the server has no agent list.
      }
    };
    void load();
    return () => { active = false; };
  }, [requestJson]);
  return agents;
}

/** The agents given this collection, which an agent names by id, name or vector store. */
export function agentsUsing(agents: readonly AdminAgent[], collection: RagCollection): AdminAgent[] {
  const names = [collection.id, collection.name, collection.vectorStoreName].map((name) => name.toLowerCase());
  return agents.filter((agent) => (agent.knowledgeBases ?? []).some((entry) => names.includes(entry.toLowerCase())));
}
