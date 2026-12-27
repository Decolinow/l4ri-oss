import React from 'react';
import { Input } from 'antd';
import {
  LariComboSelect,
  LariFormSelect as FormSelect,
} from '../../design-system/components';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection,
} from '../../design-system/components/LariForm';
import type { AgentProvider } from '../../types';
import type { MemoryGraphStatus } from './graph/memoryGraphTypes';
import {
  describeTarget,
  findProvider,
  modelOptions,
  type GraphExtractionDraft,
} from './memoryGraphPolicy';
import { msg, t } from '../../i18n';

const HOST_DEFAULT = msg('Server default');

/** One provider and model pair: the provider list and the model list of that provider, with the free text fallback when a catalog is not known. */
function ProviderModelFields({
  providerLabel,
  modelLabel,
  emptyProviderLabel,
  providers,
  provider,
  model,
  onChange,
}: {
  providerLabel: string;
  modelLabel: string;
  emptyProviderLabel: string;
  /** `null` while the catalog of providers is not available (for example without the permission to read it): names are typed. */
  providers: AgentProvider[] | null;
  provider: string;
  model: string;
  onChange: (provider: string, model: string) => void;
}) {
  const known = providers ? findProvider(providers, provider) : undefined;
  const unknownStored = Boolean(provider.trim()) && providers !== null && !known;
  return (
    <>
      <FormField label={t(providerLabel)}>
        {providers === null ? (
          <LariComboSelect
            aria-label={t(providerLabel)}
            value={provider}
            options={[]}
            placeholder={emptyProviderLabel}
            emptyHint={t('The list of providers is not available to you: type the name of a provider module enabled for this organization.')}
            onChange={(value) => onChange(value, model)}
          />
        ) : (
          <FormSelect
            aria-label={t(providerLabel)}
            allowClear={false}
            value={known ? known.name : provider}
            onChange={(event) => {
              const next = findProvider(providers, event.target.value);
              // A model belongs to its provider: changing the provider clears it.
              onChange(next ? next.name : event.target.value, '');
            }}
          >
            <option value="">{emptyProviderLabel}</option>
            {providers.map((candidate) => <option key={candidate.name} value={candidate.name}>{candidate.name}</option>)}
            {unknownStored ? <option value={provider}>{t('{provider} (not available)', { provider })}</option> : null}
          </FormSelect>
        )}
      </FormField>
      <FormField
        label={t(modelLabel)}
        hint={provider.trim() ? t('Leave empty for the default model of the provider.') : t('Choose a provider first: a model belongs to its provider.')}
      >
        <LariComboSelect
          aria-label={t(modelLabel)}
          value={model}
          options={modelOptions(known)}
          disabled={!provider.trim()}
          allowClear
          customLabel={t('Custom model id…')}
          customPlaceholder={t('Enter the model id')}
          placeholder={provider.trim() ? t('Provider default') : t('Choose a provider first')}
          onChange={(value) => onChange(provider, value)}
        />
      </FormField>
    </>
  );
}

/**
 * The "Memory graph extraction" section of the tenant memory policy: whether the tenant extracts at all, which provider and model
 * extract and which verify, and the verification mode and threshold. An empty field follows the host default; the effective value and
 * where it comes from are shown under the form.
 */
export function MemoryGraphExtractionSection({
  draft,
  providers,
  status,
  onChange,
}: {
  draft: GraphExtractionDraft;
  providers: AgentProvider[] | null;
  status: MemoryGraphStatus | null;
  onChange: (patch: Partial<GraphExtractionDraft>) => void;
}) {
  const hostOff = status?.hostEnabled === false;
  return (
    <LariFormSection
      title={t('Memory graph extraction')}
      description={t('Which provider and model extract entities and relations from the memories of this organization, and which one checks the relations. An empty field follows the server default, then the default chat provider of the organization.')}
    >
      <div className="memory-policy__stack">
        <FormGrid columns={2}>
          <FormField
            label={t('Extraction for this organization')}
            span={2}
            hint={t('The server setting Memory:Graph:Enabled is the master switch: an organization can turn the extraction off, but cannot turn it on when the server has it off.')}
          >
            <FormSelect
              aria-label={t('Extraction for this organization')}
              allowClear={false}
              value={draft.enabled}
              onChange={(event) => onChange({ enabled: event.target.value as GraphExtractionDraft['enabled'] })}
            >
              <option value="inherit">{t('Follow the server setting')}</option>
              <option value="on">{t('On (when the server has it on)')}</option>
              <option value="off">{t('Off for this organization')}</option>
            </FormSelect>
          </FormField>
          <ProviderModelFields
            providerLabel={msg('Extraction provider')}
            modelLabel={msg('Extraction model')}
            emptyProviderLabel={t(HOST_DEFAULT)}
            providers={providers}
            provider={draft.provider}
            model={draft.model}
            onChange={(provider, model) => onChange({ provider, model })}
          />
          <ProviderModelFields
            providerLabel={msg('Verification provider')}
            modelLabel={msg('Verification model')}
            emptyProviderLabel={t('Same as the extraction')}
            providers={providers}
            provider={draft.verificationProvider}
            model={draft.verificationModel}
            onChange={(verificationProvider, verificationModel) => onChange({ verificationProvider, verificationModel })}
          />
          <FormField label={t('Verification mode')} hint={t('How much the second model call checks against the memory text.')}>
            <FormSelect
              aria-label={t('Verification mode')}
              allowClear={false}
              value={draft.verificationMode}
              onChange={(event) => onChange({ verificationMode: event.target.value as GraphExtractionDraft['verificationMode'] })}
            >
              <option value="">{t(HOST_DEFAULT)}</option>
              <option value="Off">{t('Off')}</option>
              <option value="Relations">{t('Relations')}</option>
              <option value="All">{t('Relations and entities')}</option>
            </FormSelect>
          </FormField>
          <FormField label={t('Minimum confidence')} hint={t('From 0 to 1. Facts below it are dropped.')}>
            <Input
              type="number"
              min={0}
              max={1}
              step={0.05}
              aria-label={t('Minimum confidence')}
              value={draft.minConfidence}
              placeholder={t(HOST_DEFAULT)}
              onChange={(event) => onChange({ minConfidence: event.target.value })}
            />
          </FormField>
        </FormGrid>
        {hostOff ? (
          <p className="admin-card__meta">{t('The server has the memory graph off (Memory:Graph:Enabled), so nothing is extracted whatever this section says.')}</p>
        ) : status?.extraction ? (
          <p className="admin-card__meta" aria-label={t('Effective extraction settings')}>
            {!status.verification
              ? t('In effect now: extraction by {target}.', { target: describeTarget(status.extraction) })
              : status.verification.mode === 'Off'
                ? t('In effect now: extraction by {target}; verification {mode}.', { target: describeTarget(status.extraction), mode: t(status.verification.mode) })
                : t('In effect now: extraction by {target}; verification {mode} by {verifier}.', {
                  target: describeTarget(status.extraction),
                  mode: t(status.verification.mode),
                  verifier: status.verification.inheritsExtraction ? t('the extraction provider and model') : describeTarget(status.verification.target),
                })}
          </p>
        ) : null}
      </div>
    </LariFormSection>
  );
}
