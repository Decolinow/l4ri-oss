import React from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
  LariFormToggleField as FormToggleField,
} from '../../design-system/components/LariForm';
import {
  LariFormInput as FormInput,
  LariFormTextarea as FormTextarea,
  LariFormSelect as FormSelect,
  LariAlert,
} from '../../design-system/components';
import { AdminAgent, AdminTool, HookCommandsInfo } from '../../types';
import { type AgentDraft } from './agentDraft';
import {
  AgentHookDraft,
  HOOK_ACTION_LABELS,
  HOOK_CONDITION_HINT,
  HOOK_EVENT_TYPES,
  MAX_HOOKS_PER_AGENT,
  emptyHookDraft,
  hookToDraft,
  isHookableTool,
} from './agentHooks';
import { Button, Typography } from 'antd';
import { DeleteOutlined, PlusOutlined } from '@ant-design/icons';
import { humanize } from '../../utils/labels';
import { t } from '../../i18n';
import type { Dispatch, SetStateAction } from 'react';

/** The hooks of the agent: an action run when its run publishes an event. */
export function AgentHooksSection({
  agentDraft,
  setAgentDraft,
  editingAgent,
  tools,
  hookCommands,
  hookError,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  editingAgent: AdminAgent | null;
  tools: AdminTool[];
  hookCommands: HookCommandsInfo;
  hookError: string | null;
}) {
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

  const hookRows = agentDraft.hooks ?? storedHookDrafts();

  return (
    <FormSection
      title={t('Hooks')}
      description={[
        t("A hook runs an action when this agent's run publishes an event. Tool hooks go through the same checks as any tool call; a tool that needs approval cannot be used."),
        hookCommands.allowed ? t('Server commands are registered by the operator; only their ids are shown.') : '',
      ].filter(Boolean).join(' ')}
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
          <div key={index} className="agent-hook" role="group" aria-label={hook.name.trim() || t('Hook {number}', { number: index + 1 })}>
            <div className="agent-hook__header">
              <Typography.Text strong>{hook.name.trim() || t('Hook {number}', { number: index + 1 })}</Typography.Text>
              <Button
                type="text"
                danger
                icon={<DeleteOutlined aria-hidden />}
                onClick={() => removeHook(index)}
              >
                {t('Remove hook')}
              </Button>
            </div>
            <FormGrid columns={2}>
              <FormField label={t('Hook name')} required>
                <FormInput
                  aria-label={t('Hook {number} name', { number: index + 1 })}
                  value={hook.name}
                  onChange={(event) => updateHook(index, { name: event.target.value })}
                />
              </FormField>
              <FormField label={t('Event')}>
                <FormSelect
                  aria-label={t('Hook {number} event', { number: index + 1 })}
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
              <FormField label={t('Action')}>
                <FormSelect
                  aria-label={t('Hook {number} action', { number: index + 1 })}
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
                      {t(HOOK_ACTION_LABELS[type])}
                    </option>
                  ))}
                </FormSelect>
              </FormField>
              <FormField label={isCommand ? t('Command') : t('Tool')} required>
                <FormSelect
                  aria-label={t('Hook {number} target', { number: index + 1 })}
                  value={hook.target}
                  onChange={(event) => updateHook(index, { target: event.target.value })}
                >
                  <option value="">{isCommand ? t('Select a command') : t('Select a tool')}</option>
                  {targetUnavailable && (
                    <option value={hook.target}>{t('{name} (unavailable)', { name: targetLabel(hook.target) })}</option>
                  )}
                  {targetOptions.map((target) => (
                    <option key={target} value={target}>
                      {targetLabel(target)}
                    </option>
                  ))}
                </FormSelect>
              </FormField>
              <FormField label={t('Condition')} span={2} hint={t(HOOK_CONDITION_HINT)}>
                <FormInput
                  aria-label={t('Hook {number} condition', { number: index + 1 })}
                  value={hook.condition}
                  placeholder={t('Always when empty')}
                  onChange={(event) => updateHook(index, { condition: event.target.value })}
                />
              </FormField>
              {!isCommand && (
                <FormField label={t('Arguments (JSON object)')} span={2}>
                  <FormTextarea
                    aria-label={t('Hook {number} arguments', { number: index + 1 })}
                    value={hook.argumentsText}
                    rows={3}
                    onChange={(event) => updateHook(index, { argumentsText: event.target.value })}
                  />
                </FormField>
              )}
              <FormToggleField
                label={t('Status')}
                optionLabel={t('Hook enabled')}
                control="switch"
                checked={hook.isEnabled}
                onChange={(isEnabled) => updateHook(index, { isEnabled })}
              />
            </FormGrid>
          </div>
        );
      })}
      <Button
        icon={<PlusOutlined aria-hidden />}
        onClick={addHook}
        disabled={hookRows.length >= MAX_HOOKS_PER_AGENT}
      >
        {t('Add hook')}
      </Button>
    </FormSection>
  );
}
