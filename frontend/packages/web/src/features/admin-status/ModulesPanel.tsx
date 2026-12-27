import { readableActor } from '../../utils/labels';
import React, { useCallback, useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import {
  ActiveVectorStoreResponse,
  HostPersistence,
  ModuleModelOptionsResponse,
  ModuleParameterDefinition,
  ModuleParametersResponse,
  ModuleStatus,
} from '../../types';
import {
  Alert,
  Button,
  Card,
  Flex,
  Select,
  Space,
  Switch,
  Table,
  Typography,
} from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariModal } from '../../design-system/components/LariModal';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariClampedText } from '../../design-system/components/LariClampedText';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { SettingOutlined } from '@ant-design/icons';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { interfaceRelativeTimeFormat } from '../../utils/formatting';
import { ModelOptionsByKind, ModelOptionsState, moduleParameterChange, validateModuleParameter } from './ModuleParameterField';
import { ModuleConfigureForm, describeMissingParameters, moduleParameterLabel } from './ModuleConfigureForm';
import { msg, t } from '../../i18n';

const MODULE_CATEGORY_LABELS: Record<ModuleStatus['category'], string> = {
  ModelProvider: msg('Model provider'),
  VectorStorage: msg('Vector storage'),
  Persistence: msg('Persistence'),
  Cache: msg('Cache'),
  DocumentParsing: msg('Document parsing'),
  GraphStorage: msg('Graph storage'),
  EventBus: msg('Event bus'),
  Analytics: msg('Analytics'),
  Streaming: msg('Streaming'),
  Ocr: msg('OCR'),
  GuardRails: msg('Guard rails'),
  Plugins: msg('Plugins'),
  Eval: msg('Evaluation'),
  Channels: msg('Channels'),
  Storage: msg('Storage'),
  Distribution: msg('Distribution'),
  Social: msg('Social'),
  Prompts: msg('Prompt catalog'),
  Skills: msg('Skills'),
  Export: msg('Export'),
};

/** Where the host keeps its core state, in words an operator can act on, with the areas that stay in memory. The configuration keys are listed apart, for the operator. */
interface PersistenceDescription {
  title: string;
  detail: string;
  tone: 'warning' | 'info';
  /** Configuration keys and file names with what each does; shown under "Technical details". */
  keys: Array<[string, string]>;
}

function describePersistence(persistence: HostPersistence): PersistenceDescription {
  const base = describeBackend(persistence);
  const inMemory = persistence.coverage?.inMemory ?? [];
  // For the in-memory backend everything is in memory already; the warning says so.
  const note = persistence.backend !== 'memory' && inMemory.length > 0
    ? t('Kept after a restart, except these, which are lost: {areas}.', { areas: inMemory.join(', ') })
    : persistence.backend !== 'memory' ? t('Kept after a restart.') : t('Lost on restart.');
  return { ...base, detail: `${base.detail} ${note}` };
}

function describeBackend(persistence: HostPersistence): PersistenceDescription {
  switch (persistence.backend) {
    case 'memory':
      return {
        title: t('In memory (default)'),
        detail: t('Configuration, users, module settings, secrets, agents and chat history are lost when the server restarts. Ask the server operator to connect a database to keep them across restarts (the Compose install does by default), or use a server that registers a database store.'),
        tone: 'warning',
        keys: [['ConnectionStrings__Mongo', t('connects MongoDB')], ['compose.no-persistence.yaml', t('turns the Compose database off')]],
      };
    case 'mongodb':
      return {
        title: 'MongoDB',
        detail: t('Configured by the server. It holds users, module settings, secrets, agents, chat sessions and run history across restarts.'),
        tone: 'info',
        keys: persistence.configurationKey ? [[persistence.configurationKey, t('connection setting')]] : [],
      };
    case 'postgresql':
      return {
        title: 'PostgreSQL',
        detail: t('Configured by the server. It holds users, module settings and secrets across restarts.'),
        tone: 'info',
        keys: [],
      };
    default:
      return {
        title: t('Custom store'),
        detail: t('This server registers its own store; whether it survives restarts depends on that store.'),
        tone: 'info',
        keys: persistence.storeType ? [[persistence.storeType, t('store type')]] : [],
      };
  }
}

/** A core module the operator selected in host configuration (a persistence or cache backend), as opposed to one the framework itself needs. */
function isHostConfiguredModule(module: ModuleStatus): boolean {
  return module.isCore && (Boolean(module.hostConfigurationKey) || module.category === 'Persistence' || module.category === 'Cache');
}

