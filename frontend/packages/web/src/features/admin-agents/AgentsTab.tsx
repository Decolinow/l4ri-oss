import { toolRiskDescription } from '../../utils/labels';
import React, { useCallback, useEffect, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  describeMissingFields,
  LariFormSection as FormSection,
  LariFormToggleField as FormToggleField,
} from '../../design-system/components/LariForm';
import {
  LariFormInput as FormInput,
  LariFormTextarea as FormTextarea,
  LariFormSelect as FormSelect,
  LariMultiSelect as MultiSelect,
  LariSettingToggle as SettingToggle,
  LariAlert,
  LariClampedText,
  LariDataTable as EntityTable,
  LariComboSelect,
  LariTabs,
} from '../../design-system/components';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useLariConfirm } from '../../design-system/hooks';
import {
  AdminAgent,
  AdminAgentSkillBinding,
  AdminSkill,
  AdminTool,
  AgentDelegationMode,
  AgentExecutionKind,
  AgentExecutionProfile,
  AgentKind,
  AgentProvider,
  HookCommandsInfo,
  MemoryPolicy,
  ModuleStatus,
  RagCollection,
  RagPolicy,
  ToolRisk,
  UserAccessProfile,
} from '../../types';
import { toggleValue } from '../admin/accessControl';
import { PERMISSIONS } from '../admin/adminPermissions';
import { useCanUse } from '../admin/useCanUse';
import { AccessProfileSelect } from '../admin-access-profiles/AccessProfileSelect';
import { useAccessProfiles } from '../admin-access-profiles/useAccessProfiles';
import { ModelParametersFields, supportsParameter } from './ModelParametersFields';
import { AgentChoiceField } from './AgentChoiceField';
import { EXECUTION_KIND_LABELS, describeAgentModel, permissionLabel } from './agentLabels';
import { SharedAgentView } from './SharedAgentView';
import { AgentOverrideBadge } from './AgentOverrideBadge';
import { ResetAgentButton, resetRowAction } from './ResetAgentButton';
import { HostDefaultHint } from './HostDefaultHint';
import { DELETE_HOST_REASON, hostDefaultOf, isHostAgent } from './agentOverrides';
import { AgentProviderSettings } from './AgentProviderSettings';
import { buildProviderOptionsFields, type ProviderOptionValues } from './agentProviderOptions';
import {
  DELEGATION_MODES,
  REASONING_NOT_SET_OPTION,
  REASONING_OUTPUTS,
  REASONING_UNSET,
  buildReasoningFields,
  fromReasoningOption,
  reasoningEffortChoices,
  storedDelegationMode,
} from './agentReasoning';
import {
  AgentHookDraft,
  HOOK_ACTION_LABELS,
  HOOK_CONDITION_HINT,
  HOOK_EVENT_TYPES,
  MAX_HOOKS_PER_AGENT,
  draftsToPayload,
  emptyHookDraft,
  hookToDraft,
  isHookableTool,
  validateHookDrafts,
} from './agentHooks';
import {
  ResponseSchemaDraft,
  buildResponseSchemaFields,
  responseSchemaToDraft,
  validateResponseSchemaDraft,
} from './agentResponseSchema';
import {
  AgentHierarchyTree,
  getAgentHierarchyLabel,
  getAgentHierarchyRole,
} from './AgentHierarchyTree';
import { Button, Flex, Tag, Tooltip, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import {
  DeleteOutlined,
  EyeOutlined,
  LockOutlined,
  PlusOutlined,
  ReloadOutlined,
  SaveOutlined,
} from '@ant-design/icons';
import { AgentGlyph, TopologyGlyph } from './agentGlyphs';
import { AgentEditorDialog, AgentEditorGroup, AgentEditorNav } from './AgentEditorDialog';
import { AgentEditorSummary, FromHostTag } from './AgentEditorSummary';
import { buildAgentEditorSummary, summarizeNames } from './agentEditorModel';
import './agentEditor.css';
import { humanize } from '../../utils/labels';

interface AgentDraft {
  name: string;
  description: string;
  systemPrompt: string;
  executionKind: AgentExecutionKind;
  executionProfileId: string | null;
  providerConnectionId: string | null;
  chatClientName: string;
  modelId: string;
  temperature: number | null;
  topP: number | null;
  topK: number | null;
  maxOutputTokens: number | null;
  isEnabled: boolean;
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
  /**
   * Provider settings of this agent only, changed values only. Not sent as such: the request carries `providerOptions`
   * only when it differs from the stored map (see `buildProviderOptionsFields`).
   */
  providerOptions: ProviderOptionValues;
}

const emptyAgent: AgentDraft = {
  name: '',
  description: '',
  systemPrompt: '',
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
  isEnabled: true,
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
  providerOptions: {},
};

interface ToolModuleGroup {
  key: string;
  label: string;
  tools: AdminTool[];
  permissions: string[];
}

function formatModuleName(moduleName: string) {
  return moduleName.replace(/[-_]+/g, ' ').replace(/\b\w/g, (character) => character.toUpperCase());
}

const executionKindLabels = EXECUTION_KIND_LABELS;

function normalizeProviderName(providerName: string) {
  return providerName.trim().toLowerCase();
}

function groupToolsByModule(tools: AdminTool[], modules: ModuleStatus[]): ToolModuleGroup[] {
  const moduleLabels = new Map(
    modules.map((module) => [module.name.toLowerCase(), module.displayName])
  );
  const groups = new Map<string, { label: string; tools: AdminTool[]; permissions: Set<string> }>();

  tools.forEach((tool) => {
    const ownerModule = tool.ownerModule?.trim().toLowerCase();
    const key =
      ownerModule || (tool.source === 'Api' || tool.source === 'Mcp' ? 'integrations' : 'core');
    const label = ownerModule
      ? moduleLabels.get(ownerModule) || formatModuleName(ownerModule)
      : key === 'integrations'
        ? 'Tenant integrations'
        : 'Core platform';
    const group = groups.get(key) || {
      label,
      tools: [],
      permissions: new Set<string>(),
    };

    group.tools.push(tool);
    (tool.requiredPermissions || []).forEach((permission) => group.permissions.add(permission));
    groups.set(key, group);
  });

  return Array.from(groups.entries())
    .sort(([, left], [, right]) => left.label.localeCompare(right.label))
    .map(([key, group]) => ({
      key,
      label: group.label,
      tools: group.tools.sort((left, right) =>
        (left.displayName || left.name).localeCompare(right.displayName || right.name)
      ),
      permissions: Array.from(group.permissions).sort(),
    }));
}

/** The two views of the Agents screen; the address keeps the choice as `?view=`. */
export type AgentsViewId = 'agents' | 'hierarchy';

export function AgentsTab({
  view: controlledView,
  onViewChange,
  agents,
  onAgentsChange,
  tools,
  onToolsChange,
  modules,
  ragCollections,
  onNotice,
  onError,
}: {
  /** The open view (address `?view=`); when omitted the tab keeps it itself, starting on the agent list. */
  view?: AgentsViewId;
  onViewChange?: (view: AgentsViewId) => void;
  agents: AdminAgent[];
  onAgentsChange: (agents: AdminAgent[]) => void;
  /** Kept for callers that still pass it; the access profiles come from their own list now. */
  users?: UserAccessProfile[];
  tools: AdminTool[];
  onToolsChange: (tools: AdminTool[]) => void;
  modules: ModuleStatus[];
  ragCollections: RagCollection[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const { apiFetch } = useAuth();
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  // The profiles an agent can require come from the access-profile list, which needs the permission to manage them.
  const canListProfiles = useCanUse()(PERMISSIONS.profilesManage);
  const accessProfiles = useAccessProfiles(canListProfiles);
  const [agentProviders, setAgentProviders] = useState<AgentProvider[]>([]);
  const [executionProfiles, setExecutionProfiles] = useState<AgentExecutionProfile[]>([]);
  const [skills, setSkills] = useState<AdminSkill[]>([]);
  const [ragPolicies, setRagPolicies] = useState<RagPolicy[]>([]);
  const [memoryPolicies, setMemoryPolicies] = useState<MemoryPolicy[]>([]);
  const [editingAgent, setEditingAgent] = useState<AdminAgent | null>(null);
  const [agentDraft, setAgentDraft] = useState(emptyAgent);
  // The draft as the editor opened it: the editor is "dirty" when the draft differs, so Escape on an untouched form closes at once.
  const [savedDraft, setSavedDraft] = useState(emptyAgent);
  const [touched, setTouched] = useState<Record<string, boolean>>({});
  const [isSaving, setIsSaving] = useState(false);
  const [showEditor, setShowEditor] = useState(false);
  const [hookCommands, setHookCommands] = useState<HookCommandsInfo>({ allowed: false, commands: [] });
  const [hookError, setHookError] = useState<string | null>(null);
  const [ownView, setOwnView] = useState<AgentsViewId>('agents');
  const view = controlledView ?? ownView;
  const changeView = useCallback((next: AgentsViewId) => {
    setOwnView(next);
    onViewChange?.(next);
  }, [onViewChange]);

  useEffect(() => {
    Promise.all([
      requestJson('/api/admin/tools'),
      requestJson('/api/admin/skills').catch(() => []),
      requestJson('/api/admin/agent-providers'),
      requestJson('/api/admin/rag/policies').catch(() => []),
      requestJson('/api/admin/memory/policies').catch(() => []),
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
          setRagPolicies(ragPoliciesData);
          setMemoryPolicies(memoryPoliciesData);
        }
      )
      .catch((loadError) =>
        onError(
          loadError instanceof Error ? loadError.message : 'Failed to refresh providers and tools.'
        )
      );
    // Refetch whenever this tab mounts (equivalent to the previous
    // `tab === 'agents'` guard), not on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const [providerOptionsNotice, setProviderOptionsNotice] = useState<string | null>(null);

  const beginAgent = (agent?: AdminAgent) => {
    setEditingAgent(agent || null);
    setHookError(null);
    const opened: AgentDraft = agent
        ? {
            name: agent.name,
            description: agent.description,
            systemPrompt: agent.systemPrompt,
            executionKind: agent.executionKind ?? 'lari',
            executionProfileId: agent.executionProfileId ?? null,
            providerConnectionId: agent.providerConnectionId ?? null,
            chatClientName: (agent.chatClientName ?? '').trim(),
            modelId: agent.modelId,
            temperature: agent.temperature,
            topP: agent.topP,
            topK: agent.topK,
            maxOutputTokens: agent.maxOutputTokens,
            isEnabled: agent.isEnabled,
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
            providerOptions: { ...(agent.providerOptions ?? {}) },
          }
        : emptyAgent;
    setAgentDraft(opened);
    setSavedDraft(opened);
    setTouched({});
    setProviderOptionsNotice(null);
    setShowEditor(true);
  };

  const closeEditor = () => setShowEditor(false);

  // Dirty means the draft differs from what the editor opened with (hooks and the response schema stay undefined until touched).
  const isDirty = showEditor && JSON.stringify(agentDraft) !== JSON.stringify(savedDraft);

  // Escape, the close icon, the backdrop and Cancel all ask before they throw away typed changes.
  const requestCloseEditor = async () => {
    if (isDirty && !(await confirm('Your changes have not been saved.', {
      title: 'Discard changes?',
      confirmLabel: 'Discard changes',
      cancelLabel: 'Keep editing',
    }))) return;
    closeEditor();
  };
  const touch = (field: string) => setTouched((current) => (current[field] ? current : { ...current, [field]: true }));

  const saveAgent = async () => {
    setHookError(null);
    if (agentDraft.hooks) {
      const problem = validateHookDrafts(agentDraft.hooks);
      if (problem) {
        setHookError(problem);
        return;
      }
    }
    setIsSaving(true);
    onError(null);
    try {
      // The hook rows are converted to the request shape; with the section untouched no `hooks` field is sent and
      // the server keeps the stored hooks.
      const {
        hooks: hookRows,
        responseSchema: schemaDraft,
        reasoningEffort: _effort,
        reasoningOutput: _output,
        providerOptions: providerOptionsDraft,
        ...rest
      } = agentDraft;
      const requestBody = {
        ...rest,
        ...(hookRows ? { hooks: draftsToPayload(hookRows) } : {}),
        ...buildResponseSchemaFields(schemaDraft, editingAgent?.responseSchema, agentDraft.executionKind !== 'lari'),
        ...buildReasoningFields(agentDraft, editingAgent ?? undefined, agentDraft.executionKind !== 'lari'),
        ...buildProviderOptionsFields(providerOptionsDraft, editingAgent?.providerOptions, agentDraft.executionKind !== 'lari'),
      };
      const saved = await requestJson(
        editingAgent ? `/api/admin/agents/${editingAgent.id}` : '/api/admin/agents',
        {
          method: editingAgent ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(requestBody),
        }
      );
      const exists = agents.some((agent) => agent.id === saved.id);
      onAgentsChange(
        exists
          ? agents.map((agent) => (agent.id === saved.id ? saved : agent))
          : [...agents, saved].sort((left, right) => left.name.localeCompare(right.name))
      );
      setEditingAgent(saved);
      closeEditor();
      onNotice(`Agent ${saved.name} saved.`);
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Failed to save agent.';
      // Hook problems (an unparsable condition, an unknown tool, a command hook that is not allowed) are also shown
      // next to the hooks they belong to.
      if (/\bhooks?\b/i.test(message)) {
        setHookError(message);
      }
      onError(message);
    } finally {
      setIsSaving(false);
    }
  };

  // The hooks the editor shows: the draft once the person has changed one, otherwise what the server stores. Editing any
  // hook (or adding or removing one) copies the stored list into the draft first, so the others are kept and sent back;
  // an agent saved without touching hooks sends none and the server keeps the stored hooks, including hooks defined in code.
  const storedHookDrafts = () => (editingAgent?.hooks ?? []).map(hookToDraft);

  const updateHook = (index: number, patch: Partial<AgentHookDraft>) =>
    setAgentDraft((current) => ({
      ...current,
      hooks: (current.hooks ?? storedHookDrafts()).map((hook, position) =>
        position === index ? { ...hook, ...patch } : hook
      ),
    }));

  const removeHook = (index: number) =>
    setAgentDraft((current) => ({
      ...current,
      hooks: (current.hooks ?? storedHookDrafts()).filter((_, position) => position !== index),
    }));

  const addHook = () =>
    setAgentDraft((current) => ({
      ...current,
      hooks: [...(current.hooks ?? storedHookDrafts()), emptyHookDraft()],
    }));

  const updateResponseSchema = (patch: Partial<ResponseSchemaDraft>) =>
    setAgentDraft((current) => ({
      ...current,
      responseSchema: { ...(current.responseSchema ?? responseSchemaToDraft(editingAgent?.responseSchema)), ...patch },
    }));

  const deleteAgent = async (agent: AdminAgent) => {
    if (!(await confirm(`Delete the agent ${agent.name}?`, { title: 'Delete agent' }))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(`/api/admin/agents/${agent.id}`, {
        method: 'DELETE',
      });
      if (!response.ok) throw new Error('Could not delete the agent.');
      onAgentsChange(agents.filter((candidate) => candidate.id !== agent.id));
      if (editingAgent?.id === agent.id) {
        setEditingAgent(null);
        closeEditor();
      }
      onNotice('Agent deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete.');
    } finally {
      setIsSaving(false);
    }
  };

  const resetAgentToModuleDefault = async (agent: AdminAgent) => {
    if (!agent.hasModuleDefault) {
      onError('This module agent has no registered library default.');
      return;
    }
    if (
      !(await confirm(
        `This removes the tenant customizations of ${agent.name}. Its enabled or disabled state is kept.`,
        { title: `Reset ${agent.name} to the module default?`, confirmLabel: 'Reset' }
      ))
    )
      return;

    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(`/api/admin/agents/${agent.id}/reset`, {
        method: 'POST',
      });
      onAgentsChange(agents.map((candidate) => (candidate.id === saved.id ? saved : candidate)));
      setEditingAgent(null);
      closeEditor();
      onNotice(`${saved.name} reset to the module default.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to reset the module agent.');
    } finally {
      setIsSaving(false);
    }
  };

  // Reset to default of a host-defined agent: removes this tenant's override (204) and reloads the list, which now
  // shows the host values again. A run in progress keeps the definition it started with.
  const resetHostAgentOverride = async (agent: AdminAgent) => {
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/agents/${agent.id}/override`, { method: 'DELETE' });
      if (!response.ok) {
        const body = await response.json().catch(() => null);
        throw new Error(body?.message ?? 'Could not reset the agent.');
      }
      onAgentsChange(await requestJson('/api/admin/agents'));
      if (editingAgent?.id === agent.id) {
        setEditingAgent(null);
        closeEditor();
      }
      onNotice(`${agent.name} was reset to the host configuration.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to reset the agent.');
    }
  };

  // The DefaultAgent of the host may stay "automatic": no provider and no model, resolved per tenant at run time.
  const isHostEditing = Boolean(editingAgent && isHostAgent(editingAgent) && editingAgent.origin === 'host');
  const automaticProviderAllowed = isHostEditing && editingAgent?.kind === AgentKind.BuiltInDefaultOrchestrator;
  // "Host default: X" under a customized field; undefined (no hint at all) for every other field.
  const hostHint = (field: string) =>
    isHostEditing && editingAgent && hostDefaultOf(editingAgent, field) ? (
      <HostDefaultHint
        agent={editingAgent}
        field={field}
        onReset={(patch) => setAgentDraft((current) => ({ ...current, ...patch }))}
      />
    ) : undefined;

  const selectedAgentProvider = agentProviders.find(
    (provider) =>
      normalizeProviderName(provider.name) === normalizeProviderName(agentDraft.chatClientName)
  );
  const selectedAgentModel = selectedAgentProvider?.models.find(
    (model) => model.id === agentDraft.modelId
  );
  const isCliAgent = agentDraft.executionKind !== 'lari';
  const effortChoices = reasoningEffortChoices(selectedAgentModel);
  const reasoningEffortHint = effortChoices.declared
    ? 'The levels this model declares. A level the provider does not accept is adjusted to the nearest one.'
    : 'The model does not declare its levels, so every level is offered. A provider that does not know a level ignores or adjusts it.';
  // A CLI agent takes no response schema (the API refuses one), so its draft never blocks Save.
  const responseSchemaProblem = isCliAgent ? null : validateResponseSchemaDraft(agentDraft.responseSchema);
  const responseSchemaDraft = agentDraft.responseSchema ?? responseSchemaToDraft(editingAgent?.responseSchema);
  // An empty field is reported by the footer ("Response schema: ...") rather than flagged red before the user typed.
  const responseSchemaNameError = responseSchemaProblem?.field === 'name' && responseSchemaDraft.name.trim()
    ? responseSchemaProblem.message : undefined;
  const responseSchemaTextError = responseSchemaProblem?.field === 'schema' && responseSchemaDraft.schemaText.trim()
    ? responseSchemaProblem.message : undefined;
  const profilesForKind = executionProfiles.filter(
    (profile) => profile.executionKind === agentDraft.executionKind
  );
  const selectedProfile = profilesForKind.find(
    (profile) => profile.profileId === agentDraft.executionProfileId
  );
  const selectedConnection = selectedProfile?.connections.find(
    (connection) => connection.id === agentDraft.providerConnectionId
  );
  const executionKindOptions: AgentExecutionKind[] = [
    'lari',
    ...Array.from(new Set(executionProfiles.map((profile) => profile.executionKind))),
  ];
  // Keep an existing agent's type visible even when this host no longer offers it.
  if (!executionKindOptions.includes(agentDraft.executionKind)) {
    executionKindOptions.push(agentDraft.executionKind);
  }
  const toolModuleGroups = groupToolsByModule(tools, modules);
  const accessProfilesHint = [
    canListProfiles
      ? 'Users who hold at least one of these profiles can run the agent. Administrators can always run it.'
      : 'Listing access profiles needs the permission to manage users and access profiles. The current choice is kept.',
    agentDraft.requiredRoles.length > 0 ? `The host also limits this agent to the roles ${summarizeNames(agentDraft.requiredRoles)}, set in its code.` : '',
  ].filter(Boolean).join(' ');
  const agentTagOptions = Array.from(
    new Set(
      [...agents.flatMap((agent) => agent.tags || []), ...agentDraft.tags]
        .map((tag) => tag.trim())
        .filter(Boolean)
    )
  )
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  const selectAgentModel = (modelId: string) => {
    const model = selectedAgentProvider?.models.find((candidate) => candidate.id === modelId);
    setAgentDraft((current) => ({
      ...current,
      modelId,
      temperature: supportsParameter(model, 'temperature') ? current.temperature : null,
      topP: supportsParameter(model, 'top_p') ? current.topP : null,
      topK: supportsParameter(model, 'top_k') ? current.topK : null,
      maxOutputTokens: supportsParameter(model, 'max_tokens') ? current.maxOutputTokens : null,
    }));
  };

  const isReadOnlyView = Boolean(editingAgent?.isShared && editingAgent.origin === undefined);
  // The note at the top of the dialog is a one-line summary; the name lists and the explanation open on demand.
  const editorSummary = buildAgentEditorSummary(editingAgent, agents, isHostEditing);
  const editorSections = [
    { id: 'agent-editor-identity', label: 'Identity and model' },
    { id: 'agent-editor-instructions', label: 'Instructions' },
    ...(isCliAgent ? [] : [{ id: 'agent-editor-model', label: 'Model settings' }]),
    { id: 'agent-editor-tools', label: 'Tools and skills' },
    { id: 'agent-editor-knowledge', label: 'Knowledge and memory' },
    { id: 'agent-editor-delegation', label: 'Delegation' },
    { id: 'agent-editor-governance', label: 'Governance and security' },
  ];

  const modelHint = (() => {
    if (selectedAgentProvider && selectedAgentProvider.models.length === 0) {
      return <>The provider model catalog is unavailable. Enter a model id manually. {hostHint('modelId')}</>;
    }
    if (!selectedAgentProvider && !automaticProviderAllowed) {
      return <>Choose a provider to pick from its models, or type a model id. {hostHint('modelId')}</>;
    }
    return hostHint('modelId');
  })();
  const modelPlaceholder = selectedAgentProvider ? 'Select a model' : automaticProviderAllowed ? 'Automatic' : 'Model id';

  const hookRows = agentDraft.hooks ?? storedHookDrafts();

  const editorFooter = isReadOnlyView ? undefined : (
    <FormFooter
      blockedReason={describeMissingFields([
        !agentDraft.name.trim() && 'Name',
        isCliAgent ? !selectedProfile && 'Profile' : !automaticProviderAllowed && !agentDraft.chatClientName.trim() && 'Model provider',
        isCliAgent && !selectedConnection && 'Connection',
        !automaticProviderAllowed && !agentDraft.modelId.trim() && 'Model',
        !agentDraft.description.trim() && 'Description',
      ]) ?? (responseSchemaProblem ? `Response schema: ${responseSchemaProblem.message}` : undefined)}
      onCancel={() => void requestCloseEditor()}
      start={isDirty ? (
        <span className="agent-editor__dirty" role="status">
          <span className="agent-editor__dirty-dot" aria-hidden="true" />
          Unsaved changes
        </span>
      ) : undefined}
      danger={editingAgent ? (
        <>
          {!isHostEditing && (
            <Button
              type="text"
              danger
              icon={<DeleteOutlined />}
              onClick={() => deleteAgent(editingAgent)}
              title="Delete agent"
              aria-label="Delete agent"
            >
              Delete
            </Button>
          )}
          {isHostEditing && (
            <ResetAgentButton agent={editingAgent} onReset={resetHostAgentOverride} disabled={isSaving} />
          )}
          {editingAgent.kind === AgentKind.Module && editingAgent.hasModuleDefault && (
            <Button
              type="text"
              danger
              icon={<ReloadOutlined />}
              onClick={() => void resetAgentToModuleDefault(editingAgent)}
              disabled={isSaving}
              title="Reset to module default"
            >
              Reset to module default
            </Button>
          )}
        </>
      ) : undefined}
    >
      <Button
        type="primary"
        icon={<SaveOutlined />}
        onClick={saveAgent}
        loading={isSaving}
        disabled={
          isSaving ||
          !agentDraft.name.trim() ||
          !agentDraft.description.trim() ||
          (!automaticProviderAllowed && !agentDraft.modelId.trim()) ||
          Boolean(responseSchemaProblem) ||
          (isCliAgent ? !selectedProfile || !selectedConnection : !automaticProviderAllowed && !agentDraft.chatClientName.trim())
        }
      >
        Save agent
      </Button>
    </FormFooter>
  );

  const hierarchyCounts = (agent: AdminAgent) => {
    const parents = (agent.parentAgentIds || []).length;
    const children = (agent.childAgentIds || agent.delegationTargetIds || []).length;
    return `${parents} parent${parents === 1 ? '' : 's'} · ${children} delegated`;
  };

  return (
    <>
      {/* Both panels stay mounted once opened and the inactive one is hidden, so the table's search and sort survive a switch. */}
      <LariTabs
        keepMounted
        ariaLabel="Agent views"
        activeId={view}
        onChange={(id) => changeView(id as AgentsViewId)}
        tabs={[
          {
            id: 'agents',
            label: 'Agents',
            icon: <AgentGlyph />,
            count: agents.length,
            children: (
              <EntityTable
                newLabel="New agent"
                onNew={() => beginAgent()}
                items={agents}
                getKey={(agent) => agent.id}
                onEdit={(agent) => beginAgent(agent)}
                onDelete={(agent) => deleteAgent(agent)}
                getRowLabel={(agent) => agent.name}
                canEdit={(agent) => !agent.isShared || agent.origin === 'host'}
                canDelete={(agent) => !agent.isShared}
                rowActions={(agent) => {
                  if (agent.origin === 'host') {
                    return [
                      resetRowAction(agent, resetHostAgentOverride),
                      {
                        key: 'delete-host-agent',
                        label: 'Delete',
                        icon: <DeleteOutlined />,
                        danger: true,
                        disabled: true,
                        disabledReason: DELETE_HOST_REASON,
                        onClick: () => undefined,
                      },
                    ];
                  }
                  // An agent that cannot be edited still has one visible primary action: open it to read.
                  return agent.isShared
                    ? [{ key: 'view', label: 'View', icon: <EyeOutlined />, primary: true, onClick: () => beginAgent(agent) }]
                    : [];
                }}
                getSearchText={(agent) => `${agent.name} ${agent.chatClientName} ${agent.modelId}`}
                searchPlaceholder="Search agents…"
                columns={[
                  {
                    header: 'Agent',
                    sortValue: (agent) => agent.name,
                    render: (agent) => (
                      <div className="agent-list__cell">
                        <AgentGlyph />
                        <div className="agent-list__cell-text">
                          <div className="agent-list__title-row">
                            <Typography.Text strong>{agent.name}</Typography.Text>
                            <AgentOverrideBadge agent={agent} />
                            {agent.kind === AgentKind.Module && (
                              <Tag>{agent.isCustomized ? 'Customized module agent' : 'Module default'}</Tag>
                            )}
                          </div>
                          <Typography.Text type="secondary"><LariClampedText text={agent.description} lines={1} maxWidth={340} /></Typography.Text>
                        </div>
                      </div>
                    ),
                  },
                  {
                    header: 'Provider / Model',
                    sortValue: (agent) => agent.chatClientName,
                    render: (agent) => {
                      const model = describeAgentModel(agent);
                      const [provider, ...rest] = model.split(" · ");
                      return (
                        <span className="agent-list__model" title={model}>
                          <span className="agent-list__model-line">{provider}</span>
                          {rest.length > 0 ? <span className="agent-list__model-line">{rest.join(" · ")}</span> : null}
                        </span>
                      );
                    },
                  },
                  {
                    header: 'Hierarchy',
                    render: (agent) => (
                      <div className="agent-list__hierarchy">
                        <Tag>{getAgentHierarchyLabel(agent)}</Tag>
                        <span className="agent-list__counts" title={hierarchyCounts(agent)}>{hierarchyCounts(agent)}</span>
                      </div>
                    ),
                  },
                  {
                    header: 'Status',
                    kind: 'status',
                    sortValue: (agent) => (agent.isEnabled ? 1 : 0),
                    render: (agent) => (
                      <LariStatusTag status={agent.isEnabled ? 'Enabled' : 'Disabled'} />
                    ),
                  },
                ]}
              />
            ),
          },
          {
            id: 'hierarchy',
            label: 'Delegation hierarchy',
            icon: <TopologyGlyph />,
            // A node opens that agent's editor on the Agents view, where the list the agent belongs to is.
            children: (
              <AgentHierarchyTree
                agents={agents}
                onSelect={(agent) => { changeView('agents'); beginAgent(agent); }}
                onOpenAgents={() => changeView('agents')}
              />
            ),
          },
        ]}
      />

      {showEditor && (
        <AgentEditorDialog
          title={editingAgent ? 'Edit agent' : 'New agent'}
          onClose={() => void requestCloseEditor()}
          footer={editorFooter}
        >
          {isReadOnlyView && editingAgent ? (
            // A host that does not report the origin cannot customize its agents: read-only, as before.
            <SharedAgentView agent={editingAgent} agents={agents} />
          ) : (
            <div className="agent-editor__layout">
              <AgentEditorNav sections={editorSections} />
              <div className="agent-editor__content">
                <AgentEditorSummary model={editorSummary} />
                <AgentEditorGroup id="agent-editor-identity">
                  <FormSection title="Identity and model">
                    <FormGrid columns={2}>
                      <FormField
                        label="Name"
                        required
                        className={isHostEditing ? 'agent-editor__field--host' : undefined}
                        hint={isHostEditing ? <><FromHostTag /> The name cannot be changed.</> : undefined}
                        error={touched.name && !agentDraft.name.trim() ? 'Enter a name.' : undefined}
                      >
                        <FormInput
                          value={agentDraft.name}
                          disabled={isHostEditing}
                          prefix={isHostEditing ? <LockOutlined aria-hidden="true" /> : undefined}
                          onBlur={() => touch('name')}
                          onChange={(event) =>
                            setAgentDraft({
                              ...agentDraft,
                              name: event.target.value,
                            })
                          }
                        />
                      </FormField>
                      {executionKindOptions.length > 1 && (
                        <FormField label="Execution type">
                          <FormSelect
                            aria-label="Execution type"
                            value={agentDraft.executionKind}
                            onChange={(event) =>
                              setAgentDraft({
                                ...agentDraft,
                                executionKind: event.target.value as AgentExecutionKind,
                                executionProfileId: null,
                                providerConnectionId: null,
                                modelId: '',
                                temperature: null,
                                topP: null,
                                topK: null,
                                maxOutputTokens: null,
                              })
                            }
                          >
                            {executionKindOptions.map((kind) => (
                              <option key={kind} value={kind}>
                                {executionKindLabels[kind] ?? kind}
                              </option>
                            ))}
                          </FormSelect>
                        </FormField>
                      )}
                      {isCliAgent ? (
                        <>
                          <FormField label="Profile" required>
                            <FormSelect
                              aria-label="Execution profile"
                              value={agentDraft.executionProfileId ?? ''}
                              onChange={(event) =>
                                setAgentDraft({
                                  ...agentDraft,
                                  executionProfileId: event.target.value || null,
                                  providerConnectionId: null,
                                  modelId: '',
                                })
                              }
                            >
                              <option value="">
                                {profilesForKind.length === 0
                                  ? 'No profile available'
                                  : 'Select a profile'}
                              </option>
                              {agentDraft.executionProfileId && !selectedProfile && (
                                <option value={agentDraft.executionProfileId}>
                                  {agentDraft.executionProfileId} (unavailable)
                                </option>
                              )}
                              {profilesForKind.map((profile) => (
                                <option key={profile.profileId} value={profile.profileId}>
                                  {profile.profileId}
                                </option>
                              ))}
                            </FormSelect>
                          </FormField>
                          <FormField label="Connection" required>
                            <FormSelect
                              aria-label="Provider connection"
                              value={agentDraft.providerConnectionId ?? ''}
                              disabled={!selectedProfile}
                              onChange={(event) =>
                                setAgentDraft({
                                  ...agentDraft,
                                  providerConnectionId: event.target.value || null,
                                  modelId: '',
                                })
                              }
                            >
                              <option value="">Select a connection</option>
                              {agentDraft.providerConnectionId && !selectedConnection && (
                                <option value={agentDraft.providerConnectionId}>
                                  {agentDraft.providerConnectionId} (unavailable)
                                </option>
                              )}
                              {selectedProfile?.connections.map((connection) => (
                                <option key={connection.id} value={connection.id}>
                                  {connection.id} ({connection.provider})
                                </option>
                              ))}
                            </FormSelect>
                          </FormField>
                          <FormField
                            label="Model"
                            required
                            hint={selectedConnection
                              ? (selectedConnection.models.length === 0
                                ? 'The connection lists no models. Enter a model id manually.'
                                : undefined)
                              : 'Choose a connection to pick from its models, or type a model id.'}
                          >
                            <LariComboSelect
                              aria-label="Model"
                              value={agentDraft.modelId}
                              options={(selectedConnection?.models ?? []).map((model) => ({
                                value: model.id,
                                label: model.name && model.name !== model.id ? `${model.name} (${model.id})` : model.id,
                              }))}
                              customLabel="Custom model id…"
                              customPlaceholder="Enter the model id"
                              placeholder={selectedConnection ? 'Select a model' : 'Model id'}
                              onChange={(modelId) => setAgentDraft({ ...agentDraft, modelId })}
                            />
                          </FormField>
                        </>
                      ) : (
                        <>
                          <FormField
                            label="Provider"
                            required={!automaticProviderAllowed}
                            hint={hostHint('chatClientName')}
                            error={touched.provider && !automaticProviderAllowed && !agentDraft.chatClientName.trim() ? 'Choose a provider.' : undefined}
                          >
                            <FormSelect
                              aria-label="Provider"
                              onBlur={() => touch('provider')}
                              allowClear={false}
                              value={agentDraft.chatClientName}
                              onChange={(event) => {
                                const provider = agentProviders.find(
                                  (candidate) =>
                                    normalizeProviderName(candidate.name) ===
                                    normalizeProviderName(event.target.value)
                                );
                                // Provider settings belong to the provider they were set for.
                                const clearedCount = Object.keys(agentDraft.providerOptions).length;
                                setProviderOptionsNotice(clearedCount > 0
                                  ? `Cleared ${clearedCount} provider setting${clearedCount === 1 ? '' : 's'} of the previous provider.`
                                  : null);
                                setAgentDraft({
                                  ...agentDraft,
                                  chatClientName: provider?.name || event.target.value,
                                  modelId: (provider?.defaultModelId
                                    && provider.models.some((model) => model.id === provider.defaultModelId)
                                    ? provider.defaultModelId
                                    : provider?.models[0]?.id) || '',
                                  temperature: null,
                                  topP: null,
                                  topK: null,
                                  maxOutputTokens: null,
                                  providerOptions: {},
                                });
                              }}
                            >
                              <option value="">
                                {automaticProviderAllowed
                                  ? 'Automatic (first configured provider)'
                                  : agentProviders.length === 0 ? 'No provider configured' : 'Select a model provider'}
                              </option>
                              {agentProviders.map((provider) => (
                                <option key={provider.name} value={provider.name}>
                                  {provider.name}
                                </option>
                              ))}
                            </FormSelect>
                          </FormField>
                          <FormField label="Model" required={!automaticProviderAllowed} hint={modelHint}>
                            <LariComboSelect
                              aria-label="Model"
                              value={agentDraft.modelId}
                              options={(selectedAgentProvider?.models ?? []).map((model) => ({
                                value: model.id,
                                label: model.name && model.name !== model.id ? `${model.name} (${model.id})` : model.id,
                              }))}
                              customLabel="Custom model id…"
                              customPlaceholder="Enter the model id"
                              placeholder={modelPlaceholder}
                              onChange={selectAgentModel}
                            />
                          </FormField>
                        </>
                      )}
                      <FormField
                        label="Description"
                        required
                        span={2}
                        hint={hostHint('description')}
                        error={touched.description && !agentDraft.description.trim() ? 'Describe what the agent is for.' : undefined}
                      >
                        <FormTextarea
                          value={agentDraft.description}
                          onBlur={() => touch('description')}
                          autoSize={{ minRows: 2, maxRows: 6 }}
                          onChange={(event) =>
                            setAgentDraft({
                              ...agentDraft,
                              description: event.target.value,
                            })
                          }
                        />
                      </FormField>
                      <FormField label="Tags" span={2} hint={hostHint('tags')}>
                        <MultiSelect
                          aria-label="Agent tags"
                          placeholder="Select or add tags"
                          searchPlaceholder="Search or add a tag"
                          allowCustomValues
                          options={agentTagOptions}
                          value={agentDraft.tags}
                          onChange={(tags) =>
                            setAgentDraft({
                              ...agentDraft,
                              tags,
                            })
                          }
                        />
                      </FormField>
                    </FormGrid>
                    <div className="agent-editor__setting">
                      <SettingToggle
                        title="Agent active"
                        description="Turn this off to stop using the agent without deleting it."
                        checked={agentDraft.isEnabled}
                        onChange={(isEnabled) => setAgentDraft({ ...agentDraft, isEnabled })}
                      />
                    </div>
                  </FormSection>
                </AgentEditorGroup>

                <AgentEditorGroup id="agent-editor-instructions">
                  <FormSection title="Instructions">
                    <FormGrid columns={1}>
                      <FormField label="System prompt" span={2} hint={hostHint('systemPrompt')}>
                        <FormTextarea
                          value={agentDraft.systemPrompt}
                          onChange={(event) =>
                            setAgentDraft({
                              ...agentDraft,
                              systemPrompt: event.target.value,
                            })
                          }
                          rows={7}
                        />
                      </FormField>
                    </FormGrid>
                  </FormSection>
                </AgentEditorGroup>

                {!isCliAgent && (
                  <AgentEditorGroup id="agent-editor-model" title="Model settings">
                    {!isCliAgent && (
                      <FormSection title="Model parameters" description="Leave a field empty to use the model default.">
                        <ModelParametersFields
                          values={{
                            temperature: agentDraft.temperature,
                            topP: agentDraft.topP,
                            topK: agentDraft.topK,
                            maxOutputTokens: agentDraft.maxOutputTokens,
                          }}
                          selectedModel={selectedAgentModel}
                          onChange={(patch) => setAgentDraft({ ...agentDraft, ...patch })}
                        />
                      </FormSection>
                    )}

                    {!isCliAgent && (
                      <FormSection
                        title="Reasoning"
                        description="Asks the model to think before it answers. Leave both on 'Not set' to send no reasoning request: the provider default applies and cost does not change."
                      >
                        <FormGrid columns={2}>
                          <FormField label="Reasoning effort" hint={reasoningEffortHint}>
                            <FormSelect
                              aria-label="Reasoning effort"
                              value={agentDraft.reasoningEffort || REASONING_NOT_SET_OPTION}
                              onChange={(event) =>
                                setAgentDraft({ ...agentDraft, reasoningEffort: fromReasoningOption(event.target.value) })}
                            >
                              <option value={REASONING_NOT_SET_OPTION}>Not set (provider default)</option>
                              {agentDraft.reasoningEffort
                                && !effortChoices.choices.some((choice) => choice.value === agentDraft.reasoningEffort) && (
                                <option value={agentDraft.reasoningEffort}>
                                  {agentDraft.reasoningEffort} (not offered by this model)
                                </option>
                              )}
                              {effortChoices.choices.map((choice) => (
                                <option key={choice.value} value={choice.value}>{choice.label}</option>
                              ))}
                            </FormSelect>
                          </FormField>
                          <FormField
                            label="Reasoning output"
                            hint="How much of the reasoning the provider returns. Only some providers honor it (Anthropic, Amazon Bedrock, Vertex AI, Gemini); the others ignore it."
                          >
                            <FormSelect
                              aria-label="Reasoning output"
                              value={agentDraft.reasoningOutput || REASONING_NOT_SET_OPTION}
                              onChange={(event) =>
                                setAgentDraft({ ...agentDraft, reasoningOutput: fromReasoningOption(event.target.value) })}
                            >
                              <option value={REASONING_NOT_SET_OPTION}>Not set (provider default)</option>
                              {REASONING_OUTPUTS.map((choice) => (
                                <option key={choice.value} value={choice.value}>{choice.label}</option>
                              ))}
                            </FormSelect>
                          </FormField>
                        </FormGrid>
                      </FormSection>
                    )}

                    {!isCliAgent && (
                      <AgentProviderSettings
                        key={editingAgent?.id ?? 'new-agent'}
                        provider={agentDraft.chatClientName}
                        values={agentDraft.providerOptions}
                        onChange={(providerOptions) => setAgentDraft((current) => ({ ...current, providerOptions }))}
                        onPruned={(providerOptions) => {
                          // Dropping a stale stored setting on load is not an edit: it must not make Cancel ask about unsaved changes.
                          setAgentDraft((current) => ({ ...current, providerOptions }));
                          setSavedDraft((current) => ({ ...current, providerOptions }));
                        }}
                        clearedNotice={providerOptionsNotice}
                      />
                    )}

                    {!isCliAgent && (
                      <FormSection
                        title="Response schema"
                        description="Make this agent answer with JSON that follows a JSON Schema. The runtime asks the model provider for it and validates the final answer. Without a schema the agent answers in free text. Applies to model-loop agents only."
                      >
                        <Flex vertical gap="middle">
                          <SettingToggle
                            title="Structured answer"
                            description="Require the final answer to follow the schema below."
                            checked={responseSchemaDraft.enabled}
                            onChange={(enabled) => updateResponseSchema({ enabled })}
                          />
                          {responseSchemaDraft.enabled && (
                            <>
                              <SettingToggle
                                title="Enforce strictly"
                                description="Ask the provider to enforce the schema exactly where it has a strict switch. The runtime validates the answer either way."
                                checked={responseSchemaDraft.strict}
                                onChange={(strict) => updateResponseSchema({ strict })}
                              />
                              <FormGrid columns={1}>
                                <FormField
                                  label="Schema name"
                                  required
                                  hint="Letters, digits, _ and -, up to 64 characters. Sent to providers that take a name."
                                  error={responseSchemaNameError}
                                >
                                  <FormInput
                                    value={responseSchemaDraft.name}
                                    onChange={(event) => updateResponseSchema({ name: event.target.value })}
                                    placeholder="classification"
                                  />
                                </FormField>
                                <FormField
                                  label="JSON Schema"
                                  required
                                  hint="A JSON object of at most 64 KiB, for example { &quot;type&quot;: &quot;object&quot;, &quot;properties&quot;: { ... } }."
                                  error={responseSchemaTextError}
                                >
                                  <FormTextarea
                                    className="agent-response-schema__text"
                                    rows={10}
                                    spellCheck={false}
                                    value={responseSchemaDraft.schemaText}
                                    onChange={(event) => updateResponseSchema({ schemaText: event.target.value })}
                                  />
                                </FormField>
                              </FormGrid>
                            </>
                          )}
                        </Flex>
                      </FormSection>
                    )}
                  </AgentEditorGroup>
                )}

                <AgentEditorGroup id="agent-editor-tools" title="Tools and skills">
                  <FormSection title="Tools" description="The tools this agent may call, grouped by the module that provides them.">
                    {toolModuleGroups.length === 0 ? (
                      <p className="agent-editor__empty">No tools are available for this tenant.</p>
                    ) : (
                      toolModuleGroups.map((group) => (
                        <div key={group.key} className="agent-tool-group" role="group" aria-label={group.label}>
                          <div className="agent-tool-group__header">
                            <Typography.Text strong>{group.label}</Typography.Text>
                            <span className="agent-tool-group__count">
                              {group.tools.length} available tool{group.tools.length === 1 ? '' : 's'}
                            </span>
                          </div>
                          <div className="agent-tool-group__permissions">
                            <span>Needs permission</span>
                            {group.permissions.length > 0 ? (
                              group.permissions.map((permission) => (
                                <Tooltip key={permission} title={permission}>
                                  <Tag>{permissionLabel(permission)}</Tag>
                                </Tooltip>
                              ))
                            ) : (
                              <span>none beyond the basics</span>
                            )}
                          </div>
                          <AgentChoiceField
                            label="Tools"
                            ariaLabel={`${group.label} tools`}
                            values={group.tools.map((tool) => tool.name)}
                            labels={Object.fromEntries(
                              group.tools.map((tool) => [tool.name, tool.displayName || tool.name])
                            )}
                            selected={agentDraft.toolNames}
                            onChange={(value, checked) =>
                              setAgentDraft({
                                ...agentDraft,
                                toolNames: toggleValue(agentDraft.toolNames, value, checked),
                              })
                            }
                          />
                        </div>
                      ))
                    )}
                  </FormSection>

                  <FormSection
                    title="Skills"
                    description="Agents can search and read only the skills selected here. Reading a skill exposes its declared tools for the current run."
                  >
                    {skills.length === 0 ? (
                      <p className="agent-editor__empty">No skills are available for this tenant.</p>
                    ) : (
                      <MultiSelect
                        aria-label="Skills"
                        placeholder="Select skills"
                        searchPlaceholder="Search skills"
                        options={skills
                          .filter((skill) => skill.isEnabled)
                          .map((skill) => ({
                            value: skill.key,
                            label: skill.displayName || skill.key,
                            searchText: `${skill.key} ${skill.description}`,
                          }))}
                        value={agentDraft.skillBindings
                          .filter(
                            (binding) =>
                              binding.isEnabled &&
                              skills.some(
                                (skill) =>
                                  skill.isEnabled &&
                                  skill.key.toLowerCase() === binding.skillKey.toLowerCase()
                              )
                          )
                          .map((binding) => binding.skillKey)}
                        onChange={(skillKeys) =>
                          setAgentDraft((current) => {
                            const enabledSkillKeys = new Set(
                              skills
                                .filter((skill) => skill.isEnabled)
                                .map((skill) => skill.key.toLowerCase())
                            );
                            const retained = current.skillBindings.filter(
                              (binding) => !enabledSkillKeys.has(binding.skillKey.toLowerCase())
                            );
                            const selected = skills
                              .filter(
                                (skill) =>
                                  skill.isEnabled &&
                                  skillKeys.some(
                                    (key) => key.toLowerCase() === skill.key.toLowerCase()
                                  )
                              )
                              .map(
                                (skill) =>
                                  current.skillBindings.find(
                                    (binding) =>
                                      binding.skillKey.toLowerCase() === skill.key.toLowerCase()
                                  ) || {
                                    skillKey: skill.key,
                                    isEnabled: true,
                                    toolOverride: null,
                                  }
                              );
                            return {
                              ...current,
                              skillBindings: [...retained, ...selected],
                            };
                          })
                        }
                      />
                    )}
                  </FormSection>

                  <FormSection
                    title="Hooks"
                    description={`A hook runs an action when this agent's run publishes an event. Tool hooks go through the same checks as any tool call; a tool that needs approval cannot be used.${
                      hookCommands.allowed ? ' Host commands are registered by the operator; only their ids are shown.' : ''
                    }`}
                  >
                    {hookError && <LariAlert tone="error" className="agent-editor__field">{hookError}</LariAlert>}
                    {hookRows.map((hook, index) => {
                      const isCommand = hook.actionType !== 'ExecuteTool';
                      const targetOptions = isCommand
                        ? hookCommands.commands.map((command) => command.id)
                        : tools.filter(isHookableTool).map((tool) => tool.name);
                      const targetLabel = (target: string) => (isCommand ? target : tools.find((tool) => tool.name === target)?.displayName || target);
                      const targetUnavailable = hook.target !== '' && !targetOptions.includes(hook.target);
                      const actionTypes = (Object.keys(HOOK_ACTION_LABELS) as Array<keyof typeof HOOK_ACTION_LABELS>)
                        .filter((type) => type === 'ExecuteTool' || hookCommands.allowed || type === hook.actionType);
                      return (
                        <div key={index} className="agent-hook" role="group" aria-label={hook.name.trim() || `Hook ${index + 1}`}>
                          <div className="agent-hook__header">
                            <Typography.Text strong>{hook.name.trim() || `Hook ${index + 1}`}</Typography.Text>
                            <Button
                              type="text"
                              danger
                              icon={<DeleteOutlined />}
                              onClick={() => removeHook(index)}
                            >
                              Remove hook
                            </Button>
                          </div>
                          <FormGrid columns={2}>
                            <FormField label="Hook name" required>
                              <FormInput
                                aria-label={`Hook ${index + 1} name`}
                                value={hook.name}
                                onChange={(event) => updateHook(index, { name: event.target.value })}
                              />
                            </FormField>
                            <FormField label="Event">
                              <FormSelect
                                aria-label={`Hook ${index + 1} event`}
                                value={hook.eventType}
                                onChange={(event) => updateHook(index, { eventType: event.target.value })}
                              >
                                {(HOOK_EVENT_TYPES.includes(hook.eventType)
                                  ? HOOK_EVENT_TYPES
                                  : [hook.eventType, ...HOOK_EVENT_TYPES]
                                ).map((eventType) => (
                                  <option key={eventType} value={eventType}>
                                    {humanize(eventType)}
                                  </option>
                                ))}
                              </FormSelect>
                            </FormField>
                            <FormField label="Action">
                              <FormSelect
                                aria-label={`Hook ${index + 1} action`}
                                value={hook.actionType}
                                onChange={(event) =>
                                  updateHook(index, {
                                    actionType: event.target.value as AgentHookDraft['actionType'],
                                    target: '',
                                    argumentsText: '',
                                  })
                                }
                              >
                                {actionTypes.map((type) => (
                                  <option key={type} value={type}>
                                    {HOOK_ACTION_LABELS[type]}
                                  </option>
                                ))}
                              </FormSelect>
                            </FormField>
                            <FormField label={isCommand ? 'Command' : 'Tool'} required>
                              <FormSelect
                                aria-label={`Hook ${index + 1} target`}
                                value={hook.target}
                                onChange={(event) => updateHook(index, { target: event.target.value })}
                              >
                                <option value="">{isCommand ? 'Select a command' : 'Select a tool'}</option>
                                {targetUnavailable && (
                                  <option value={hook.target}>{`${targetLabel(hook.target)} (unavailable)`}</option>
                                )}
                                {targetOptions.map((target) => (
                                  <option key={target} value={target}>
                                    {targetLabel(target)}
                                  </option>
                                ))}
                              </FormSelect>
                            </FormField>
                            <FormField label="Condition" span={2} hint={HOOK_CONDITION_HINT}>
                              <FormInput
                                aria-label={`Hook ${index + 1} condition`}
                                value={hook.condition}
                                placeholder="Always when empty"
                                onChange={(event) => updateHook(index, { condition: event.target.value })}
                              />
                            </FormField>
                            {!isCommand && (
                              <FormField label="Arguments (JSON object)" span={2}>
                                <FormTextarea
                                  aria-label={`Hook ${index + 1} arguments`}
                                  value={hook.argumentsText}
                                  rows={3}
                                  onChange={(event) => updateHook(index, { argumentsText: event.target.value })}
                                />
                              </FormField>
                            )}
                            <FormToggleField
                              label="Status"
                              optionLabel="Hook enabled"
                              control="switch"
                              checked={hook.isEnabled}
                              onChange={(isEnabled) => updateHook(index, { isEnabled })}
                            />
                          </FormGrid>
                        </div>
                      );
                    })}
                    <Button
                      icon={<PlusOutlined />}
                      onClick={addHook}
                      disabled={hookRows.length >= MAX_HOOKS_PER_AGENT}
                    >
                      Add hook
                    </Button>
                  </FormSection>
                </AgentEditorGroup>

                <AgentEditorGroup id="agent-editor-knowledge" title="Knowledge and memory">
                  <FormSection title="Knowledge collections" description="The collections this agent may search.">
                    {ragCollections.length === 0 ? (
                      <p className="agent-editor__empty">No knowledge collections are available.</p>
                    ) : (
                      <MultiSelect
                        aria-label="Knowledge collections"
                        placeholder="Select knowledge collections"
                        searchPlaceholder="Search knowledge collections"
                        options={ragCollections.map((collection) => ({
                          value: collection.vectorStoreName,
                          label: collection.name,
                          searchText: `${collection.name} ${collection.vectorStoreName}`,
                          disabled: !collection.isEnabled,
                        }))}
                        value={agentDraft.knowledgeBases}
                        onChange={(knowledgeBases) =>
                          setAgentDraft((current) => {
                            const known = new Set(
                              ragCollections.map((collection) => collection.vectorStoreName)
                            );
                            return {
                              ...current,
                              knowledgeBases: [
                                ...current.knowledgeBases.filter((value) => !known.has(value)),
                                ...knowledgeBases,
                              ],
                            };
                          })
                        }
                      />
                    )}
                  </FormSection>

                  <FormSection
                    title="RAG and memory policies"
                    description="Override the tenant-level search and memory configuration for this agent. Leave both set to None to inherit the tenant defaults."
                  >
                    <FormGrid columns={2}>
                      <FormField label="RAG policy template">
                        <FormSelect
                          aria-label="RAG policy template"
                          value={agentDraft.ragPolicyId || ''}
                          onChange={(event) =>
                            setAgentDraft({
                              ...agentDraft,
                              ragPolicyId: event.target.value || null,
                            })
                          }
                        >
                          <option value="">None (tenant default)</option>
                          {ragPolicies.map((policy) => (
                            <option key={policy.id} value={policy.id}>
                              {policy.name}
                            </option>
                          ))}
                        </FormSelect>
                      </FormField>
                      <FormField label="Memory policy template">
                        <FormSelect
                          aria-label="Memory policy template"
                          value={agentDraft.memoryPolicyId || ''}
                          onChange={(event) =>
                            setAgentDraft({
                              ...agentDraft,
                              memoryPolicyId: event.target.value || null,
                            })
                          }
                        >
                          <option value="">None (tenant default)</option>
                          {memoryPolicies.map((policy) => (
                            <option key={policy.id} value={policy.id}>
                              {policy.name}
                            </option>
                          ))}
                        </FormSelect>
                      </FormField>
                    </FormGrid>
                  </FormSection>
                </AgentEditorGroup>

                <AgentEditorGroup id="agent-editor-delegation">
                  <FormSection
                    title="Delegation"
                    description="Which other agents this agent may call."
                  >
                    <FormGrid columns={1}>
                      <FormField
                        label="Delegation mode"
                        hint={DELEGATION_MODES.find((mode) => mode.value === agentDraft.delegationMode)?.help}
                      >
                        <FormSelect
                          aria-label="Delegation mode"
                          value={agentDraft.delegationMode}
                          onChange={(event) =>
                            setAgentDraft({
                              ...agentDraft,
                              delegationMode: event.target.value as AgentDelegationMode,
                            })
                          }
                        >
                          {DELEGATION_MODES.map((mode) => (
                            <option key={mode.value} value={mode.value}>{mode.label}</option>
                          ))}
                        </FormSelect>
                      </FormField>
                      <AgentChoiceField
                        label="Delegation targets"
                        ariaLabel="Delegation targets"
                        hint="An agent nobody delegates to is a first-level route. One that is only delegated to cannot be a top-level route."
                        showCount
                        reviewSelected
                        values={agents
                          .filter((candidate) => candidate.id !== editingAgent?.id)
                          .map((candidate) => candidate.name)}
                        selected={agentDraft.delegationTargetNames}
                        onChange={(value, checked) =>
                          setAgentDraft({
                            ...agentDraft,
                            delegationTargetNames: toggleValue(
                              agentDraft.delegationTargetNames,
                              value,
                              checked
                            ),
                          })
                        }
                      />
                    </FormGrid>
                  </FormSection>
                </AgentEditorGroup>

                <AgentEditorGroup id="agent-editor-governance">
                  <FormSection
                    title="Governance and security"
                    description="Define who can interact with this agent and whether actions require human oversight. High-risk agents should always require approval."
                  >
                    <FormGrid columns={2}>
                      <FormField label="Risk level">
                        <FormSelect
                          aria-label="Risk level"
                          value={agentDraft.risk}
                          onChange={(event) =>
                            setAgentDraft({
                              ...agentDraft,
                              risk: Number(event.target.value) as ToolRisk,
                            })
                          }
                        >
                          <option value={ToolRisk.ReadOnly}>{toolRiskDescription('ReadOnly')}</option>
                          <option value={ToolRisk.Write}>{toolRiskDescription('Write')}</option>
                          <option value={ToolRisk.Destructive}>{toolRiskDescription('Destructive')}</option>
                          <option value={ToolRisk.Privileged}>{toolRiskDescription('Privileged')}</option>
                        </FormSelect>
                      </FormField>
                      <FormToggleField
                        label="Approval"
                        optionLabel="Requires manual approval (HITL)"
                        control="switch"
                        checked={agentDraft.requiresApproval}
                        onChange={(requiresApproval) => setAgentDraft({ ...agentDraft, requiresApproval })}
                      />
                      <FormField
                        label="Access profiles (optional)"
                        hint={accessProfilesHint}
                      >
                        <AccessProfileSelect
                          aria-label="Access profiles"
                          profiles={accessProfiles.profiles}
                          value={agentDraft.requiredProfiles}
                          disabled={!canListProfiles}
                          onChange={(requiredProfiles) =>
                            setAgentDraft({
                              ...agentDraft,
                              requiredProfiles,
                            })
                          }
                        />
                      </FormField>
                    </FormGrid>
                  </FormSection>
                </AgentEditorGroup>
              </div>
            </div>
          )}
        </AgentEditorDialog>
      )}
    </>
  );
}
