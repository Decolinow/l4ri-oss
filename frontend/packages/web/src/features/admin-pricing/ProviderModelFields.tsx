import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Flex, Input, Select } from 'antd';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { LariComboSelect } from '../../design-system/components/LariComboSelect';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { ModuleModelOption, ModuleModelOptionsResponse, ModuleStatus } from '../../types';
import { t } from '../../i18n';

const CUSTOM_PROVIDER = '__custom-provider__';

type CatalogState =
  | { status: 'loading' }
  | { status: 'unavailable' }
  | { status: 'ready'; models: ModuleModelOption[] };

function modelLabel(model: ModuleModelOption): string {
  const deprecated = model.lifecycle && /deprecat|retir/i.test(model.lifecycle) ? ` ${t('(deprecated)')}` : '';
  return model.name && model.name !== model.id ? `${model.name} (${model.id})${deprecated}` : `${model.id}${deprecated}`;
}

/**
 * A provider and a model name chosen from what the host knows. The provider is a select of the enabled model-provider
 * modules, with a "Custom provider" entry for a provider the host does not run. For a module the model is a searchable
 * combo fed by that module's catalog of the chosen kind (`GET /api/admin/modules/{name}/model-options?kind=`), with a
 * "Custom model name" entry because the catalog may not carry every model. Without a module list, without a catalog
 * or for a custom provider both fields are plain text, so the form never blocks. Changing the provider clears the model.
 */
export function ProviderModelFields({
  providerModules,
  provider,
  modelName,
  kind,
  onChange,
  disabled,
  autoFocus,
}: {
  /** The enabled model-provider modules. Undefined or empty means the list is not known: free text. */
  providerModules: ModuleStatus[] | undefined;
  provider: string;
  modelName: string;
  /** The price-catalog kind the model is for (`chat`, `image`, `video`...): only models of that kind are offered. */
  kind: string;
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
    if (!catalogModule) return;
    const name = catalogModule.name;
    const key = `${name}/${kind}`;
    if (requested.current.has(key)) return;
    requested.current.add(key);
    setCatalogs((current) => ({ ...current, [key]: { status: 'loading' } }));
    requestJson(`/api/admin/modules/${encodeURIComponent(name)}/model-options?kind=${encodeURIComponent(kind)}`)
      .then((options: ModuleModelOptionsResponse) => setCatalogs((current) => ({
        ...current,
        [key]: options.available && options.models.length > 0
          ? { status: 'ready', models: options.models }
          : { status: 'unavailable' },
      })))
      .catch(() => setCatalogs((current) => ({ ...current, [key]: { status: 'unavailable' } })));
  }, [catalogModule, kind, requestJson]);

  const providerInput = (
    <Input
      type="text"
      aria-label={t('Provider name')}
      placeholder={t('E.g.: openrouter')}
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
          aria-label={t('Provider')}
          className="lari-u-width-100-percent"
          showSearch={{ optionFilterProp: 'label' }}
          virtual={false}
          placeholder={t('Select a provider')}
          disabled={disabled}
          autoFocus={autoFocus}
          value={providerIsCustom ? CUSTOM_PROVIDER : (knownModule?.name ?? undefined)}
          options={[
            ...modules.map((module) => ({ value: module.name, label: module.displayName })),
            { value: CUSTOM_PROVIDER, label: t('Custom provider…') },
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

  const catalog = catalogModule ? catalogs[`${catalogModule.name}/${kind}`] : undefined;
  const models = catalog?.status === 'ready' ? catalog.models : [];
  const comboOptions = useMemo(
    () => models.map((model) => ({ value: model.id, label: modelLabel(model), title: model.description ?? undefined })),
    [models],
  );

  const modelControl = (
    <LariComboSelect
      aria-label={t('Model name')}
      value={modelName}
      options={comboOptions}
      customLabel={t('Custom model name…')}
      customPlaceholder={t('E.g.: text-embedding-3-small')}
      placeholder={catalog?.status === 'ready' ? t('Select a model') : t('E.g.: text-embedding-3-small')}
      emptyHint={catalogModule ? t('The model list of this provider is not available. Type the model name.') : undefined}
      loading={Boolean(catalogModule) && (!catalog || catalog.status === 'loading')}
      disabled={disabled}
      onChange={(next) => onChange({ provider, modelName: next })}
    />
  );

  return (
    <>
      <FormField
        label={t('Provider')}
        span={2}
        required
        hint={modules.length > 0 ? t('The enabled model providers, or a custom name for one this server does not run.') : undefined}
      >
        {providerControl}
      </FormField>
      <FormField label={t('Model name')} span={2} required>
        {modelControl}
      </FormField>
    </>
  );
}
