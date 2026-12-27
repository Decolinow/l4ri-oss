import { agentDisplayName } from '../../utils/agentName';
import React, { useCallback, useEffect, useState } from 'react';
import { LariAlert, LariTabs } from '../../design-system/components';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { ApiRequestError } from '../../services/http/apiError';
import { useLariConfirm } from '../../design-system/hooks';
import { AdminAgent, AdminTool, AgentKind, ModuleStatus, RagCollection, UserAccessProfile } from '../../types';
import { PERMISSIONS } from '../admin/adminPermissions';
import { useCanUse } from '../admin/useCanUse';
import { useAccessProfiles } from '../admin-access-profiles/useAccessProfiles';
import { useAccessCatalog } from '../admin-access-profiles/useAccessCatalog';
import { agentFieldProblems, asAgentLimits, refusalMessage, type AgentLimits } from './agentLimits';
import { memoryProblem, useAgentMemory } from './agentMemory';
import { ceilingProblem, buildRunLimitFields, buildToolLimitFields, runLimitProblem, toolLimitProblem } from './agentRunSettings';
import { AgentRunLimitsDialog } from './AgentRunLimitsDialog';
import { AgentHistoryDialog } from './AgentHistoryDialog';
import { AgentTestDialog } from './AgentTestDialog';
import { describeAgentUse } from './agentUse';
import { isTestName } from '../../utils/testData';
import { useShowTests } from '../../utils/showTests';
import {
  buildIterationLimitFields,
  buildToolCallLimitFields,
  draftFromAgent,
  draftFromTemplate,
  emptyAgent,
  type AgentDraft,
} from './agentDraft';
import { NewAgentStepNav, NEW_AGENT_STEPS } from './NewAgentSteps';
import { useUsdToBrlRate } from '../../utils/reais';
import { SharedAgentView } from './SharedAgentView';
import { AgentProblemsList, useAgentProblems } from './AgentProblems';
import { HostDefaultHint } from './HostDefaultHint';
import { buildAdvancedFields, modelRefusalMessage, validateAdvanced } from './agentAdvanced';
import { hostDefaultOf, isHostAgent } from './agentOverrides';
import { buildFallbackModelFields, validateFallbackModels } from './agentFallbackModels';
import { buildProviderOptionsFields } from './agentProviderOptions';
import { buildReasoningFields } from './agentReasoning';
import { draftsToPayload, validateHookDrafts } from './agentHooks';
import { buildResponseSchemaFields, validateResponseSchemaDraft } from './agentResponseSchema';
import { AgentHierarchyTree } from './AgentHierarchyTree';
import { Button, Flex } from 'antd';
import { AgentGlyph, TopologyGlyph } from './agentGlyphs';
import { AgentEditorDialog, AgentEditorGroup, AgentEditorNav } from './AgentEditorDialog';
import { AgentEditorSummary } from './AgentEditorSummary';
import { buildAgentEditorSummary } from './agentEditorModel';
import { t } from '../../i18n';
import { AgentListPanel } from './AgentListPanel';
import { AgentHooksSection } from './AgentHooksSection';
import { AgentEditorFooter } from './AgentEditorFooter';
import { AgentIdentityGroup } from './AgentIdentityGroup';
import { AgentInstructionsGroup } from './AgentInstructionsGroup';
import { AgentModelGroup } from './AgentModelGroup';
import { AgentToolsGroup } from './AgentToolsGroup';
import { AgentKnowledgeGroup } from './AgentKnowledgeGroup';
import { AgentDelegationGroup } from './AgentDelegationGroup';
import { AgentGovernanceGroup } from './AgentGovernanceGroup';
import { normalizeProviderName } from './agentToolGroups';
import { useAgentCatalogs } from './useAgentCatalogs';
import { useAgentListFilters } from './useAgentListFilters';

