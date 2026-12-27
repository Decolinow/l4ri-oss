import React, { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import {
  AdminSkill,
  AdminTool,
  AgentExecutionProfile,
  AgentProvider,
  HookCommandsInfo,
  MemoryPolicy,
  RagPolicy,
} from '../../types';
import { useLoadFailure } from '../admin/loadFailure';
import { t } from '../../i18n';

export interface NamedReference { id: string; name: string }
export interface AgentReferences {
  ragPolicies: NamedReference[];
  memoryPolicies: NamedReference[];
  collections: NamedReference[];
  accessProfiles: NamedReference[];
}

/** What the agent editor offers to choose from, read when the tab opens and again when a failed catalog is retried. */
export function useAgentCatalogs({
  canListProfiles,
  onToolsChange,
  onError,
}: {
  canListProfiles: boolean;
  onToolsChange: (tools: AdminTool[]) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const [agentProviders, setAgentProviders] = useState<AgentProvider[]>([]);
  // The model catalog feeds the reserve-model rows; its failure is shown there (with a retry) as well as in the page banner.
  const catalog = useLoadFailure();
  const [executionProfiles, setExecutionProfiles] = useState<AgentExecutionProfile[]>([]);
  const [skills, setSkills] = useState<AdminSkill[]>([]);
  const [ragPolicies, setRagPolicies] = useState<RagPolicy[]>([]);
  const [memoryPolicies, setMemoryPolicies] = useState<MemoryPolicy[]>([]);
  const [hookCommands, setHookCommands] = useState<HookCommandsInfo>({ allowed: false, commands: [] });
  // What an agent may point to, by name only, for someone who manages agents but not those settings.
  const [references, setReferences] = useState<AgentReferences | null>(null);
  const loadReferences = (rag: boolean, memoryRules: boolean) => {
    Promise.resolve(requestJson('/api/admin/agent-references'))
      .then((value) => {
        const found = value as AgentReferences | null;
        if (!found || !Array.isArray(found.collections)) return;
        setReferences(found);
        if (rag) setRagPolicies(found.ragPolicies as RagPolicy[]);
        if (memoryRules) setMemoryPolicies(found.memoryPolicies as MemoryPolicy[]);
      })
      .catch(() => undefined);
  };

  useEffect(() => {
    Promise.all([
      requestJson('/api/admin/tools'),
      requestJson('/api/admin/skills').catch(() => []),
      requestJson('/api/admin/agent-providers'),
      requestJson('/api/admin/rag/policies').catch(() => null),
      requestJson('/api/admin/memory/policies').catch(() => null),
      // Optional: hosts without CLI execution return an empty list or no route.
      requestJson('/api/admin/agent-execution-options').catch(() => []),
      // Optional: command hooks are offered only when the host allows them for this tenant.
      requestJson('/api/admin/hook-commands').catch(() => null),
    ])
      .then(
        ([
          toolsData,
          skillsData,
          providersData,
          ragPoliciesData,
          memoryPoliciesData,
          executionOptionsData,
          hookCommandsData,
        ]) => {
          const commandInfo = hookCommandsData as Partial<HookCommandsInfo> | null;
          setHookCommands(
            commandInfo?.allowed === true && Array.isArray(commandInfo.commands)
              ? { allowed: true, commands: commandInfo.commands }
              : { allowed: false, commands: [] }
          );
          const providers = providersData as AgentProvider[];
          onToolsChange(toolsData);
          setSkills(skillsData as AdminSkill[]);
          setAgentProviders(providers);
          setExecutionProfiles(Array.isArray(executionOptionsData) ? executionOptionsData : []);
          setRagPolicies(Array.isArray(ragPoliciesData) ? ragPoliciesData : []);
          setMemoryPolicies(Array.isArray(memoryPoliciesData) ? memoryPoliciesData : []);
          if (!ragPoliciesData || !memoryPoliciesData || !canListProfiles) loadReferences(!ragPoliciesData, !memoryPoliciesData);
        }
      )
      .catch((loadError) => {
        catalog.fail(loadError);
        onError(
          loadError instanceof Error ? loadError.message : t('Failed to refresh providers and tools.')
        );
      });
    // Refetch whenever this tab mounts (equivalent to the previous
    // `tab === 'agents'` guard) and when the catalog failure is retried, not on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [catalog.attempt]);

  return { agentProviders, catalog, executionProfiles, skills, ragPolicies, memoryPolicies, hookCommands, references };
}
