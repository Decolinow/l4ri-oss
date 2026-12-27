import {
  AdminAgent,
  AdminAgentSkillBinding,
  AdminFallbackModel,
  AgentDelegationMode,
  AgentExecutionKind,
  ToolRisk,
} from '../../types';
import { hookToDraft, type AgentHookDraft } from './agentHooks';
import { responseSchemaToDraft, type ResponseSchemaDraft } from './agentResponseSchema';
import { REASONING_UNSET, storedDelegationMode } from './agentReasoning';
import { fallbackModelsOf } from './agentFallbackModels';
import { advancedDraftFromAgent, emptyAdvanced, type AdvancedDraft } from './agentAdvanced';
import type { ProviderOptionValues } from './agentProviderOptions';
import type { ToolLimit } from './agentRunSettings';

/** What the agent editor edits, and how a draft is filled from a stored agent. */
export interface AgentDraft {
  name: string;
  description: string;
  systemPrompt: string;
  timeContext: string;
  executionKind: AgentExecutionKind;
  executionProfileId: string | null;
  providerConnectionId: string | null;
  chatClientName: string;
  modelId: string;
  temperature: number | null;
  topP: number | null;
  topK: number | null;
  maxOutputTokens: number | null;
  /** Empty (null) uses the host's limit. Only sent when changed. */
  maxIterations: number | null;
  maxToolCalls: number | null;
  maxRunSeconds: number | null;
  maxRunCostUsd: number | null;
  maxDelegationDepth: number | null;
  maxToolSeconds: number | null;
  toolLimits: ToolLimit[];
  isEnabled: boolean;
  /** Channels turned off; empty serves them all. */
  disabledChannels: string[];
  replyLanguage: string;
  toolNames: string[];
  /**
   * Hook rows. Undefined until the user opens the Hooks section, and then not sent, so an agent saved without
   * touching hooks keeps the hooks stored on the server (including hooks defined by code).
   */
  hooks?: AgentHookDraft[];
  /**
   * Response schema section. Undefined until the user opens the section, and then not sent, so an agent saved without
   * touching it keeps the schema stored on the server. It is never part of the request body as such: the request
   * carries `responseSchema` or `clearResponseSchema` (see `buildResponseSchemaFields`).
   */
  responseSchema?: ResponseSchemaDraft;
  skillBindings: AdminAgentSkillBinding[];
  delegationTargetNames: string[];
  knowledgeBases: string[];
  tags: string[];
  risk: ToolRisk;
  requiresApproval: boolean;
  requiredRoles: string[];
  requiredProfiles: string[];
  ragPolicyId: string | null;
  memoryPolicyId: string | null;
  /** How the agent finds delegation targets. Sent as `delegationMode`; the server derives the legacy all-agents flag from it. */
  delegationMode: AgentDelegationMode;
  /** An API enum name, or empty for "not set". Not sent unless changed (see `buildReasoningFields`). */
  reasoningEffort: string;
  reasoningOutput: string;
  /** Reserve models in the order they are tried; empty (the default) turns the fallback off. Always sent for a native agent. */
  fallbackModels: AdminFallbackModel[];
  /**
   * Provider settings of this agent only, changed values only. Not sent as such: the request carries `providerOptions`
   * only when it differs from the stored map (see `buildProviderOptionsFields`).
   */
  providerOptions: ProviderOptionValues;
  /** Opt-in limits and abilities (see `buildAdvancedFields`); never sent as such. */
  advanced: AdvancedDraft;
}

export const emptyAgent: AgentDraft = {
  name: '',
  description: '',
  systemPrompt: '',
  timeContext: 'None',
  executionKind: 'lari',
  executionProfileId: null,
  providerConnectionId: null,
  // No provider is preselected: the field shows its placeholder until one is chosen.
  chatClientName: '',
  modelId: '',
  temperature: null,
  topP: null,
  topK: null,
  maxOutputTokens: null,
  maxIterations: null,
  maxToolCalls: null,
  maxRunSeconds: null,
  maxToolSeconds: null,
  toolLimits: [],
  maxRunCostUsd: null,
  maxDelegationDepth: null,
  isEnabled: true,
  disabledChannels: [],
  replyLanguage: 'pt-BR',
  toolNames: [],
  skillBindings: [],
  delegationTargetNames: [],
  knowledgeBases: [],
  tags: [],
  risk: ToolRisk.ReadOnly,
  requiresApproval: false,
  requiredRoles: [],
  requiredProfiles: [],
  ragPolicyId: null,
  memoryPolicyId: null,
  delegationMode: AgentDelegationMode.Explicit,
  reasoningEffort: REASONING_UNSET,
  reasoningOutput: REASONING_UNSET,
  fallbackModels: [],
  providerOptions: {},
  advanced: emptyAdvanced,
};

