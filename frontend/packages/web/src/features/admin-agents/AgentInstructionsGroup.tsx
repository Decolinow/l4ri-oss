import React from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { LariFormTextarea as FormTextarea, LariFormSelect as FormSelect } from '../../design-system/components';
import { agentFieldProblems } from './agentLimits';
import { type AgentDraft } from './agentDraft';
import { PromptTimeWarning } from '../admin/PromptTimeWarning';
import { AgentEditorGroup } from './AgentEditorDialog';
import { t } from '../../i18n';
import type { ReactNode } from 'react';
import type { Dispatch, SetStateAction } from 'react';

/** The system prompt and the time context. */
export function AgentInstructionsGroup({
  agentDraft,
  setAgentDraft,
  hidden,
  isCliAgent,
  fieldProblems,
  hostHint,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  hidden: boolean;
  isCliAgent: boolean;
  fieldProblems: ReturnType<typeof agentFieldProblems>;
  hostHint: (field: string) => ReactNode;
}) {
  return (
    <AgentEditorGroup id="agent-editor-instructions" hidden={hidden}>
      <FormSection title={t('Instructions')}>
        <FormGrid columns={1}>
          <FormField label={t('System prompt')} span={2} hint={hostHint('systemPrompt')} error={fieldProblems.systemPrompt}>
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
          <PromptTimeWarning prompt={agentDraft.systemPrompt} />
          {!isCliAgent && (
            <FormField
              label={t('Time context')}
              span={2}
              hint={hostHint('timeContext')
                ?? t("Tells the agent the date, or the date and time, of the organization's time zone on each turn, without changing the system prompt.")}
            >
              <FormSelect
                aria-label={t('Time context')}
                value={agentDraft.timeContext}
                onChange={(event) => setAgentDraft({ ...agentDraft, timeContext: event.target.value })}
              >
                <option value="None">{t('None')}</option>
                <option value="Date">{t('Date')}</option>
                <option value="DateTime">{t('Date and time')}</option>
              </FormSelect>
            </FormField>
          )}
        </FormGrid>
      </FormSection>
    </AgentEditorGroup>
  );
}
