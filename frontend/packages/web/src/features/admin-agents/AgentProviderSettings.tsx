import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Button, Collapse, Flex } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariFormField as FormField, LariFormSection as FormSection } from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { AgentProviderOption, ModuleModelOptionsResponse } from '../../types';
import { ModuleParameterField, type ModelOptionsState } from '../admin-status/ModuleParameterField';
import {
  type ProviderOptionValues,
  pruneProviderOptions,
  readProviderOptions,
  setProviderOption,
  toParameterDefinition,
} from './agentProviderOptions';
import { ModelOverrides } from './ModelOverrides';
import { t, tn } from '../../i18n';

const idFor = (name: string) => `agent-provider-option-${name}`;

/** How many settings stay in plain view; a longer list keeps the rest under "Advanced settings". */
export const PRIMARY_OPTION_COUNT = 3;

/** A short duration code (`5m`, `1h`) written out ("5 minutes"); any other value is returned as it is. */
export function spellDuration(value: string): string {
  const found = /^(\d+)([smhd])$/.exec(value);
  if (!found) return value;
  const count = Number(found[1]);
  switch (found[2]) {
    case 's': return tn(count, '{count} second', '{count} seconds');
    case 'm': return tn(count, '{count} minute', '{count} minutes');
    case 'h': return tn(count, '{count} hour', '{count} hours');
    default: return tn(count, '{count} day', '{count} days');
  }
}

/** The control's choices with durations written out; a duration default is left to the hint, which spells it. */
function spellParameter(parameter: ReturnType<typeof toParameterDefinition>) {
  if (!parameter.allowedValues?.some((choice) => spellDuration(choice.value) !== choice.value)) return parameter;
  return {
    ...parameter,
    defaultValue: null,
    allowedValues: parameter.allowedValues.map((choice) => ({ ...choice, label: spellDuration(choice.value) })),
  };
}

function describeDefault(option: AgentProviderOption): string {
  if (option.providerValue === null || option.providerValue === '') return t('Default: not set (provider default).');
  const unit = option.unit && option.type !== 'bool' ? ` ${option.unit}` : '';
  // A switch and the automatic choice are words; other values (durations, sizes) are shown as configured.
  const value = option.type === 'bool'
    ? (option.providerValue.toLowerCase() === 'true' ? t('On') : t('Off'))
    : option.providerValue === 'Automatic' ? t('Automatic') : `${spellDuration(option.providerValue)}${unit}`;
  return t('Default: {value}.', { value });
}

function describeHint(option: AgentProviderOption): string {
  const parts = [describeDefault(option)];
  if (option.isHostPinned) parts.push(t('Fixed by server configuration; it cannot be changed per agent.'));
  else if (option.isCeiling && option.limit) parts.push(t('An agent can lower this value, not raise it above {limit}, the value set for the provider.', { limit: option.limit }));
  if (option.description) parts.push(t(option.description));
  return parts.join(' ');
}

/**
 * "Provider settings for this agent": the module parameters the chosen provider lets an agent override, each with the
 * provider's own value shown as its default and a reset action. The list belongs to the provider; choosing another one
 * drops the values that no longer apply and says so. Only values the user changed are kept in `values`.
 */