const HOST_CONFIGURED_TEXT = msg("Configured by the server. It stores this server's state (users, module settings, secrets and more), so it cannot be turned off here; remove it from the server configuration to run without it.");

const REQUIRED_MODULE_TEXT = msg('Required by the framework — cannot be disabled.');

function VectorStoreState({ resolved }: { resolved: NonNullable<ActiveVectorStoreResponse['resolved']> }) {
  const name = resolved.displayName ?? resolved.name;
  if (resolved.state === 'not_configured') {
    return (
      <LariAlert tone="warning" heading={t('Vector store: {name} is not configured', { name: String(name) })}>
        {t('Knowledge search and indexing fail until it is. To fix it, choose Configure on that module and fill in: {settings}.', { settings: resolved.missingParameters.map(moduleParameterLabel).join(', ') })}
      </LariAlert>
    );
  }

  if (resolved.state === 'unavailable') {
    return (
      <LariAlert tone="warning" heading={t('Vector store: {name} is unavailable', { name: name ?? t('unknown') })}>
        {t('The server could not set it up. Check its settings and the server log.')}
      </LariAlert>
    );
  }

  return (
    <Typography.Text>
      {resolved.state === 'ready' ? t('Vector store in use: {name} (configured)', { name: String(name) }) : t('Vector store in use: the server default')}
    </Typography.Text>
  );
}

const categoryLabel = (category: ModuleStatus['category']): string =>
  MODULE_CATEGORY_LABELS[category] ? t(MODULE_CATEGORY_LABELS[category]) : category;

function formatRelativeUpdatedAt(value: string | null, locale: string): string {
  if (!value) return t('Never changed');
  const timestamp = Date.parse(value);
  if (!Number.isFinite(timestamp)) return t('Never changed');

  const differenceSeconds = Math.round((timestamp - Date.now()) / 1000);
  const absoluteSeconds = Math.abs(differenceSeconds);
  // The words are the interface language's; only the date fallback below follows the regional format.
  const relative = interfaceRelativeTimeFormat({ numeric: 'auto', style: 'short' });
  if (absoluteSeconds < 60) return relative.format(0, 'second');
  if (absoluteSeconds < 60 * 60) return relative.format(Math.round(differenceSeconds / 60), 'minute');
  if (absoluteSeconds < 24 * 60 * 60) return relative.format(Math.round(differenceSeconds / (60 * 60)), 'hour');
  if (absoluteSeconds < 7 * 24 * 60 * 60) return relative.format(Math.round(differenceSeconds / (24 * 60 * 60)), 'day');
  return new Intl.DateTimeFormat(locale, { month: 'short', day: 'numeric' }).format(timestamp);
}

