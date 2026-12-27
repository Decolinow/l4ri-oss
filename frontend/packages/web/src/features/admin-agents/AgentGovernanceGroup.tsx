import { toolRiskDescription } from '../../utils/labels';
import React from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
  LariFormToggleField as FormToggleField,
} from '../../design-system/components/LariForm';
import { LariFormSelect as FormSelect } from '../../design-system/components';
import { AdminAgent, ToolRisk } from '../../types';
import { AccessProfileSelect } from '../admin-access-profiles/AccessProfileSelect';
import { useAccessProfiles } from '../admin-access-profiles/useAccessProfiles';
import { agentEditorPanel } from './agentEditorPanel';
import { type AgentDraft } from './agentDraft';
import { AgentEditorGroup } from './AgentEditorDialog';
import { summarizeNames } from './agentEditorModel';
import { t } from '../../i18n';
import type { useAgentCatalogs } from './useAgentCatalogs';
import type { Dispatch, SetStateAction } from 'react';

/** Risk, approval and who may run the agent. */
export function AgentGovernanceGroup({
  agentDraft,
  setAgentDraft,
  editingAgent,
  canListProfiles,
  accessProfiles,
  references,
  hidden,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  editingAgent: AdminAgent | null;
  canListProfiles: boolean;
  accessProfiles: ReturnType<typeof useAccessProfiles>;
  references: ReturnType<typeof useAgentCatalogs>['references'];
  hidden: boolean;
}) {
  const profileChoices = canListProfiles
    ? accessProfiles.profiles
    : (references?.accessProfiles ?? []).map((profile) => ({ ...profile, builtIn: false }));
  const accessProfilesHint = [
    canListProfiles
      ? t('Users who hold at least one of these profiles can run the agent. Administrators can always run it.')
      : t('Listing access profiles needs the permission to manage users and access profiles. The current choice is kept.'),
    agentDraft.requiredRoles.length > 0 ? t('The server also limits this agent to the roles {roles}, set in its code.', { roles: summarizeNames(agentDraft.requiredRoles) }) : '',
  ].filter(Boolean).join(' ');

  return (
    <AgentEditorGroup id="agent-editor-governance" hidden={hidden}>
      {editingAgent && agentEditorPanel({ id: editingAgent.id, name: editingAgent.name })}
      <FormSection
        title={t('Governance and security')}
        description={t('Define who can interact with this agent and whether actions require human oversight. High-risk agents should always require approval.')}
      >
        <FormGrid columns={2}>
          <FormField label={t('Risk level')}>
            <FormSelect
              aria-label={t('Risk level')}
              value={agentDraft.risk}
              onChange={(event) =>
                setAgentDraft({
                  ...agentDraft,
                  risk: event.target.value as ToolRisk,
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
            label={t('Approval')}
            optionLabel={t('A person must approve its actions')}
            control="switch"
            checked={agentDraft.requiresApproval}
            onChange={(requiresApproval) => setAgentDraft({ ...agentDraft, requiresApproval })}
          />
          <FormField
            label={t('Access profiles (optional)')}
            hint={accessProfilesHint}
          >
            <AccessProfileSelect
              aria-label={t('Access profiles')}
              profiles={profileChoices}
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
  );
}