export function AgentProviderSettings({
  provider,
  values,
  onChange,
  onPruned,
  clearedNotice,
}: {
  /** Chat client (provider module) name of the agent; empty until one is chosen. */
  provider: string;
  values: ProviderOptionValues;
  onChange: (next: ProviderOptionValues) => void;
  /** Called instead of `onChange` when a stored setting the provider no longer offers is dropped on load, so the editor can count it as opened that way, not as an edit. */
  onPruned?: (kept: ProviderOptionValues) => void;
  /** Set when the editor just cleared settings of the previous provider. */
  clearedNotice?: string | null;
}) {
  const requestJson = useApiRequest();
  const [options, setOptions] = useState<AgentProviderOption[] | null>(null);
  const [failed, setFailed] = useState(false);
  const [models, setModels] = useState<ModelOptionsState | undefined>(undefined);
  const [droppedNotice, setDroppedNotice] = useState<string | null>(null);
  const valuesRef = useRef(values);
  valuesRef.current = values;
  const onChangeRef = useRef(onChange);
  onChangeRef.current = onChange;
  const onPrunedRef = useRef(onPruned);
  onPrunedRef.current = onPruned;

  useEffect(() => {
    setOptions(null);
    setFailed(false);
    setModels(undefined);
    setDroppedNotice(null);
    const name = provider.trim();
    if (!name) return undefined;
    const controller = new AbortController();
    requestJson(`/api/admin/agent-providers/${encodeURIComponent(name)}/options`, { signal: controller.signal })
      .then((body: unknown) => {
        const loaded = readProviderOptions(body);
        setOptions(loaded);
        // A stored setting the provider no longer offers is dropped here, with a notice, so it is never sent again.
        const { kept, dropped } = pruneProviderOptions(valuesRef.current, loaded);
        if (dropped.length > 0) {
          (onPrunedRef.current ?? onChangeRef.current)(kept);
          setDroppedNotice(t('Removed settings that no longer apply to {name}: {list}.', { name, list: dropped.join(', ') }));
        }
        if (loaded.some((option) => option.optionsSource === 'model-catalog')) {
          setModels({ status: 'loading' });
          requestJson(`/api/admin/modules/${encodeURIComponent(name)}/model-options?kind=chat`, { signal: controller.signal })
            .then((response: ModuleModelOptionsResponse) => setModels(
              response.available && response.models.length > 0
                ? { status: 'ready', models: response.models }
                : { status: 'unavailable' },
            ))
            .catch(() => setModels({ status: 'unavailable' }));
        }
      })
      .catch((error: unknown) => {
        if ((error as { name?: string } | null)?.name === 'AbortError') return;
        setFailed(true);
      });
    return () => controller.abort();
  }, [provider, requestJson]);

  const definitions = useMemo(
    () => (options ?? []).map((option) => ({ option, parameter: spellParameter(toParameterDefinition(option)) })),
    [options],
  );

  // Which settings the agent already changes is read once per loaded list, so a setting does not jump out of "Advanced"
  // (and lose focus) while its value is typed.
  const changedAtLoad = useMemo(
    () => new Set(Object.keys(valuesRef.current).filter((key) => valuesRef.current[key] !== '').map((key) => key.toLowerCase())),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [options],
  );

  if (!provider.trim()) return null;
  // A provider with nothing to offer shows no section at all: an empty frame would only add noise.
  if (!failed && options !== null && options.length === 0 && !droppedNotice && !clearedNotice) return null;

  const valueOf = (name: string) => Object.entries(values).find(([key]) => key.toLowerCase() === name.toLowerCase())?.[1] ?? '';
  // The first few settings stay in plain view, and so does any setting this agent already changes: an override is never hidden.
  const isPrimary = (index: number, name: string) => index < PRIMARY_OPTION_COUNT || changedAtLoad.has(name.toLowerCase());
  const primary = definitions.filter(({ option }, index) => isPrimary(index, option.name));
  const advanced = definitions.filter(({ option }, index) => !isPrimary(index, option.name));

  const renderOption = ({ option, parameter }: (typeof definitions)[number]) => {
    const current = valueOf(option.name);
    const id = idFor(option.name);
    return (
      <FormField key={option.name} label={t(option.displayName)} hint={describeHint(option)} htmlFor={id}>
        <div className="agent-provider-setting" id={`${id}-row`}>
          <div className="agent-provider-setting__control">
            <ModuleParameterField
              parameter={parameter}
              inputId={id}
              value={current}
              onChange={(next) => onChange(setProviderOption(values, option.name, next))}
              modelOptions={models}
            />
          </div>
          <Button
            type="link"
            size="small"
            disabled={current === '' || option.isHostPinned}
            aria-label={t('Reset {name} to the provider default', { name: t(option.displayName) })}
            title={t('Reset {name} to the provider default', { name: t(option.displayName) })}
            onClick={() => onChange(setProviderOption(values, option.name, ''))}
          >
            {t('Reset to default')}
          </Button>
        </div>
        {!option.isHostPinned && (
          <ModelOverrides parameter={parameter} inputId={id} values={values} onChange={onChange} models={models} />
        )}
      </FormField>
    );
  };

  // One callout for what changed in the list, not one banner per cause.
  const changeNotice = [clearedNotice, droppedNotice].filter(Boolean).join(' ');

  return (
    <FormSection
      title={t('Provider settings for this agent')}
      description={t('Override how the provider runs this agent only. A setting you leave alone follows the provider configuration, so a later change there still applies.')}
    >
      <Flex vertical gap="middle">
        {changeNotice && <LariAlert tone={droppedNotice ? 'warning' : 'info'}>{changeNotice}</LariAlert>}
        {failed && <LariAlert tone="warning">{t('The provider settings could not be loaded. The agent keeps the values it has.')}</LariAlert>}
        {options === null && !failed && <LariLoader variant="inline" label={t('Loading provider settings…')} />}
      </Flex>
      {primary.map(renderOption)}
      {advanced.length > 0 && (
        <Collapse
          ghost
          size="small"
          className="agent-provider-advanced"
          items={[{
            key: 'advanced',
            label: t('Advanced settings ({total})', { total: advanced.length }),
            children: advanced.map(renderOption),
          }]}
        />
      )}
    </FormSection>
  );
}
