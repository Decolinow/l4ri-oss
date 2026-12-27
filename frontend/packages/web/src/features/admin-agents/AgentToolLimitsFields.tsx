import { Button } from 'antd';
import { LariFormField as FormField, LariFormGrid as FormGrid } from '../../design-system/components/LariForm';
import { LariComboSelect } from '../../design-system/components/LariComboSelect';
import { toolDisplay } from '../../utils/toolName';
import { t } from '../../i18n';
import { ceilingProblem, toolLimitProblem, type ToolLimit } from './agentRunSettings';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

/** The limits an agent puts on single tools: how often one run may call it and how long one call may take. */
export function AgentToolLimitsFields({ value, onChange, toolNames, maxCallsCeiling, maxSecondsCeiling }: {
  value: ToolLimit[];
  onChange: (value: ToolLimit[]) => void;
  toolNames: string[];
  maxCallsCeiling?: number | null;
  maxSecondsCeiling?: number | null;
}) {
  const free = toolNames.filter((name) => !value.some((limit) => limit.toolName === name));
  const update = (toolName: string, patch: Partial<ToolLimit>) =>
    onChange(value.map((limit) => (limit.toolName === toolName ? { ...limit, ...patch } : limit)));

  return (
    <>
      {value.map((limit) => {
        const name = toolDisplay(limit.toolName).label;
        const callsLabel = t('Calls of {tool} in one run', { tool: name });
        const timeLabel = t('Time of one call of {tool} (seconds)', { tool: name });
        return (
          <FormGrid columns={2} key={limit.toolName}>
            <FormField label={callsLabel} error={toolLimitProblem('maxCalls', limit.maxCalls) ?? ceilingProblem(limit.maxCalls, maxCallsCeiling)}>
              <LariNumberInput
                aria-label={callsLabel}
                className="lari-u-width-100-percent"
                value={limit.maxCalls}
                onChange={(maxCalls) => update(limit.toolName, { maxCalls })}
              />
            </FormField>
            <FormField label={timeLabel} error={toolLimitProblem('timeoutSeconds', limit.timeoutSeconds) ?? ceilingProblem(limit.timeoutSeconds, maxSecondsCeiling)}>
              <LariNumberInput
                aria-label={timeLabel}
                className="lari-u-width-100-percent"
                value={limit.timeoutSeconds}
                onChange={(timeoutSeconds) => update(limit.toolName, { timeoutSeconds })}
              />
              <Button type="link" onClick={() => onChange(value.filter((item) => item.toolName !== limit.toolName))}>
                {t('Remove the limit of {tool}', { tool: name })}
              </Button>
            </FormField>
          </FormGrid>
        );
      })}
      {free.length > 0 && (
        <FormField label={t('Limit one tool')} hint={t('Empty values keep the general limits.')}>
          <LariComboSelect
            aria-label={t('Limit one tool')}
            value=""
            allowCustom={false}
            options={free.map((name) => ({ value: name, label: toolDisplay(name).label }))}
            placeholder={t('Choose a tool')}
            onChange={(toolName) => {
              if (toolName) onChange([...value, { toolName, maxCalls: null, timeoutSeconds: null }]);
            }}
          />
        </FormField>
      )}
    </>
  );
}