export default function ModulesPanel({
  modules,
  onModulesChange,
  onError,
  category,
  onCategoryChange,
}: {
  modules: ModuleStatus[];
  onModulesChange: (modules: ModuleStatus[]) => void;
  onError: (message: string | null) => void;
  /** The category the list is filtered on (address `?category=`); empty or omitted shows every module. */
  category?: string;
  onCategoryChange?: (category: string) => void;
}) {
  const { formatDate, locale } = useAdminFormatters();
  const [ownCategory, setOwnCategory] = useState('');
  const categoryFilter = category ?? ownCategory;
  const [togglingModule, setTogglingModule] = useState<string | null>(null);
  const [configuringModule, setConfiguringModule] = useState<ModuleStatus | null>(null);
  const [moduleParameters, setModuleParameters] = useState<ModuleParameterDefinition[]>([]);
  const [paramDraftValues, setParamDraftValues] = useState<Record<string, string>>({});
  const [savingParams, setSavingParams] = useState(false);
  const [loadingParams, setLoadingParams] = useState(false);
  const [modelOptions, setModelOptions] = useState<ModelOptionsState | undefined>(undefined);
  const [modelOptionsByKind, setModelOptionsByKind] = useState<ModelOptionsByKind>({});
  const [activeVectorStore, setActiveVectorStoreState] = useState<ActiveVectorStoreResponse | null>(null);
  const [persistence, setPersistence] = useState<HostPersistence | null>(null);
  const [savingActiveVectorStore, setSavingActiveVectorStore] = useState(false);
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();

  const load = useCallback(async () => {
    const [vectorStore, hostPersistence] = await Promise.all([
      requestJson('/api/admin/modules/active-vector-store'),
      // An older API has no such endpoint: the page then simply omits the summary.
      requestJson('/api/admin/modules/persistence').catch(() => null),
    ]);
    setActiveVectorStoreState(vectorStore);
    setPersistence(hostPersistence);
  }, [requestJson]);

  useEffect(() => {
    load().catch(loadFailure.fail);
  }, [load, loadFailure.attempt, loadFailure.fail]);

  // A change of choice, switch or settings changes what retrieval resolves. A failure here keeps what was shown.
  const refreshVectorStoreState = async () => {
    try {
      setActiveVectorStoreState(await requestJson('/api/admin/modules/active-vector-store'));
    } catch {
      // The page was already loaded; the state refreshes with the next load.
    }
  };

  const selectActiveVectorStore = async (moduleName: string) => {
    setSavingActiveVectorStore(true);
    onError(null);
    try {
      await requestJson('/api/admin/modules/active-vector-store', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ moduleName }),
      });
      setActiveVectorStoreState((previous) => previous ? { ...previous, active: moduleName } : previous);
      await refreshVectorStoreState();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to set the active vector store.'));
    } finally {
      setSavingActiveVectorStore(false);
    }
  };

  const toggleModule = async (module: ModuleStatus) => {
    setTogglingModule(module.name);
    onError(null);
    try {
      const updated = await requestJson(`/api/admin/modules/${encodeURIComponent(module.name)}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ isEnabled: !module.isEnabled }),
      }) as ModuleStatus;
      onModulesChange(modules.map((candidate) => candidate.name === updated.name ? updated : candidate));
      await refreshVectorStoreState();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to update the module.'));
    } finally {
      setTogglingModule(null);
    }
  };

  const startConfigure = async (module: ModuleStatus) => {
    setConfiguringModule(module);
    setLoadingParams(true);
    onError(null);
    try {
      const data = await requestJson(`/api/admin/modules/${encodeURIComponent(module.name)}/parameters`) as ModuleParametersResponse;
      setModuleParameters(data.parameters);
      setParamDraftValues(Object.fromEntries(data.parameters.map((parameter) => [parameter.name, parameter.value ?? ''])));
      const catalogParameters = data.parameters.filter((parameter) => parameter.optionsSource === 'model-catalog');
      const toState = (options: ModuleModelOptionsResponse): ModelOptionsState => (
        options.available && options.models.length > 0
          ? { status: 'ready', models: options.models }
          : { status: 'unavailable' });
      // A media model field asks for the models of its own kind (image, speech, video ...); the other fields use the module's default list.
      const kinds = Array.from(new Set(catalogParameters.map((parameter) => parameter.modelKind).filter((kind): kind is string => !!kind)));
      setModelOptions(catalogParameters.some((parameter) => !parameter.modelKind) ? { status: 'loading' } : undefined);
      setModelOptionsByKind(Object.fromEntries(kinds.map((kind) => [kind, { status: 'loading' } as ModelOptionsState])));
      // The form is usable before the lists arrive, and stays usable (free text) when a list cannot be read.
      const base = `/api/admin/modules/${encodeURIComponent(module.name)}/model-options`;
      if (catalogParameters.some((parameter) => !parameter.modelKind)) {
        requestJson(base)
          .then((options: ModuleModelOptionsResponse) => setModelOptions(toState(options)))
          .catch(() => setModelOptions({ status: 'unavailable' }));
      }
      kinds.forEach((kind) => {
        requestJson(`${base}?kind=${encodeURIComponent(kind)}`)
          .then((options: ModuleModelOptionsResponse) => setModelOptionsByKind((current) => ({ ...current, [kind]: toState(options) })))
          .catch(() => setModelOptionsByKind((current) => ({ ...current, [kind]: { status: 'unavailable' } })));
      });
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to load module parameters.'));
      setConfiguringModule(null);
    } finally {
      setLoadingParams(false);
    }
  };

  const saveParameters = async () => {
    if (!configuringModule) return;
    setSavingParams(true);
    onError(null);
    try {
      const values = new Map(moduleParameters.flatMap((parameter) => {
        const value = moduleParameterChange(parameter, paramDraftValues[parameter.name] ?? '');
        return value === null ? [] : [[parameter.name, value] as const];
      }));
      const changed = moduleParameters.filter((parameter) => values.has(parameter.name));
      await Promise.all(changed.map((parameter) => requestJson(
        `/api/admin/modules/${encodeURIComponent(configuringModule.name)}/parameters/${encodeURIComponent(parameter.name)}`,
        {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ value: values.get(parameter.name) }),
        }
      )));
      // The saved values change what the list reports ("Needs configuration", the enabled switch, the Updated column):
      // read the list again instead of waiting for a page reload. A failure here must not hide that the save worked.
      try {
        const refreshed = await requestJson('/api/admin/modules') as ModuleStatus[];
        onModulesChange(refreshed);
      } catch {
        onModulesChange(modules.map((candidate) => candidate.name === configuringModule.name
          ? { ...candidate, missingRequiredParameters: candidate.missingRequiredParameters?.filter((name) => (values.get(name) ?? '') === '') }
          : candidate));
      }
      await refreshVectorStoreState();
      setConfiguringModule(null);
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save parameters.'));
    } finally {
      setSavingParams(false);
    }
  };

  const enabledVectorStorageModules = modules.filter((module) => module.category === 'VectorStorage' && module.isEnabled);
  const enabledModuleCategories = new Set(modules.filter((module) => module.isEnabled).map((module) => module.category));

  // A module whose every parameter is host-pinned or read-only (for example the storage providers) has nothing to save.
  const allParametersLocked = !loadingParams
    && moduleParameters.length > 0
    && moduleParameters.every((parameter) => parameter.isHostPinned);

  const hasInvalidParameter = moduleParameters.some((parameter) =>
    validateModuleParameter(parameter, paramDraftValues[parameter.name] ?? '') !== null);

  const closeConfigure = () => {
    if (!savingParams) {
      setConfiguringModule(null);
      setModuleParameters([]);
      setParamDraftValues({});
      setModelOptions(undefined);
      setModelOptionsByKind({});
    }
  };

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('System status')} onRetry={loadFailure.retry} />;
  }

  const categoriesPresent = Array.from(new Set(modules.map((module) => module.category)));
  const visibleModules = categoryFilter ? modules.filter((module) => module.category === categoryFilter) : modules;

  const persistenceInfo = persistence ? describePersistence(persistence) : null;
  const requiresText = (module: ModuleStatus, requirementUnmet: boolean) =>
    {
    const category = categoryLabel(module.requiredCategory!);
    return requirementUnmet ? t('Requires: {category} (not enabled yet)', { category }) : t('Requires: {category}', { category });
  };

  return (
    <Flex vertical gap="large">
      <Card title={<Space><lariIcons.api aria-hidden /> {t('Modules')}</Space>}>
        <Typography.Paragraph>
          {t('Add-ons installed on this server. Turn one on to use it in your organization; if it says something is missing, choose Configure and fill it in.')}
        </Typography.Paragraph>
        <Flex align="center" gap="small" wrap>
          <Typography.Text>{t('Category:')}</Typography.Text>
          <Select
            value={categoryFilter || ''}
            aria-label={t('Module category filter')}
            options={[
              { value: '', label: t('All categories') },
              ...categoriesPresent.map((value) => ({ value, label: categoryLabel(value) })),
            ]}
            onChange={(value) => {
              setOwnCategory(value);
              onCategoryChange?.(value);
            }}
          />
        </Flex>
        {persistenceInfo && (
          <LariAlert tone={persistenceInfo.tone} heading={t('Persistence: {title}', { title: persistenceInfo.title })}>
            {persistenceInfo.detail}
            {persistenceInfo.keys.length > 0 && (
              <LariTechnicalDetails>
                <ul className="lari-module-keys">
                  {persistenceInfo.keys.map(([key, what]) => <li key={key}><code>{key}</code> {what}</li>)}
                </ul>
              </LariTechnicalDetails>
            )}
          </LariAlert>
        )}
        {activeVectorStore?.resolved && <VectorStoreState resolved={activeVectorStore.resolved} />}
        {activeVectorStore && enabledVectorStorageModules.length > 1 && (
          <Flex align="center" gap="small" wrap>
            <Typography.Text>{t('Active vector store:')}</Typography.Text>
            <Select
              value={activeVectorStore.active ?? undefined}
              disabled={savingActiveVectorStore}
              placeholder={t('Select a module')}
              aria-label={t('Active vector store:')}
              options={enabledVectorStorageModules.map((module) => ({ value: module.name, label: module.displayName }))}
              onChange={selectActiveVectorStore}
            />
            {savingActiveVectorStore && <LariLoader variant="inline" hiddenLabel={t('Saving')} delayMs={0} />}
          </Flex>
        )}
        <Table<ModuleStatus>
          rowKey="name"
          className="lari-module-table"
          dataSource={visibleModules}
          size="small"
          tableLayout="fixed"
          pagination={{ pageSize: 25, hideOnSinglePage: true, showSizeChanger: false }}
          locale={{ emptyText: categoryFilter ? t('No modules in this category. Choose “All categories” to see the rest.') : t('No modules are installed on this server.') }}
          columns={[
            {
              title: t('Module'),
              key: 'module',
              width: '25%',
              render: (_value, module) => {
                const requirementUnmet = Boolean(module.requiredCategory && !module.isEnabled && !enabledModuleCategories.has(module.requiredCategory));
                // The note line (what it needs, or why it cannot be turned off) is one line, so every row has the same shape.
                const note = module.requiredCategory
                  ? requiresText(module, requirementUnmet)
                  : module.isCore ? t(isHostConfiguredModule(module) ? HOST_CONFIGURED_TEXT : REQUIRED_MODULE_TEXT) : null;
                return <div className="lari-module-cell">
                  <Typography.Text strong ellipsis={{ tooltip: module.displayName }}>{module.displayName}</Typography.Text>
                  {module.description && <Typography.Text type="secondary"><LariClampedText text={t(module.description)} lines={2} maxWidth={420} /></Typography.Text>}
                  {note && <Typography.Text type="secondary" ellipsis={{ tooltip: note }}>{note}</Typography.Text>}
                </div>;
              },
            },
            {
              title: t('Category'),
              key: 'category',
              width: '16%',
              render: (_value, module) => <LariStatusTag status={categoryLabel(module.category)} tone="neutral" />,
            },
            {
              title: t('Updated'),
              key: 'updatedAt',
              width: '12%',
              ellipsis: true,
              render: (_value, module) => {
                const updatedAt = module.updatedAt ? formatDate(module.updatedAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'short' }) : '';
                const actor = readableActor(module.updatedBy);
                const auditDetails = updatedAt && actor ? t('{date} by {actor}', { date: updatedAt, actor }) : updatedAt || actor;
                return <Typography.Text type="secondary" title={auditDetails || t('Never changed')} ellipsis>{formatRelativeUpdatedAt(module.updatedAt, locale)}</Typography.Text>;
              },
            },
            {
              title: t('Enabled'),
              key: 'enabled',
              width: '29%',
              render: (_value, module) => {
                const requirementUnmet = Boolean(module.requiredCategory && !module.isEnabled && !enabledModuleCategories.has(module.requiredCategory));
                if (module.isCore) {
                  return isHostConfiguredModule(module)
                    ? <LariStatusTag status={t('Server-configured')} labels={{ [t('Server-configured')]: t('Server-configured') }} tone="success" />
                    : <LariStatusTag status={t('Required')} tone="neutral" />;
                }
                const missing = module.missingRequiredParameters ?? [];
                return <Flex vertical gap={2} className="lari-u-min-width-0">
                  <Space title={requirementUnmet ? t('Enable a {category} module first.', { category: categoryLabel(module.requiredCategory!) }) : undefined}>
                    <Switch
                      aria-label={t('Enable {name} for this organization', { name: module.displayName })}
                      checked={module.isEnabled}
                      size="small"
                      disabled={togglingModule === module.name || requirementUnmet}
                      onChange={() => toggleModule(module)}
                    />
                    {module.isEnabled ? t('Enabled') : t('Disabled')}
                  </Space>
                  {missing.length > 0 && (
                    <Button type="link" size="small" className="lari-module-missing" onClick={() => startConfigure(module)}>
                      {describeMissingParameters(missing)}
                    </Button>
                  )}
                </Flex>;
              },
            },
            {
              title: t('Actions'),
              key: 'actions',
              width: '18%',
              render: (_value, module) => <Button size="small" icon={<SettingOutlined aria-hidden />} aria-label={t('Configure {name}', { name: module.displayName })} onClick={() => startConfigure(module)}>{t('Configure')}</Button>,
            },
          ]}
        />
      </Card>

      {configuringModule && (
      <LariModal
        wide
        title={t('Configure {name}', { name: configuringModule.displayName })}
        onClose={closeConfigure}
        footer={allParametersLocked ? <Button onClick={closeConfigure}>{t('Close')}</Button> : (
          <Space>
            <Button onClick={closeConfigure} disabled={savingParams}>{t('Cancel')}</Button>
            <Button type="primary" onClick={saveParameters} loading={savingParams} disabled={loadingParams || hasInvalidParameter}>{t('Save module settings')}</Button>
          </Space>
        )}
      >
        {loadingParams ? <LariLoader variant="page" label={t('Loading parameters...')} /> : moduleParameters.length === 0 ? <Typography.Paragraph>{t('This module has no configurable parameters.')}</Typography.Paragraph> : (
          <ModuleConfigureForm
            module={configuringModule}
            parameters={moduleParameters}
            values={paramDraftValues}
            onValueChange={(name, value) => setParamDraftValues((previous) => ({ ...previous, [name]: value }))}
            disabled={savingParams}
            modelOptions={modelOptions}
            modelOptionsByKind={modelOptionsByKind}
          />
        )}
      </LariModal>
      )}
    </Flex>
  );
}
