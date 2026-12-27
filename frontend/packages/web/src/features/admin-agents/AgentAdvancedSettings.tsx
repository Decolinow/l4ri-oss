import React from 'react';
import { Alert, Flex } from 'antd';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import {
  LariFormSelect as FormSelect,
  LariFormTextarea as FormTextarea,
  LariMultiSelect as MultiSelect,
  LariSettingToggle as SettingToggle,
} from '../../design-system/components';
import { t } from '../../i18n';
import { MIN_TASK_BUDGET_TOKENS, type AdvancedDraft } from './agentAdvanced';
import { LariUsdInput } from '../../design-system/components/LariUsdInput';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

interface Props {
  value: AdvancedDraft;
  onChange: (value: AdvancedDraft) => void;
}

/** The task budget, placed beside the iteration limit. */
export function TaskBudgetField({ value, onChange }: Props) {
  return (
    <FormField
      label={t('Task budget')}
      hint={t('Tokens one run may spend, told to the model so it paces itself; at least {min}. Only some Claude models follow it. Leave empty for none.', { min: MIN_TASK_BUDGET_TOKENS })}
    >
      <LariNumberInput
        aria-label={t('Task budget')}
        className="lari-u-width-100-percent"
        min={MIN_TASK_BUDGET_TOKENS}
        step={10_000}
        precision={0}
        value={value.taskBudgetTokens}
        onChange={(taskBudgetTokens) => onChange({ ...value, taskBudgetTokens })}
        placeholder={t('No budget')}
      />
    </FormField>
  );
}

/** The opt-in abilities of an agent: quality review, copies of itself, tool loading and code execution. */
export function AgentAdvancedSettings({ value, onChange, models }: Props & { models: string[] }) {
  const set = (patch: Partial<AdvancedDraft>) => onChange({ ...value, ...patch });
  const modelChoices = [...new Set([...models, ...value.selfDelegationModels])];
  return (
    <>
      <FormSection
        title={t('Quality review')}
        description={t('A second model call scores each answer; one that does not pass goes back to the agent to be rewritten. Every review and rewrite costs more.')}
      >
        <Flex vertical gap="middle">
          <SettingToggle
            title={t('Review answers until they pass')}
            description={t('Off delivers the first answer.')}
            checked={value.reviewEnabled}
            onChange={(reviewEnabled) => set({ reviewEnabled })}
          />
          {value.reviewEnabled && (
            <FormGrid columns={2}>
              <FormField label={t('Criteria')} required span={2} hint={t('One per line, for example "Facts: every claim is in the task". Up to 10.')}>
                <FormTextarea
                  aria-label={t('Criteria')}
                  rows={5}
                  value={value.reviewCriteria}
                  onChange={(event) => set({ reviewCriteria: event.target.value })}
                />
              </FormField>
              <FormField label={t('Reviewed answers')} hint={t('1 to 5, the first included. 1 scores without rewriting.')}>
                <LariNumberInput
                  aria-label={t('Reviewed answers')}
                  className="lari-u-width-100-percent"
                  min={1}
                  max={5}
                  precision={0}
                  value={value.reviewMaxAttempts}
                  onChange={(next) => set({ reviewMaxAttempts: next ?? 3 })}
                />
              </FormField>
              <FormField label={t('Passing score')} hint={t('Lowest average that passes, from 1 to 10.')}>
                <LariNumberInput
                  aria-label={t('Passing score')}
                  className="lari-u-width-100-percent"
                  min={1}
                  max={10}
                  value={value.reviewPassScore}
                  onChange={(next) => set({ reviewPassScore: next ?? 8 })}
                />
              </FormField>
              <FormField label={t('Review cost limit')} hint={t('Stops rewriting after spending this much. Leave empty for no extra limit.')}>
                <LariUsdInput
                  aria-label={t('Review cost limit')}
                  className="lari-u-width-100-percent"
                  min={0}
                  step={0.1}
                  value={value.reviewMaxCostUsd}
                  onChange={(reviewMaxCostUsd) => set({ reviewMaxCostUsd })}
                />
              </FormField>
            </FormGrid>
          )}
        </Flex>
      </FormSection>

      <FormSection title={t('Abilities')}>
        <Flex vertical gap="middle">
          <SettingToggle
            title={t('Copies of itself')}
            description={t('The agent may hand part of a task to a copy of itself. Copies count toward the run limits.')}
            checked={value.allowSelfDelegation}
            onChange={(allowSelfDelegation) => set({ allowSelfDelegation })}
          />
          {value.allowSelfDelegation && (
            <FormField label={t('Models for copies')} hint={t('Models a copy may run on. With none, it uses the same model.')}>
              <MultiSelect
                aria-label={t('Models for copies')}
                allowCustomValues
                placeholder={t('Same model')}
                options={modelChoices.map((model) => ({ value: model, label: model }))}
                value={value.selfDelegationModels}
                onChange={(selfDelegationModels) => set({ selfDelegationModels })}
              />
            </FormField>
          )}
          <FormField label={t('Tool loading')} hint={t('On demand keeps requests with many tools small; the model searches for a tool before using it. Only Anthropic does this; other providers get the whole list.')}>
            <FormSelect
              aria-label={t('Tool loading')}
              value={value.toolExposureMode || 'server'}
              onChange={(event) => set({
                toolExposureMode: event.target.value === 'server' ? '' : event.target.value as AdvancedDraft['toolExposureMode'],
              })}
            >
              <option value="server">{t("Server's setting")}</option>
              <option value="PermittedOnly">{t('All at once')}</option>
              <option value="Deferred">{t('On demand')}</option>
            </FormSelect>
          </FormField>
          <SettingToggle
            title={t('Follow-ups to finished helpers')}
            description={t('The agent may send a follow-up to a copy or delegated agent that already finished, which keeps what it had done.')}
            checked={value.allowDelegationContinuation}
            onChange={(allowDelegationContinuation) => set({ allowDelegationContinuation })}
          />
          <SettingToggle
            title={t('Work plans')}
            description={t('The agent may ask the planner to split a long task into a plan. A person still approves it when required. Only while work plans are on in this installation.')}
            checked={value.allowPlans}
            onChange={(allowPlans) => set({ allowPlans })}
          />
          <SettingToggle
            title={t('Problem reports')}
            description={t('In runs where nobody can be asked (evaluations, batches, background jobs), the agent may record that a tool, data or instruction is broken.')}
            checked={value.allowProblemReports}
            onChange={(allowProblemReports) => set({ allowProblemReports })}
          />
          <SettingToggle
            title={t('Code execution')}
            description={t('The model may run code on Anthropic\'s servers and call read-only tools from it. Only with the direct Anthropic API and recent Claude models, and only while the installation switch "Code execution" is on in the settings of the Anthropic provider.')}
            checked={value.allowCodeExecution}
            onChange={(allowCodeExecution) => set({ allowCodeExecution })}
          />
          {value.allowCodeExecution && (
            <Alert
              type="warning"
              showIcon
              title={t('Data leaves your installation')}
              description={t("Everything the code reads, tool results included, goes to Anthropic's servers and is kept there for up to 30 days, without zero data retention. Do not turn this on if the tools return data that may not leave.")}
            />
          )}
        </Flex>
      </FormSection>
    </>
  );
}