/** The views of the Agents screen; the address keeps the choice as `?view=`. */
export type AgentsViewId = 'agents' | 'hierarchy' | 'problems';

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
  listLoading = false,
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
  /** The list is still on its way: the table shows placeholder rows instead of saying it is empty. */
  listLoading?: boolean;
}) {
  const { apiFetch } = useAuth();
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  // The profiles an agent can require come from the access-profile list, which needs the permission to manage them.
  const canListProfiles = useCanUse()(PERMISSIONS.profilesManage);
  const accessProfiles = useAccessProfiles(canListProfiles);
  // Permission names as the access profile editor words them, module permissions included.
  const { labelFor: permissionName } = useAccessCatalog(canListProfiles);

  const [editingAgent, setEditingAgent] = useState<AdminAgent | null>(null);
  const [agentDraft, setAgentDraft] = useState(emptyAgent);
  // The draft as the editor opened it: the editor is "dirty" when the draft differs, so Escape on an untouched form closes at once.
  const [savedDraft, setSavedDraft] = useState(emptyAgent);
  const [touched, setTouched] = useState<Record<string, boolean>>({});
  const [isSaving, setIsSaving] = useState(false);
  // A failed save is reported inside the editor: the page's banner is behind the dialog.
  const [saveError, setSaveError] = useState<{ message: string; fields: readonly string[] } | null>(null);
  const [showEditor, setShowEditor] = useState(false);
  // New agent only: the open step, and the agent the draft was copied from with the draft that copy gave.
  const [step, setStep] = useState(0);
  const [template, setTemplate] = useState({ id: '', draft: emptyAgent });
  const [hookError, setHookError] = useState<string | null>(null);
  const [ownView, setOwnView] = useState<AgentsViewId>('agents');
  const problems = useAgentProblems(useCanUse()(PERMISSIONS.agentsManage));
  const requested = controlledView ?? ownView;
  // An address that asks for the problems shows the list of agents where there is no such tab.
  const view = requested === 'problems' && problems.absent ? 'agents' : requested;
  const changeView = useCallback((next: AgentsViewId) => {
    setOwnView(next);
    onViewChange?.(next);
  }, [onViewChange]);

  const { agentProviders, catalog, executionProfiles, skills, ragPolicies, memoryPolicies, hookCommands, references } =
    useAgentCatalogs({ canListProfiles, onToolsChange, onError });

  const [providerOptionsNotice, setProviderOptionsNotice] = useState<string | null>(null);
  const [agentLimits, setAgentLimits] = useState<AgentLimits | null>(null);
  const memory = useAgentMemory(showEditor, editingAgent?.id ?? null);
  const [showLimits, setShowLimits] = useState(false);
  const [historyAgent, setHistoryAgent] = useState<AdminAgent | null>(null);
  const [testedAgent, setTestedAgent] = useState<AdminAgent | null>(null);
  const [showTests] = useShowTests();
  const usdToBrl = useUsdToBrlRate();

  useEffect(() => {
    // Without the route the fields take any number and the server answers.
    Promise.resolve(requestJson('/api/admin/agent-limits'))
      .then((value) => setAgentLimits(asAgentLimits(value)))
      .catch(() => undefined);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [showLimits]);

  const beginAgent = (agent?: AdminAgent) => {
    setEditingAgent(agent || null);
    setHookError(null);
    setSaveError(null);
    const opened: AgentDraft = agent ? draftFromAgent(agent, agents) : emptyAgent;
    setAgentDraft(opened);
    setSavedDraft(opened);
    setTouched({});
    setProviderOptionsNotice(null);
    setStep(0);
    setTemplate({ id: '', draft: emptyAgent });
    setShowEditor(true);
  };

  // Copies an existing agent into the new one. What the person typed themselves is only replaced after they agree.
  const chooseTemplate = async (agentId: string) => {
    const typed = JSON.stringify({ ...agentDraft, name: '' }) !== JSON.stringify({ ...template.draft, name: '' });
    if (typed && !(await confirm(t('The settings you filled in will be replaced by the ones of the chosen agent.'), {
      title: t('Replace your settings?'),
      confirmLabel: t('Replace'),
      cancelLabel: t('Keep what I typed'),
    }))) return;
    const source = agents.find((candidate) => candidate.id === agentId);
    const next = source ? draftFromTemplate(source, agents, agentDraft.name) : { ...emptyAgent, name: agentDraft.name };
    setTemplate({ id: source ? source.id : '', draft: next });
    setAgentDraft(next);
    setProviderOptionsNotice(null);
  };

  const closeEditor = () => { setShowEditor(false); setTestedAgent(null); };

  // Dirty means the draft differs from what the editor opened with (hooks and the response schema stay undefined until touched).
  const hostIterationLimit = agents.find((agent) => agent.defaultMaxIterations)?.defaultMaxIterations;
  const isDirty = showEditor && (JSON.stringify(agentDraft) !== JSON.stringify(savedDraft) || memory.isDirty);

  // Escape, the close icon, the backdrop and Cancel all ask before they throw away typed changes.
  const requestCloseEditor = async () => {
    if (isDirty && !(await confirm(t('Your changes have not been saved.'), {
      title: t('Discard changes?'),
      confirmLabel: t('Discard changes'),
      cancelLabel: t('Keep editing'),
    }))) return;
    closeEditor();
  };
  const touch = (field: string) => setTouched((current) => (current[field] ? current : { ...current, [field]: true }));

  // What a save sends; a draft test sends the same.
  const buildRequestBody = () => {
    // The hook rows are converted to the request shape; with the section untouched no `hooks` field is sent and
    // the server keeps the stored hooks.
    const {
      hooks: hookRows,
      responseSchema: schemaDraft,
      reasoningEffort: _effort,
      reasoningOutput: _output,
      fallbackModels: fallbackDraft,
      providerOptions: providerOptionsDraft,
      maxIterations: iterationLimitDraft,
      maxToolCalls: toolCallLimitDraft,
      advanced: advancedDraft,
      maxRunSeconds: _seconds,
      maxRunCostUsd: _cost,
      maxDelegationDepth: _depth,
      ...rest
    } = agentDraft;
    return {
      ...rest,
      ...(hookRows ? { hooks: draftsToPayload(hookRows) } : {}),
      ...buildResponseSchemaFields(schemaDraft, editingAgent?.responseSchema, agentDraft.executionKind !== 'lari'),
      ...buildReasoningFields(agentDraft, editingAgent ?? undefined, agentDraft.executionKind !== 'lari'),
      ...buildFallbackModelFields(fallbackDraft, editingAgent ?? undefined, agentDraft.executionKind !== 'lari'),
      ...buildIterationLimitFields(iterationLimitDraft, editingAgent?.maxIterations, agentDraft.executionKind !== 'lari'),
      ...buildToolCallLimitFields(toolCallLimitDraft, editingAgent?.maxToolCalls, agentDraft.executionKind !== 'lari'),
      ...buildRunLimitFields(agentDraft, editingAgent),
      ...(isCliAgent ? {} : buildToolLimitFields(agentDraft.toolLimits, editingAgent?.toolLimits)),
      ...buildProviderOptionsFields(providerOptionsDraft, editingAgent?.providerOptions, agentDraft.executionKind !== 'lari'),
      ...buildAdvancedFields(advancedDraft, editingAgent ?? undefined, agentDraft.executionKind !== 'lari'),
    };
  };

  const saveAgent = async () => {
    setHookError(null);
    if (agentDraft.hooks) {
      const problem = validateHookDrafts(agentDraft.hooks);
      if (problem) {
        setHookError(problem);
        setStep(NEW_AGENT_STEPS.length - 1);
        return;
      }
    }
    setIsSaving(true);
    onError(null);
    setSaveError(null);
    try {
      const requestBody = buildRequestBody();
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
      // The memory settings have their own route: the agent is saved even when they are refused, and the notice says so.
      let memoryFailure: string | null = null;
      try {
        await memory.save(saved.id);
      } catch (error) {
        memoryFailure = t('The agent was saved, but its memory settings were not: {reason}', {
          reason: error instanceof Error ? error.message : '',
        });
      }
      setEditingAgent(saved);
      closeEditor();
      // A save can succeed and still hold something the runtime will not apply: the server says which.
      onNotice([
        t('Agent {name} saved.', { name: saved.name }),
        !showTests && isTestName(saved.name) ? t('It is hidden from the list as a test; turn on Show tests to see it.') : '',
        saved.isEnabled ? '' : t('It is turned off; a list filtered to enabled agents does not show it.'),
        ...(Array.isArray(saved.warnings) ? saved.warnings : []),
      ].filter(Boolean).join(' '));
      if (memoryFailure) onError(memoryFailure);
    } catch (error) {
      const message = error instanceof Error ? error.message : t('Failed to save agent.');
      // Hook problems (an unparsable condition, an unknown tool, a command hook that is not allowed) are also shown
      // next to the hooks they belong to.
      if (/\bhooks?\b/i.test(message)) {
        setHookError(message);
        setStep(NEW_AGENT_STEPS.length - 1);
      }
      setSaveError({ message: refusalMessage(modelRefusalMessage(message)), fields: error instanceof ApiRequestError ? error.fieldErrors ?? [] : [] });
    } finally {
      setIsSaving(false);
    }
  };

  // A copy is a new agent filled from this one, saved only when the person saves it.
  const duplicateAgent = (agent: AdminAgent) => {
    beginAgent();
    const copy = draftFromTemplate(agent, agents, t('Copy of {name}', { name: agent.name }));
    setTemplate({ id: agent.id, draft: copy });
    setAgentDraft(copy);
  };

  const deleteAgent = async (agent: AdminAgent) => {
    const delegators = agents
      .filter((candidate) => candidate.id !== agent.id && (candidate.delegationTargetIds ?? []).includes(agent.id))
      .map((candidate) => candidate.name);
    const warning = [
      t('Delete the agent {name}?', { name: agent.name }),
      t('This cannot be undone. To stop using it and keep it, turn it off instead.'),
      delegators.length > 0 ? t('These agents delegate to it: {names}.', { names: delegators.join(', ') }) : '',
    ].filter(Boolean).join(' ');
    if (!(await confirm(warning, { title: t('Delete agent') }))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(`/api/admin/agents/${agent.id}`, {
        method: 'DELETE',
      });
      if (!response.ok) throw new Error(t('Could not delete the agent.'));
      onAgentsChange(agents.filter((candidate) => candidate.id !== agent.id));
      if (editingAgent?.id === agent.id) {
        setEditingAgent(null);
        closeEditor();
      }
      onNotice(t('Agent deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete.'));
    } finally {
      setIsSaving(false);
    }
  };

  const resetAgentToModuleDefault = async (agent: AdminAgent) => {
    if (!agent.hasModuleDefault) {
      onError(t('This module agent has no registered library default.'));
      return;
    }
    if (
      !(await confirm(
        t('This removes the organization customizations of {name}. Its enabled or disabled state is kept.', { name: agent.name }),
        { title: t('Reset {name} to the module default?', { name: agent.name }), confirmLabel: t('Reset') }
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
      onNotice(t('{name} reset to the module default.', { name: saved.name }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to reset the module agent.'));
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
        throw new Error(body?.message ?? t('Could not reset the agent.'));
      }
      onAgentsChange(await requestJson('/api/admin/agents'));
      if (editingAgent?.id === agent.id) {
        setEditingAgent(null);
        closeEditor();
      }
      onNotice(t('{name} was reset to the server configuration.', { name: agent.name }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to reset the agent.'));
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

  const responseSchemaProblem = isCliAgent ? null : validateResponseSchemaDraft(agentDraft.responseSchema);
  const fallbackProblem = isCliAgent ? null : validateFallbackModels(agentDraft.fallbackModels, agentDraft);
  const advancedProblem = isCliAgent ? null : validateAdvanced(agentDraft.advanced);
  const fieldProblems = agentFieldProblems(agentDraft, savedDraft, agentLimits, isCliAgent);
  const runProblem = (['maxRunSeconds', 'maxRunCostUsd', 'maxDelegationDepth', 'maxToolSeconds'] as const)
    .filter((key) => agentDraft[key] !== savedDraft[key])
    .map((key) => runLimitProblem(key, agentDraft[key]) ?? ceilingProblem(agentDraft[key], agentLimits?.organization?.[key]))
    .find(Boolean)
    ?? (agentDraft.maxToolCalls !== savedDraft.maxToolCalls && !isCliAgent
      ? ceilingProblem(agentDraft.maxToolCalls, agentLimits?.organization?.maxToolCalls)
      : undefined)
    ?? agentDraft.toolLimits
      .map((limit) => {
        // An untouched tool limit is not judged against the organization's, as on the server.
        const stored = savedDraft.toolLimits.find((item) => item.toolName === limit.toolName);
        return toolLimitProblem('maxCalls', limit.maxCalls)
          ?? toolLimitProblem('timeoutSeconds', limit.timeoutSeconds)
          ?? (stored?.maxCalls === limit.maxCalls ? undefined : ceilingProblem(limit.maxCalls, agentLimits?.organization?.maxToolCalls))
          ?? (stored?.timeoutSeconds === limit.timeoutSeconds ? undefined : ceilingProblem(limit.timeoutSeconds, agentLimits?.organization?.maxToolSeconds));
      })
      .find(Boolean);
  const rangeProblem = Object.values(fieldProblems)[0] ?? runProblem ?? (memory.draft ? memoryProblem(memory.draft) : null);

  const filters = useAgentListFilters(agents);
  const { agentRows } = filters;
  const [hierarchyFocus, setHierarchyFocus] = useState('');

  const profilesForKind = executionProfiles.filter(
    (profile) => profile.executionKind === agentDraft.executionKind
  );
  const selectedProfile = profilesForKind.find(
    (profile) => profile.profileId === agentDraft.executionProfileId
  );
  const selectedConnection = selectedProfile?.connections.find(
    (connection) => connection.id === agentDraft.providerConnectionId
  );

  const isReadOnlyView = Boolean(editingAgent?.isShared && editingAgent.origin === undefined);
  // The note at the top of the dialog is a one-line summary; the name lists and the explanation open on demand.
  const editorSummary = buildAgentEditorSummary(editingAgent, agents, isHostEditing);
  const editorSections = [
    { id: 'agent-editor-identity', label: t('Identity and model') },
    { id: 'agent-editor-instructions', label: t('Instructions') },
    ...(isCliAgent ? [] : [{ id: 'agent-editor-model', label: t('Model settings') }]),
    { id: 'agent-editor-tools', label: t('Tools and skills') },
    { id: 'agent-editor-knowledge', label: t('Knowledge and memory') },
    { id: 'agent-editor-delegation', label: t('Delegation') },
    { id: 'agent-editor-governance', label: t('Governance and security') },
  ];

  // A new agent is filled in three steps; an existing one is one page. All groups stay mounted, so a step keeps its state.
  const isNewAgent = editingAgent === null;
  const inStep = (index: number) => isNewAgent && step !== index;

  const hooksSection = (
    <AgentHooksSection
      agentDraft={agentDraft}
      setAgentDraft={setAgentDraft}
      editingAgent={editingAgent}
      tools={tools}
      hookCommands={hookCommands}
      hookError={hookError}
    />
  );

  const editorFooter = isReadOnlyView ? undefined : (
    <AgentEditorFooter
      agentDraft={agentDraft}
      setAgentDraft={setAgentDraft}
      editingAgent={editingAgent}
      saveError={saveError}
      selectedProfile={selectedProfile}
      selectedConnection={selectedConnection}
      automaticProviderAllowed={automaticProviderAllowed}
      isCliAgent={isCliAgent}
      isHostEditing={isHostEditing}
      responseSchemaProblem={responseSchemaProblem}
      fallbackProblem={fallbackProblem}
      advancedProblem={advancedProblem}
      rangeProblem={rangeProblem}
      isDirty={isDirty}
      isSaving={isSaving}
      step={step}
      setStep={setStep}
      setTouched={setTouched}
      requestCloseEditor={requestCloseEditor}
      saveAgent={saveAgent}
      deleteAgent={deleteAgent}
      resetHostAgentOverride={resetHostAgentOverride}
      resetAgentToModuleDefault={resetAgentToModuleDefault}
      setTestedAgent={setTestedAgent}
      setHistoryAgent={setHistoryAgent}
    />
  );

  return (
    <>
      {/* Both panels stay mounted once opened and the inactive one is hidden, so the table's search and sort survive a switch. */}
      <LariTabs
        keepMounted
        ariaLabel={t('Agent views')}
        activeId={view}
        onChange={(id) => changeView(id as AgentsViewId)}
        tabs={[
          {
            id: 'agents',
            label: t('Agents'),
            icon: <AgentGlyph />,
            count: agentRows.visible.length,
            children: (
              <AgentListPanel
                agents={agents}
                modules={modules}
                agentProviders={agentProviders}
                filters={filters}
                listLoading={listLoading}
                setShowLimits={setShowLimits}
                beginAgent={beginAgent}
                duplicateAgent={duplicateAgent}
                deleteAgent={deleteAgent}
                resetHostAgentOverride={resetHostAgentOverride}
                setTestedAgent={setTestedAgent}
                setHistoryAgent={setHistoryAgent}
                setHierarchyFocus={setHierarchyFocus}
                changeView={changeView}
              />
            ),
          },
          {
            id: 'hierarchy',
            label: t('Delegation hierarchy'),
            icon: <TopologyGlyph />,
            // A node opens that agent's editor on the Agents view, where the list the agent belongs to is.
            children: (
              <AgentHierarchyTree
                key={hierarchyFocus}
                initialQuery={hierarchyFocus}
                agents={agentRows.visible}
                hiddenTests={agents.length - agentRows.visible.length}
                onSelect={(agent) => { changeView('agents'); beginAgent(agent); }}
                onOpenAgents={() => changeView('agents')}
              />
            ),
          },
          ...(problems.absent ? [] : [{
            id: 'problems',
            label: t('Reported problems'),
            count: problems.reports?.length || undefined,
            children: (
              <AgentProblemsList
                reports={problems.reports}
                problem={problems.problem}
                agentName={(agentId) => {
                  const agent = agents.find((candidate) => candidate.id === agentId);
                  return agent ? agentDisplayName(agent.name) : t('Removed assistant');
                }}
              />
            ),
          }]),
        ]}
      />

      {/* The history takes the place of the editor, so two dialogs are never stacked; closing it brings the editor back. */}
      {showEditor && !historyAgent && (
        <AgentEditorDialog
          title={editingAgent ? t('Edit agent') : t('New agent')}
          onClose={() => void requestCloseEditor()}
          footer={editorFooter}
        >
          {isReadOnlyView && editingAgent ? (
            // A host that does not report the origin cannot customize its agents: read-only, as before.
            <SharedAgentView agent={editingAgent} agents={agents} />
          ) : (
            <div className="agent-editor__layout">
              {isNewAgent
                ? <NewAgentStepNav step={step} onStep={setStep} />
                : <AgentEditorNav sections={editorSections} />}
              <div className="agent-editor__content">
                {!isNewAgent && <AgentEditorSummary model={editorSummary} />}
                {editingAgent && testedAgent?.id === editingAgent.id && (
                  <AgentTestDialog inline agent={testedAgent} draft={isDirty ? buildRequestBody : undefined} onClose={() => setTestedAgent(null)} />
                )}
                {editingAgent && (() => {
                  const use = describeAgentUse(editingAgent, agents);
                  return (
                    <LariAlert tone={use.unused ? 'warning' : 'info'}>
                      {t('How it is used')}: {use.sentences.join(' · ')}
                      {use.unused && (
                        <Flex gap="small" wrap>
                          <Button size="small" onClick={() => { closeEditor(); changeView('hierarchy'); }}>{t('See who delegates to whom')}</Button>
                          <Button size="small" onClick={() => document.getElementById('agent-editor-identity')?.scrollIntoView?.({ block: 'start' })}>{t('Choose its channels')}</Button>
                        </Flex>
                      )}
                    </LariAlert>
                  );
                })()}
                <AgentIdentityGroup
                  agentDraft={agentDraft}
                  setAgentDraft={setAgentDraft}
                  agents={agents}
                  modules={modules}
                  agentProviders={agentProviders}
                  executionProfiles={executionProfiles}
                  hidden={inStep(0)}
                  isNewAgent={isNewAgent}
                  isHostEditing={isHostEditing}
                  isCliAgent={isCliAgent}
                  automaticProviderAllowed={automaticProviderAllowed}
                  profilesForKind={profilesForKind}
                  selectedProfile={selectedProfile}
                  selectedConnection={selectedConnection}
                  selectedAgentProvider={selectedAgentProvider}
                  templateId={template.id}
                  chooseTemplate={chooseTemplate}
                  touched={touched}
                  touch={touch}
                  fieldProblems={fieldProblems}
                  setProviderOptionsNotice={setProviderOptionsNotice}
                  usdToBrl={usdToBrl}
                  hostHint={hostHint}
                />

                <AgentInstructionsGroup
                  agentDraft={agentDraft}
                  setAgentDraft={setAgentDraft}
                  hidden={inStep(0)}
                  isCliAgent={isCliAgent}
                  fieldProblems={fieldProblems}
                  hostHint={hostHint}
                />

                {!isCliAgent && (
                  <AgentModelGroup
                    agentDraft={agentDraft}
                    setAgentDraft={setAgentDraft}
                    editingAgent={editingAgent}
                    setSavedDraft={setSavedDraft}
                    hidden={inStep(2)}
                    isCliAgent={isCliAgent}
                    agentProviders={agentProviders}
                    selectedAgentProvider={selectedAgentProvider}
                    selectedAgentModel={selectedAgentModel}
                    catalog={catalog}
                    agentLimits={agentLimits}
                    hostIterationLimit={hostIterationLimit}
                    fieldProblems={fieldProblems}
                    providerOptionsNotice={providerOptionsNotice}
                    responseSchemaProblem={responseSchemaProblem}
                  />
                )}

                <AgentToolsGroup
                  agentDraft={agentDraft}
                  setAgentDraft={setAgentDraft}
                  tools={tools}
                  modules={modules}
                  skills={skills}
                  permissionName={permissionName}
                  hidden={inStep(1)}
                  hooks={!isNewAgent && hooksSection}
                />

                {isNewAgent && (
                  <AgentEditorGroup id="agent-editor-hooks" hidden={inStep(2)}>{hooksSection}</AgentEditorGroup>
                )}
                <AgentKnowledgeGroup
                  agentDraft={agentDraft}
                  setAgentDraft={setAgentDraft}
                  ragCollections={ragCollections}
                  references={references}
                  ragPolicies={ragPolicies}
                  memoryPolicies={memoryPolicies}
                  memory={memory}
                  hidden={inStep(2)}
                  isCliAgent={isCliAgent}
                />

                <AgentDelegationGroup
                  agentDraft={agentDraft}
                  setAgentDraft={setAgentDraft}
                  agents={agents}
                  editingAgent={editingAgent}
                  isNewAgent={isNewAgent}
                  editorSummary={editorSummary}
                  hidden={inStep(2)}
                />

                <AgentGovernanceGroup
                  agentDraft={agentDraft}
                  setAgentDraft={setAgentDraft}
                  editingAgent={editingAgent}
                  canListProfiles={canListProfiles}
                  accessProfiles={accessProfiles}
                  references={references}
                  hidden={inStep(2)}
                />
              </div>
            </div>
          )}
        </AgentEditorDialog>
      )}
      {showLimits && <AgentRunLimitsDialog onClose={() => setShowLimits(false)} onNotice={onNotice} />}
      {testedAgent && !showEditor && <AgentTestDialog agent={testedAgent} onClose={() => setTestedAgent(null)} />}
      {historyAgent && (
        <AgentHistoryDialog
          agent={historyAgent}
          onClose={() => setHistoryAgent(null)}
          onRestored={(saved) => {
            onAgentsChange(agents.map((agent) => (agent.id === saved.id ? saved : agent)));
            setHistoryAgent(null);
            closeEditor();
            onNotice(t('{name} was restored to an earlier version.', { name: saved.name }));
          }}
        />
      )}
    </>
  );
}
