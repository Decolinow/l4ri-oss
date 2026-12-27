import React from 'react';
import { Button } from 'antd';
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, PlusOutlined } from '@ant-design/icons';
import {
  LariFormField as FormField,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { LariFormSelect as FormSelect, LariComboSelect } from '../../design-system/components';
import { AdminLoadFailure } from '../admin/loadFailure';
import type { AdminFallbackModel, AgentProvider } from '../../types';
import {
  MAX_FALLBACK_MODELS,
  fromProviderOption,
  toProviderOption,
  OWN_PROVIDER_OPTION,
  validateFallbackModels,
} from './agentFallbackModels';
import { t } from '../../i18n';

const normalize = (name: string) => name.trim().toLowerCase();

/**
 * The optional list of reserve models of an agent. Off by default (an empty list): the runtime then never switches model.
 * The list is ordered; the first reserve model is tried first.
 */
export function AgentFallbackModels({
  value,
  onChange,
  providers,
  primary,
  catalogFailure,
}: {
  value: AdminFallbackModel[];
  onChange: (next: AdminFallbackModel[]) => void;
  providers: AgentProvider[];
  /** The main model of the agent: a reserve model may not repeat it, and a row without a provider uses its provider. */
  primary: { chatClientName: string; modelId: string };
  /** Set when the provider catalog could not be loaded: the section then shows the failure instead of the rows. */
  catalogFailure?: { error: unknown; retry: () => void } | null;
}) {
  const problem = validateFallbackModels(value, primary);
  const update = (index: number, patch: Partial<AdminFallbackModel>) =>
    onChange(value.map((row, position) => (position === index ? { ...row, ...patch } : row)));
  const move = (index: number, offset: number) => {
    const next = [...value];
    const [row] = next.splice(index, 1);
    next.splice(index + offset, 0, row);
    onChange(next);
  };

  return (
    <FormSection
      title={t('Reserve models')}
      description={t('Optional. When the main model is unavailable, rate limited or out of quota before it sent anything, the agent tries these models in order. Leave the list empty to turn it off. The cost follows the model that answers.')}
    >
      {catalogFailure ? (
        <AdminLoadFailure error={catalogFailure.error} subject={t('the model catalog')} onRetry={catalogFailure.retry} />
      ) : (
        <div className="agent-fallback">
          {value.map((row, index) => {
            const provider = providers.find(
              (candidate) => normalize(candidate.name) === normalize(row.chatClientName || primary.chatClientName),
            );
            const models = provider?.models ?? [];
            return (
              <div className="agent-fallback__row" key={index} role="group" aria-label={t('Reserve model {number}', { number: index + 1 })}>
                <span className="agent-fallback__rank">{index + 1}</span>
                <FormField label={t('Provider')}>
                  <FormSelect
                    aria-label={t('Reserve model {number} provider', { number: index + 1 })}
                    title={t('Reserve model {number} provider', { number: index + 1 })}
                    allowClear={false}
                    value={toProviderOption(row.chatClientName)}
                    onChange={(event) =>
                      update(index, { chatClientName: fromProviderOption(event.target.value), modelId: '' })}
                  >
                    <option value={OWN_PROVIDER_OPTION}>{t('Same provider as the agent')}</option>
                    {providers.map((candidate) => (
                      <option key={candidate.name} value={candidate.name}>{candidate.name}</option>
                    ))}
                  </FormSelect>
                </FormField>
                <FormField label={t('Model')}>
                  <LariComboSelect
                    aria-label={t('Reserve model {number} model', { number: index + 1 })}
                    value={row.modelId}
                    options={models.map((model) => ({
                      value: model.id,
                      label: model.name && model.name !== model.id ? `${model.name} (${model.id})` : model.id,
                    }))}
                    customLabel={t('Custom model id…')}
                    customPlaceholder={t('Enter the model id')}
                    placeholder={provider ? t('Select a model') : t('Model id')}
                    onChange={(modelId) => update(index, { modelId })}
                  />
                </FormField>
                <div className="agent-fallback__actions">
                  <Button
                    type="text"
                    aria-label={t('Move reserve model {number} up', { number: index + 1 })}
                    title={t('Move reserve model {number} up', { number: index + 1 })}
                    icon={<ArrowUpOutlined aria-hidden />}
                    disabled={index === 0}
                    onClick={() => move(index, -1)}
                  />
                  <Button
                    type="text"
                    aria-label={t('Move reserve model {number} down', { number: index + 1 })}
                    title={t('Move reserve model {number} down', { number: index + 1 })}
                    icon={<ArrowDownOutlined aria-hidden />}
                    disabled={index === value.length - 1}
                    onClick={() => move(index, 1)}
                  />
                  <Button
                    type="text"
                    danger
                    aria-label={t('Remove reserve model {number}', { number: index + 1 })}
                    title={t('Remove reserve model {number}', { number: index + 1 })}
                    icon={<DeleteOutlined aria-hidden />}
                    onClick={() => onChange(value.filter((_, position) => position !== index))}
                  />
                </div>
              </div>
            );
          })}
          {value.length === 0 && <p className="agent-fallback__empty">{t('No reserve models: the agent uses its main model only.')}</p>}
          {problem && <p className="agent-fallback__problem" role="alert">{problem}</p>}
          <Button
            icon={<PlusOutlined aria-hidden />}
            disabled={value.length >= MAX_FALLBACK_MODELS}
            onClick={() => onChange([...value, { modelId: '', chatClientName: '' }])}
          >
            {t('Add reserve model')}
          </Button>
          {value.length >= MAX_FALLBACK_MODELS && (
            <span className="agent-fallback__limit">{t('At most {max} reserve models.', { max: MAX_FALLBACK_MODELS })}</span>
          )}
        </div>
      )}
    </FormSection>
  );
}
