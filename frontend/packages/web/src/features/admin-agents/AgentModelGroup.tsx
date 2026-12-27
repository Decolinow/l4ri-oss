import React from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import {
  LariFormInput as FormInput,
  LariFormTextarea as FormTextarea,
  LariFormSelect as FormSelect,
  LariSettingToggle as SettingToggle,
} from '../../design-system/components';
import { AdminAgent, AgentProvider } from '../../types';
import { ModelParametersFields } from './ModelParametersFields';
import { agentFieldProblems, type AgentLimits } from './agentLimits';
import { ceilingProblem } from './agentRunSettings';
import { AgentToolLimitsFields } from './AgentToolLimitsFields';
import { RunLimitField } from './AgentRunLimitsFields';
import { type AgentDraft } from './agentDraft';
import { AgentAdvancedSettings, TaskBudgetField } from './AgentAdvancedSettings';
import { AgentProviderSettings } from './AgentProviderSettings';
import { AgentFallbackModels } from './FallbackModelsEditor';
import { useLoadFailure } from '../admin/loadFailure';
import { REASONING_NOT_SET_OPTION, REASONING_OUTPUTS, fromReasoningOption, reasoningEffortChoices } from './agentReasoning';
import { ResponseSchemaDraft, responseSchemaToDraft, validateResponseSchemaDraft } from './agentResponseSchema';
import { Flex } from 'antd';
import { AgentEditorGroup } from './AgentEditorDialog';
import { t } from '../../i18n';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';
import type { Dispatch, SetStateAction } from 'react';

