import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Flex, Input, Select } from 'antd';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { LariComboSelect } from '../../design-system/components/LariComboSelect';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { ModuleModelOption, ModuleModelOptionsResponse, ModuleStatus } from '../../types';

const CUSTOM_PROVIDER = '__custom-provider__';

type CatalogState =
  | { status: 'loading' }
  | { status: 'unavailable' }
  | { status: 'ready'; models: ModuleModelOption[] };

function modelLabel(model: ModuleModelOption): string {
  const deprecated = model.lifecycle && /deprecat|retir/i.test(model.lifecycle) ? ' (deprecated)' : '';
  return model.name && model.name !== model.id ? `${model.name} (${model.id})${deprecated}` : `${model.id}${deprecated}`;
}

/**
 * A provider and a model name chosen from what the host knows. The provider is a select of the enabled model-provider
 * modules, with a "Custom provider" entry for a provider the host does not run. For a module the model is a searchable
 * combo fed by that module's catalog (`GET /api/admin/modules/{name}/model-options`), with a "Custom model name" entry
 * because the catalog lists chat models and may not carry every embedding model. Without a module list, without a catalog
 * or for a custom provider both fields are plain text, so the form never blocks. Changing the provider clears the model.
 */
export function ProviderModelFields({
  providerModules,
  provider,
  modelName,
  onChange,
  disabled,
  autoFocus,
}: {
  /** The enabled model-provider modules. Undefined or empty means the list is not known: free text. */
  providerModules: ModuleStatus[] | undefined;
  provider: string;
  modelName: string;
  onChange: (next: { provider: string; modelName: string }) => void;
  disabled?: boolean;
  autoFocus?: boolean;
}) {
  const requestJson = useApiRequest();
  const [customProviderRequested, setCustomProviderRequested] = useState(false);
  const [catalogs, setCatalogs] = useState<Record<string, CatalogState>>({});
  const requested = useRef(new Set<string>());

  const modules = useMemo(
    () => (providerModules ?? []).filter((module) => module.category === 'ModelProvider' && module.isEnabled),
    [providerModules],
  );
  const knownModule = modules.find((module) => module.name.toLowerCase() === provider.trim().toLowerCase());
  const providerIsCustom = customProviderRequested || (Boolean(provider.trim()) && !knownModule);
  const catalogModule = modules.length > 0 && !providerIsCustom ? knownModule : undefined;

  useEffect(() => {
    if (!catalogModule || requested.current.has(catalogModule.name)) return;
    requested.current.add(catalogModule.name);
    const name = catalogModule.name;
    setCatalogs((current) => ({ ...current, [name]: { status: 'loading' } }));
    requestJson(`/api/admin/modules/${encodeURIComponent(name)}/model-options`)
      .then((options: ModuleModelOptionsResponse) => setCatalogs((current) => ({
        ...current,
        [name]: options.available && options.models.length > 0
          ? { status: 'ready', models: options.models }
          : { status: 'unavailable' },
      })))
      .catch(() => setCatalogs((current) => ({ ...current, [name]: { status: 'unavailable' } })));
  }, [catalogModule, requestJson]);

  const providerInput = (
    <Input
      type="text"
      aria-label="Provider name"
      placeholder="E.g.: openrouter"
      value={provider}
      onChange={(event) => onChange({ provider: event.target.value, modelName })}
      disabled={disabled}
      autoFocus={autoFocus}
    />
  );

  const providerControl = modules.length === 0
    ? providerInput
    : (
      <Flex vertical gap="small">
        <Select
          aria-label="Provider"
          className="lari-u-width-100-percent"
          showSearch={{ optionFilterProp: 'label' }}
          virtual={false}
          placeholder="Select a provider"
          disabled={disabled}
          autoFocus={autoFocus}
          value={providerIsCustom ? CUSTOM_PROVIDER : (knownModule?.name ?? undefined)}
          options={[
            ...modules.map((module) => ({ value: module.name, label: module.displayName })),
            { value: CUSTOM_PROVIDER, label: 'Custom provider…' },
          ]}
          onChange={(next) => {
            if (next === CUSTOM_PROVIDER) {
              setCustomProviderRequested(true);
              return;
            }
            setCustomProviderRequested(false);
            if (next !== knownModule?.name) onChange({ provider: next ?? '', modelName: '' });
          }}
        />
        {providerIsCustom && providerInput}
      </Flex>
    );

  const catalog = catalogModule ? catalogs[catalogModule.name] : undefined;
  const models = catalog?.status === 'ready' ? catalog.models : [];
  const comboOptions = useMemo(
    () => models.map((model) => ({ value: model.id, label: modelLabel(model), title: model.description ?? undefined })),
    [models],
  );

  const modelControl = (
    <LariComboSelect
      aria-label="Model name"
      value={modelName}
      options={comboOptions}
      customLabel="Custom model name…"
      customPlaceholder="E.g.: text-embedding-3-small"
      placeholder={catalog?.status === 'ready' ? 'Select a model' : 'E.g.: text-embedding-3-small'}
      emptyHint={catalogModule ? 'The model list of this provider is not available. Type the model name.' : undefined}
      loading={Boolean(catalogModule) && (!catalog || catalog.status === 'loading')}
      disabled={disabled}
      onChange={(next) => onChange({ provider, modelName: next })}
    />
  );

  return (
    <>
      <FormField
        label="Provider"
        span={2}
        required
        hint={modules.length > 0 ? 'The enabled model providers, or a custom name for one this host does not run.' : undefined}
      >
        {providerControl}
      </FormField>
      <FormField label="Model name" span={2} required>
        {modelControl}
      </FormField>
    </>
  );
}
