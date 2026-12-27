import React, { useState } from 'react';
import { Button, Flex, Input } from 'antd';
import type { ModuleParameterDefinition } from '../../types';
import { ModuleParameterField, type ModelOptionsState } from '../admin-status/ModuleParameterField';
import { modelOptionKey, modelOverridesOf, setProviderOption, type ProviderOptionValues } from './agentProviderOptions';
import { t } from '../../i18n';
import './agentEditor.css';

/** The values of one provider setting that apply to a single model: edit, remove, or add one by model id. */
export function ModelOverrides({
  parameter,
  inputId,
  values,
  onChange,
  models,
}: {
  parameter: ModuleParameterDefinition;
  inputId: string;
  values: ProviderOptionValues;
  onChange: (next: ProviderOptionValues) => void;
  models?: ModelOptionsState;
}) {
  const [model, setModel] = useState('');
  // A model picked with no value yet has no entry to store, so it is remembered here until a value is typed.
  const [pending, setPending] = useState<string[]>([]);
  const stored = modelOverridesOf(values, parameter.name);
  const rows = [
    ...stored,
    ...pending.filter((id) => !stored.some((row) => row.model === id)).map((id) => ({ model: id, value: '' })),
  ];
  const displayName = parameter.displayName;
  const add = () => {
    const id = model.trim();
    if (!id) return;
    setPending((current) => (current.includes(id) ? current : [...current, id]));
    setModel('');
  };

  return (
    <Flex vertical gap="small">
      {rows.map((row) => (
        <Flex key={row.model} gap="small" align="center" wrap>
          <label htmlFor={`${inputId}-${row.model}`}>{t('{name} for {model}', { name: displayName, model: row.model })}</label>
          <ModuleParameterField
            parameter={parameter}
            inputId={`${inputId}-${row.model}`}
            value={row.value}
            onChange={(next) => {
              setPending((current) => (current.includes(row.model) ? current : [...current, row.model]));
              onChange(setProviderOption(values, modelOptionKey(parameter.name, row.model), next));
            }}
            modelOptions={models}
          />
          <Button
            type="link"
            size="small"
            aria-label={t('Remove the value of {name} for {model}', { name: displayName, model: row.model })}
            title={t('Remove the value of {name} for {model}', { name: displayName, model: row.model })}
            onClick={() => {
              setPending((current) => current.filter((id) => id !== row.model));
              onChange(setProviderOption(values, modelOptionKey(parameter.name, row.model), ''));
            }}
          >
            {t('Remove')}
          </Button>
        </Flex>
      ))}
      <Flex gap="small" align="center" wrap>
        <Input
          size="small"
          className="agent-model-override__input"
          value={model}
          placeholder={t('Model id')}
          aria-label={t('Model for a separate value of {name}', { name: displayName })}
          title={t('Model for a separate value of {name}', { name: displayName })}
          onChange={(event) => setModel(event.target.value)}
          onPressEnter={(event) => { event.preventDefault(); add(); }}
        />
        <Button type="link" size="small" disabled={!model.trim()} onClick={add}>{t('Add value for this model')}</Button>
      </Flex>
    </Flex>
  );
}
