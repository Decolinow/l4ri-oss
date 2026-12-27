import React from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { LariFormSelect as FormSelect } from '../../design-system/components';
import { AdminAgent, AgentDelegationMode } from '../../types';
import { toggleValue } from '../admin/accessControl';
import { AgentChoiceField } from './AgentChoiceField';
import { type AgentDraft } from './agentDraft';
import { DELEGATION_MODES } from './agentReasoning';
import { AgentEditorGroup } from './AgentEditorDialog';
import { AgentEditorSummary } from './AgentEditorSummary';
import { buildAgentEditorSummary } from './agentEditorModel';
import { t } from '../../i18n';
import type { Dispatch, SetStateAction } from 'react';

/** Which other agents this agent may call. */
export function AgentDelegationGroup({
  agentDraft,
  setAgentDraft,
  agents,
  editingAgent,
  isNewAgent,
  editorSummary,
  hidden,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  agents: AdminAgent[];
  editingAgent: AdminAgent | null;
  isNewAgent: boolean;
  editorSummary: ReturnType<typeof buildAgentEditorSummary>;
  hidden: boolean;
}) {
  return (
    <AgentEditorGroup id="agent-editor-delegation" hidden={hidden}>
      {isNewAgent && <AgentEditorSummary model={editorSummary} />}
      <FormSection
        title={t('Delegation')}
        description={t('Which other agents this agent may call.')}
      >
        <FormGrid columns={1}>
          <FormField
            label={t('Delegation mode')}
            hint={t(DELEGATION_MODES.find((mode) => mode.value === agentDraft.delegationMode)?.help ?? '')}
          >
            <FormSelect
              aria-label={t('Delegation mode')}
              value={agentDraft.delegationMode}
              onChange={(event) =>
                setAgentDraft({
                  ...agentDraft,
                  delegationMode: event.target.value as AgentDelegationMode,
                })
              }
            >
              {DELEGATION_MODES.map((mode) => (
                <option key={mode.value} value={mode.value}>{t(mode.label)}</option>
              ))}
            </FormSelect>
          </FormField>
          <AgentChoiceField
            label={t('Delegation targets')}
            ariaLabel={t('Delegation targets')}
            hint={t('An agent nobody delegates to is a first-level route. One that is only delegated to cannot be a top-level route.')}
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
  );
}
