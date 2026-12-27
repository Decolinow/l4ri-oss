import React from 'react';
import { LariFormFooter as FormFooter, describeMissingFields } from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components';
import { AdminAgent, AgentExecutionProfile, AgentKind } from '../../types';
import { type AgentDraft } from './agentDraft';
import { NEW_AGENT_STEPS } from './NewAgentSteps';
import { ResetAgentButton } from './ResetAgentButton';
import { validateResponseSchemaDraft } from './agentResponseSchema';
import { Button, Typography } from 'antd';
import { DeleteOutlined, ReloadOutlined, SaveOutlined } from '@ant-design/icons';
import { t } from '../../i18n';
import type { Dispatch, SetStateAction } from 'react';

/** The actions of the editor: the save error, what still blocks saving and the buttons. */
export function AgentEditorFooter({
  agentDraft,
  setAgentDraft,
  editingAgent,
  saveError,
  selectedProfile,
  selectedConnection,
  automaticProviderAllowed,
  isCliAgent,
  isHostEditing,
  responseSchemaProblem,
  fallbackProblem,
  advancedProblem,
  rangeProblem,
  isDirty,
  isSaving,
  step,
  setStep,
  setTouched,
  requestCloseEditor,
  saveAgent,
  deleteAgent,
  resetHostAgentOverride,
  resetAgentToModuleDefault,
  setTestedAgent,
  setHistoryAgent,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  editingAgent: AdminAgent | null;
  saveError: { message: string; fields: readonly string[] } | null;
  selectedProfile: AgentExecutionProfile | undefined;
  selectedConnection: AgentExecutionProfile['connections'][number] | undefined;
  automaticProviderAllowed: boolean;
  isCliAgent: boolean;
  isHostEditing: boolean;
  responseSchemaProblem: ReturnType<typeof validateResponseSchemaDraft>;
  fallbackProblem: string | null;
  advancedProblem: string | null;
  rangeProblem: string | null | undefined;
  isDirty: boolean;
  isSaving: boolean;
  step: number;
  setStep: Dispatch<SetStateAction<number>>;
  setTouched: Dispatch<SetStateAction<Record<string, boolean>>>;
  requestCloseEditor: () => Promise<void>;
  saveAgent: () => Promise<void>;
  deleteAgent: (agent: AdminAgent) => Promise<void>;
  resetHostAgentOverride: (agent: AdminAgent) => Promise<void>;
  resetAgentToModuleDefault: (agent: AdminAgent) => Promise<void>;
  setTestedAgent: Dispatch<SetStateAction<AdminAgent | null>>;
  setHistoryAgent: Dispatch<SetStateAction<AdminAgent | null>>;
}) {
  const isNewAgent = editingAgent === null;
  const onLastStep = !isNewAgent || step === NEW_AGENT_STEPS.length - 1;

  // The first step holds every required field: it is not left with one of them empty, and each empty one says so.
  const goToNextStep = () => {
    const missing = step === 0 && (!agentDraft.name.trim() || !agentDraft.description.trim()
      || (!automaticProviderAllowed && !agentDraft.modelId.trim()));
    if (missing) {
      setTouched((current) => ({ ...current, name: true, description: true, provider: true }));
      return;
    }
    setStep(step + 1);
  };

  return (
    <>
    {saveError && (
      <LariAlert className="agent-editor__save-error">
        <strong>{t('The agent was not saved.')}</strong> {saveError.message}
        {saveError.fields.length > 0 && (
          <ul>{saveError.fields.map((line) => <li key={line}>{line}</li>)}</ul>
        )}
      </LariAlert>
    )}
    <FormFooter
      blockedReason={describeMissingFields([
        !agentDraft.name.trim() && t('Name'),
        isCliAgent ? !selectedProfile && t('Profile') : !automaticProviderAllowed && !agentDraft.chatClientName.trim() && t('Model provider'),
        isCliAgent && !selectedConnection && t('Connection'),
        !automaticProviderAllowed && !agentDraft.modelId.trim() && t('Model'),
        !agentDraft.description.trim() && t('Description'),
      ]) ?? (responseSchemaProblem ? t('Response schema: {message}', { message: responseSchemaProblem.message }) : fallbackProblem ?? advancedProblem ?? undefined)}
      onCancel={() => void requestCloseEditor()}
      start={isDirty ? (
        <span className="agent-editor__dirty" role="status">
          <span className="agent-editor__dirty-dot" aria-hidden="true" />
          {t('Unsaved changes')}
        </span>
      ) : undefined}
      danger={editingAgent ? (
        <>
          {!isHostEditing && (
            <Button
              type="text"
              danger
              icon={<DeleteOutlined aria-hidden />}
              onClick={() => deleteAgent(editingAgent)}
              title={t('Delete agent')}
              aria-label={t('Delete agent')}
            >
              {t('Delete')}
            </Button>
          )}
          {isHostEditing && (
            <ResetAgentButton agent={editingAgent} onReset={resetHostAgentOverride} disabled={isSaving} />
          )}
          {editingAgent.kind === AgentKind.Module && editingAgent.hasModuleDefault && (
            <Button
              type="text"
              danger
              icon={<ReloadOutlined aria-hidden />}
              onClick={() => void resetAgentToModuleDefault(editingAgent)}
              disabled={isSaving}
              title={t('Reset to module default')}
            >
              {t('Reset to module default')}
            </Button>
          )}
        </>
      ) : undefined}
    >
      {editingAgent && isDirty && <Typography.Text type="secondary">{t('Save before reading the history.')}</Typography.Text>}
      {editingAgent && (
        <Button onClick={() => setTestedAgent(editingAgent)} disabled={!editingAgent.isEnabled}>{t('Test')}</Button>
      )}
      {editingAgent && !isHostEditing && (
        <Button onClick={() => setHistoryAgent(editingAgent)} disabled={isDirty}>{t('History')}</Button>
      )}
      {isNewAgent && step > 0 && <Button onClick={() => setStep(step - 1)}>{t('Back')}</Button>}
      {isNewAgent && !onLastStep && <Button type="primary" onClick={goToNextStep}>{t('Next')}</Button>}
      <Button
        type={onLastStep ? 'primary' : 'default'}
        icon={<SaveOutlined aria-hidden />}
        onClick={saveAgent}
        loading={isSaving}
        disabled={
          isSaving ||
          !agentDraft.name.trim() ||
          !agentDraft.description.trim() ||
          (!automaticProviderAllowed && !agentDraft.modelId.trim()) ||
          Boolean(responseSchemaProblem) ||
          Boolean(advancedProblem) ||
          Boolean(rangeProblem) ||
          (isCliAgent ? !selectedProfile || !selectedConnection : !automaticProviderAllowed && !agentDraft.chatClientName.trim())
        }
      >
        {t('Save agent')}
      </Button>
    </FormFooter>
    </>
  );
}
