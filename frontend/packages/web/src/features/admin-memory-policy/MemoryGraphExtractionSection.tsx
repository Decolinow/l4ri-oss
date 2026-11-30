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

const HOST_DEFAULT = 'Host default';

/** One provider and model pair: the provider list and the model list of that provider, with the free text fallback when a catalog is not known. */
function ProviderModelFields({
  label,
  emptyProviderLabel,
  providers,
  provider,
  model,
  onChange,
}: {
  label: string;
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
      <FormField label={`${label} provider`}>
        {providers === null ? (
          <LariComboSelect
            aria-label={`${label} provider`}
            value={provider}
            options={[]}
            placeholder={emptyProviderLabel}
            emptyHint="The list of providers is not available to you: type the name of a provider module enabled for this tenant."
            onChange={(value) => onChange(value, model)}
          />
        ) : (
          <FormSelect
            aria-label={`${label} provider`}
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
            {unknownStored ? <option value={provider}>{provider} (not available)</option> : null}
          </FormSelect>
        )}
      </FormField>
      <FormField
        label={`${label} model`}
        hint={provider.trim() ? 'Leave empty for the default model of the provider.' : 'Choose a provider first: a model belongs to its provider.'}
      >
        <LariComboSelect
          aria-label={`${label} model`}
          value={model}
          options={modelOptions(known)}
          disabled={!provider.trim()}
          allowClear
          customLabel="Custom model id…"
          customPlaceholder="Enter the model id"
          placeholder={provider.trim() ? 'Provider default' : 'Choose a provider first'}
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
      title="Memory graph extraction"
      description="Which provider and model extract entities and relations from the memories of this tenant, and which one checks the relations. An empty field follows the host default, then the default chat provider of the tenant."
    >
      <div className="memory-policy__stack">
        <FormGrid columns={2}>
          <FormField
            label="Extraction for this tenant"
            span={2}
            hint="The host setting Memory:Graph:Enabled is the master switch: a tenant can turn the extraction off, but cannot turn it on when the host has it off."
          >
            <FormSelect
              aria-label="Extraction for this tenant"
              allowClear={false}
              value={draft.enabled}
              onChange={(event) => onChange({ enabled: event.target.value as GraphExtractionDraft['enabled'] })}
            >
              <option value="inherit">Follow the host setting</option>
              <option value="on">On (when the host has it on)</option>
              <option value="off">Off for this tenant</option>
            </FormSelect>
          </FormField>
          <ProviderModelFields
            label="Extraction"
            emptyProviderLabel={HOST_DEFAULT}
            providers={providers}
            provider={draft.provider}
            model={draft.model}
            onChange={(provider, model) => onChange({ provider, model })}
          />
          <ProviderModelFields
            label="Verification"
            emptyProviderLabel="Same as the extraction"
            providers={providers}
            provider={draft.verificationProvider}
            model={draft.verificationModel}
            onChange={(verificationProvider, verificationModel) => onChange({ verificationProvider, verificationModel })}
          />
          <FormField label="Verification mode" hint="How much the second model call checks against the memory text.">
            <FormSelect
              aria-label="Verification mode"
              allowClear={false}
              value={draft.verificationMode}
              onChange={(event) => onChange({ verificationMode: event.target.value as GraphExtractionDraft['verificationMode'] })}
            >
              <option value="">{HOST_DEFAULT}</option>
              <option value="Off">Off</option>
              <option value="Relations">Relations</option>
              <option value="All">Relations and entities</option>
            </FormSelect>
          </FormField>
          <FormField label="Minimum confidence" hint="From 0 to 1. Facts below it are dropped.">
            <Input
              type="number"
              min={0}
              max={1}
              step={0.05}
              aria-label="Minimum confidence"
              value={draft.minConfidence}
              placeholder={HOST_DEFAULT}
              onChange={(event) => onChange({ minConfidence: event.target.value })}
            />
          </FormField>
        </FormGrid>
        {hostOff ? (
          <p className="admin-card__meta">The host has the memory graph off (Memory:Graph:Enabled), so nothing is extracted whatever this section says.</p>
        ) : status?.extraction ? (
          <p className="admin-card__meta" aria-label="Effective extraction settings">
            In effect now: extraction by {describeTarget(status.extraction)}
            {status.verification
              ? `; verification ${status.verification.mode}${status.verification.mode === 'Off' ? '' : ` by ${status.verification.inheritsExtraction ? 'the extraction provider and model' : describeTarget(status.verification.target)}`}`
              : ''}.
          </p>
        ) : null}
      </div>
    </LariFormSection>
  );
}