/** The draft the editor opens an existing agent with. */
export function draftFromAgent(agent: AdminAgent, agents: AdminAgent[]): AgentDraft {
  return {
    name: agent.name,
    description: agent.description,
    systemPrompt: agent.systemPrompt,
    timeContext: agent.timeContext ?? 'None',
    executionKind: agent.executionKind ?? 'lari',
    executionProfileId: agent.executionProfileId ?? null,
    providerConnectionId: agent.providerConnectionId ?? null,
    chatClientName: (agent.chatClientName ?? '').trim(),
    modelId: agent.modelId ?? '',
    temperature: agent.temperature,
    topP: agent.topP,
    topK: agent.topK,
    maxOutputTokens: agent.maxOutputTokens,
    maxIterations: agent.maxIterations ?? null,
    maxToolCalls: agent.maxToolCalls ?? null,
    maxRunSeconds: agent.maxRunSeconds ?? null,
    maxRunCostUsd: agent.maxRunCostUsd ?? null,
    maxDelegationDepth: agent.maxDelegationDepth ?? null,
    maxToolSeconds: agent.maxToolSeconds ?? null,
    toolLimits: (agent.toolLimits ?? []).map((limit) => ({ ...limit })),
    isEnabled: agent.isEnabled,
    disabledChannels: agent.disabledChannels ?? [],
    replyLanguage: agent.replyLanguage ?? 'pt-BR',
    toolNames: agent.toolNames || [],
    skillBindings: (agent.skillBindings || []).map((binding) => ({
      ...binding,
      toolOverride: binding.toolOverride || null,
    })),
    delegationTargetNames: (agent.delegationTargetIds || [])
      .map((id) => agents.find((candidate) => candidate.id === id)?.name)
      .filter((name): name is string => Boolean(name)),
    knowledgeBases: agent.knowledgeBases || [],
    tags: agent.tags || [],
    risk: agent.risk ?? ToolRisk.ReadOnly,
    requiresApproval: agent.requiresApproval ?? false,
    requiredRoles: agent.requiredRoles || [],
    requiredProfiles: agent.requiredProfiles || [],
    ragPolicyId: agent.ragPolicyId || null,
    memoryPolicyId: agent.memoryPolicyId || null,
    delegationMode: storedDelegationMode(agent),
    reasoningEffort: agent.reasoningEffort ?? REASONING_UNSET,
    reasoningOutput: agent.reasoningOutput ?? REASONING_UNSET,
    fallbackModels: fallbackModelsOf(agent),
    providerOptions: { ...(agent.providerOptions ?? {}) },
    advanced: advancedDraftFromAgent(agent),
  };
}

/** A changed limit, a clear flag for an emptied one, and nothing when unchanged or for a CLI agent. */
export function buildIterationLimitFields(
  draft: number | null,
  stored: number | null | undefined,
  isCliAgent: boolean,
): { maxIterations?: number; clearMaxIterations?: true } {
  if (isCliAgent || draft === (stored ?? null)) return {};
  return draft === null ? { clearMaxIterations: true } : { maxIterations: draft };
}

/** The tool call limit of a save request, with the same rules as the iteration limit. */
export function buildToolCallLimitFields(
  draft: number | null,
  stored: number | null | undefined,
  isCliAgent: boolean,
): { maxToolCalls?: number; clearMaxToolCalls?: true } {
  if (isCliAgent || draft === (stored ?? null)) return {};
  return draft === null ? { clearMaxToolCalls: true } : { maxToolCalls: draft };
}

/**
 * The draft of a new agent that starts from an existing one: every setting is copied, the name stays what the person typed
 * and the agent starts active. Hooks and the response schema are copied into the draft, because a new agent only gets
 * what the request carries.
 */
export function draftFromTemplate(source: AdminAgent, agents: AdminAgent[], name: string): AgentDraft {
  return {
    ...draftFromAgent(source, agents),
    name,
    isEnabled: true,
    ...(source.hooks?.length ? { hooks: source.hooks.map(hookToDraft) } : {}),
    ...(source.responseSchema ? { responseSchema: responseSchemaToDraft(source.responseSchema) } : {}),
  };
}