/** Model parameters, run limits, reasoning, reserve models, provider settings and response schema. */
export function AgentModelGroup({
  agentDraft,
  setAgentDraft,
  editingAgent,
  setSavedDraft,
  hidden,
  isCliAgent,
  agentProviders,
  selectedAgentProvider,
  selectedAgentModel,
  catalog,
  agentLimits,
  hostIterationLimit,
  fieldProblems,
  providerOptionsNotice,
  responseSchemaProblem,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  editingAgent: AdminAgent | null;
  setSavedDraft: Dispatch<SetStateAction<AgentDraft>>;
  hidden: boolean;
  isCliAgent: boolean;
  agentProviders: AgentProvider[];
  selectedAgentProvider: AgentProvider | undefined;
  selectedAgentModel: AgentProvider['models'][number] | undefined;
  catalog: ReturnType<typeof useLoadFailure>;
  agentLimits: AgentLimits | null;
  hostIterationLimit: number | null | undefined;
  fieldProblems: ReturnType<typeof agentFieldProblems>;
  providerOptionsNotice: string | null;
  responseSchemaProblem: ReturnType<typeof validateResponseSchemaDraft>;
}) {
  const updateResponseSchema = (patch: Partial<ResponseSchemaDraft>) =>
    setAgentDraft((current) => ({
      ...current,
      responseSchema: { ...(current.responseSchema ?? responseSchemaToDraft(editingAgent?.responseSchema)), ...patch },
    }));
  const effortChoices = reasoningEffortChoices(selectedAgentModel);
  const reasoningEffortHint = effortChoices.declared
    ? t('The levels this model declares. A level the provider does not accept is adjusted to the nearest one.')
    : t('The model does not declare its levels, so every level is offered. A provider that does not know a level ignores or adjusts it.');
  // A CLI agent takes no response schema (the API refuses one), so its draft never blocks Save.
  const responseSchemaDraft = agentDraft.responseSchema ?? responseSchemaToDraft(editingAgent?.responseSchema);
  // An empty field is reported by the footer ("Response schema: ...") rather than flagged red before the user typed.
  const responseSchemaNameError = responseSchemaProblem?.field === 'name' && responseSchemaDraft.name.trim()
    ? responseSchemaProblem.message : undefined;
  const responseSchemaTextError = responseSchemaProblem?.field === 'schema' && responseSchemaDraft.schemaText.trim()
    ? responseSchemaProblem.message : undefined;

  return (
    <AgentEditorGroup id="agent-editor-model" title={t('Model settings')} hidden={hidden}>
      {!isCliAgent && (
        <FormSection title={t('Model parameters')} description={t('Leave a field empty to use the model default.')}>
          <ModelParametersFields
            values={{
              temperature: agentDraft.temperature,
              topP: agentDraft.topP,
              topK: agentDraft.topK,
              maxOutputTokens: agentDraft.maxOutputTokens,
            }}
            selectedModel={selectedAgentModel}
            onChange={(patch) => setAgentDraft({ ...agentDraft, ...patch })}
            problems={fieldProblems}
          />
        </FormSection>
      )}

      {!isCliAgent && (
        <FormSection title={t('Run limits')} description={t('A round is one model call with the tools it asks for. At the limit the agent is asked for its final answer.')}>
          <FormGrid columns={2}>
            <FormField label={t('Iteration limit')} error={fieldProblems.maxIterations} hint={hostIterationLimit
              ? t("1 to 100. Leave empty to use the server's limit of {limit}.", { limit: hostIterationLimit })
              : t("1 to 100. Leave empty to use the server's limit.")}>
              <LariNumberInput
                className="lari-u-width-100-percent"
                value={agentDraft.maxIterations}
                onChange={(value) => setAgentDraft({ ...agentDraft, maxIterations: value })}
                placeholder={hostIterationLimit ? t('Server limit ({limit})', { limit: hostIterationLimit }) : t('Server limit')}
              />
            </FormField>
            <FormField
              label={t('Tool call limit')}
              error={fieldProblems.maxToolCalls ?? ceilingProblem(agentDraft.maxToolCalls, agentLimits?.organization?.maxToolCalls)}
              hint={typeof agentLimits?.organization?.maxToolCalls === 'number'
                ? t('Your organization\'s limit: {limit}. Empty uses it.', { limit: agentLimits.organization.maxToolCalls })
                : agentLimits
                ? t('1 to {max}. Leave empty to use the server\'s limit of {limit}.', { max: agentLimits.maxToolCalls, limit: agentLimits.defaultMaxToolCalls ?? '' })
                : t("Leave empty to use the server's limit.")}
            >
              <LariNumberInput
                aria-label={t('Tool call limit')}
                className="lari-u-width-100-percent"
                value={agentDraft.maxToolCalls}
                onChange={(value) => setAgentDraft({ ...agentDraft, maxToolCalls: value })}
                placeholder={t('Server limit')}
              />
            </FormField>
            {(['maxRunSeconds', 'maxRunCostUsd', 'maxDelegationDepth', 'maxToolSeconds'] as const).map((key) => (
              <RunLimitField
                key={key}
                name={key}
                value={agentDraft[key]}
                onChange={(value) => setAgentDraft((current) => ({ ...current, [key]: value }))}
                emptyHint={t("Empty: your organization's limit.")}
                ceiling={agentLimits?.organization?.[key]}
              />
            ))}
            <details className="agent-editor__technical">
              <summary>{t('Technical details')}</summary>
              <TaskBudgetField
                value={agentDraft.advanced}
                onChange={(advanced) => setAgentDraft((current) => ({ ...current, advanced }))}
              />
            </details>
          </FormGrid>
          <AgentToolLimitsFields
            value={agentDraft.toolLimits}
            onChange={(toolLimits) => setAgentDraft((current) => ({ ...current, toolLimits }))}
            toolNames={agentDraft.toolNames}
            maxCallsCeiling={agentLimits?.organization?.maxToolCalls}
            maxSecondsCeiling={agentLimits?.organization?.maxToolSeconds}
          />
        </FormSection>
      )}

      {!isCliAgent && (
        <FormSection
          title={t('Reasoning')}
          description={t("Asks the model to think before it answers. Leave both on 'Not set' to send no reasoning request: the provider default applies and cost does not change.")}
        >
          <FormGrid columns={2}>
            <FormField label={t('Reasoning effort')} hint={reasoningEffortHint}>
              <FormSelect
                aria-label={t('Reasoning effort')}
                value={agentDraft.reasoningEffort || REASONING_NOT_SET_OPTION}
                onChange={(event) =>
                  setAgentDraft({ ...agentDraft, reasoningEffort: fromReasoningOption(event.target.value) })}
              >
                <option value={REASONING_NOT_SET_OPTION}>{t('Not set (provider default)')}</option>
                {agentDraft.reasoningEffort
                  && !effortChoices.choices.some((choice) => choice.value === agentDraft.reasoningEffort) && (
                  <option value={agentDraft.reasoningEffort}>
                    {t('{value} (not offered by this model)', { value: agentDraft.reasoningEffort })}
                  </option>
                )}
                {effortChoices.choices.map((choice) => (
                  <option key={choice.value} value={choice.value}>{t(choice.label)}</option>
                ))}
              </FormSelect>
            </FormField>
            <FormField
              label={t('Reasoning output')}
              hint={t('How much of the reasoning the provider returns. Only some providers honor it (Anthropic, Amazon Bedrock, Vertex AI, Gemini); the others ignore it.')}
            >
              <FormSelect
                aria-label={t('Reasoning output')}
                value={agentDraft.reasoningOutput || REASONING_NOT_SET_OPTION}
                onChange={(event) =>
                  setAgentDraft({ ...agentDraft, reasoningOutput: fromReasoningOption(event.target.value) })}
              >
                <option value={REASONING_NOT_SET_OPTION}>{t('Not set (provider default)')}</option>
                {REASONING_OUTPUTS.map((choice) => (
                  <option key={choice.value} value={choice.value}>{t(choice.label)}</option>
                ))}
              </FormSelect>
            </FormField>
          </FormGrid>
        </FormSection>
      )}

      {!isCliAgent && (
        <AgentAdvancedSettings
          value={agentDraft.advanced}
          onChange={(advanced) => setAgentDraft((current) => ({ ...current, advanced }))}
          models={(selectedAgentProvider?.models ?? []).map((model) => model.id)}
        />
      )}

      {!isCliAgent && (
        <AgentFallbackModels
          value={agentDraft.fallbackModels}
          onChange={(fallbackModels) => setAgentDraft((current) => ({ ...current, fallbackModels }))}
          providers={agentProviders}
          primary={{ chatClientName: agentDraft.chatClientName, modelId: agentDraft.modelId }}
          catalogFailure={catalog.failure ? { error: catalog.failure.error, retry: catalog.retry } : null}
        />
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
          title={t('Response schema')}
          description={t('Make this agent answer with JSON that follows a JSON Schema. The runtime asks the model provider for it and validates the final answer. Without a schema the agent answers in free text. Applies to model-loop agents only.')}
        >
          <Flex vertical gap="middle">
            <SettingToggle
              title={t('Structured answer')}
              description={t('Require the final answer to follow the schema below.')}
              checked={responseSchemaDraft.enabled}
              onChange={(enabled) => updateResponseSchema({ enabled })}
            />
            {responseSchemaDraft.enabled && (
              <>
                <SettingToggle
                  title={t('Enforce strictly')}
                  description={t('Ask the provider to enforce the schema exactly where it has a strict switch. The runtime validates the answer either way.')}
                  checked={responseSchemaDraft.strict}
                  onChange={(strict) => updateResponseSchema({ strict })}
                />
                <FormGrid columns={1}>
                  <FormField
                    label={t('Schema name')}
                    required
                    hint={t('Letters, digits, _ and -, up to 64 characters. Sent to providers that take a name.')}
                    error={responseSchemaNameError}
                  >
                    <FormInput
                      value={responseSchemaDraft.name}
                      onChange={(event) => updateResponseSchema({ name: event.target.value })}
                      placeholder="classification"
                    />
                  </FormField>
                  <FormField
                    label={t('JSON Schema')}
                    required
                    hint={t('A JSON object of at most 64 KiB, for example { "type": "object", "properties": { ... } }.')}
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
  );
}
