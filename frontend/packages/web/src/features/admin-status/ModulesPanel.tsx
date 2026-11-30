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
  Modal,
  Select,
  Space,
  Switch,
  Table,
  Typography,
} from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariClampedText } from '../../design-system/components/LariClampedText';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { SettingOutlined } from '@ant-design/icons';
import { useFormatters } from '../../hooks/useFormatters';
import { ModelOptionsState, validateModuleParameter } from './ModuleParameterField';
import { ModuleConfigureForm, describeMissingParameters } from './ModuleConfigureForm';

const MODULE_CATEGORY_LABELS: Record<ModuleStatus['category'], string> = {
  ModelProvider: 'Model provider',
  VectorStorage: 'Vector storage',
  Persistence: 'Persistence',
  Cache: 'Cache',
  DocumentParsing: 'Document parsing',
  GraphStorage: 'Graph storage',
  EventBus: 'Event bus',
  Analytics: 'Analytics',
  Streaming: 'Streaming',
  Ocr: 'OCR',
  GuardRails: 'Guard rails',
  Plugins: 'Plugins',
  Eval: 'Evaluation',
  Channels: 'Channels',
  Storage: 'Storage',
  Distribution: 'Distribution',
  Social: 'Social',
  Prompts: 'Prompt catalog',
  Skills: 'Skills',
  Export: 'Export',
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
    ? ` Durable: yes. Still in memory, lost on restart: ${inMemory.join(', ')}.`
    : persistence.backend !== 'memory' ? ' Durable: yes.' : ' Durable: no.';
  return { ...base, detail: base.detail + note };
}

function describeBackend(persistence: HostPersistence): PersistenceDescription {
  switch (persistence.backend) {
    case 'memory':
      return {
        title: 'In memory (default)',
        detail: 'Configuration, users, module settings, secrets, agents and chat history are lost when the host restarts. Ask the host operator to connect a database to keep them across restarts (the Compose install does by default), or use a host that registers a database store.',
        tone: 'warning',
        keys: [['ConnectionStrings__Mongo', 'connects MongoDB'], ['compose.no-persistence.yaml', 'turns the Compose database off']],
      };
    case 'mongodb':
      return {
        title: 'MongoDB',
        detail: 'Configured by the host. It holds users, module settings, secrets, agents, chat sessions and run history across restarts.',
        tone: 'info',
        keys: persistence.configurationKey ? [[persistence.configurationKey, 'connection setting']] : [],
      };
    case 'postgresql':
      return {
        title: 'PostgreSQL',
        detail: 'Configured by the host. It holds users, module settings and secrets across restarts.',
        tone: 'info',
        keys: [],
      };
    default:
      return {
        title: 'Custom store',
        detail: 'This host registers its own store; whether it survives restarts depends on that store.',
        tone: 'info',
        keys: persistence.storeType ? [[persistence.storeType, 'store type']] : [],
      };
  }
}

/** A core module the operator selected in host configuration (a persistence or cache backend), as opposed to one the framework itself needs. */
function isHostConfiguredModule(module: ModuleStatus): boolean {
  return module.isCore && (Boolean(module.hostConfigurationKey) || module.category === 'Persistence' || module.category === 'Cache');
}

const HOST_CONFIGURED_TEXT = "Configured by the host. It stores this host's state (users, module settings, secrets and more), so it cannot be turned off here; remove it from the host configuration to run without it.";

const REQUIRED_MODULE_TEXT = 'Required by the framework — cannot be disabled.';

function formatRelativeUpdatedAt(value: string | null, locale: string): string {
  if (!value) return 'Never changed';
  const timestamp = Date.parse(value);
  if (!Number.isFinite(timestamp)) return 'Never changed';

  const differenceSeconds = Math.round((timestamp - Date.now()) / 1000);
  const absoluteSeconds = Math.abs(differenceSeconds);
  const relative = new Intl.RelativeTimeFormat(locale, { numeric: 'auto', style: 'short' });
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
  const { formatDate, locale } = useFormatters();
  const [ownCategory, setOwnCategory] = useState('');
  const categoryFilter = category ?? ownCategory;
  const [togglingModule, setTogglingModule] = useState<string | null>(null);
  const [configuringModule, setConfiguringModule] = useState<ModuleStatus | null>(null);
  const [moduleParameters, setModuleParameters] = useState<ModuleParameterDefinition[]>([]);
  const [paramDraftValues, setParamDraftValues] = useState<Record<string, string>>({});
  const [savingParams, setSavingParams] = useState(false);
  const [loadingParams, setLoadingParams] = useState(false);
  const [modelOptions, setModelOptions] = useState<ModelOptionsState | undefined>(undefined);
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
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to set the active vector store.');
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
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to update the module.');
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
      if (data.parameters.some((parameter) => parameter.optionsSource === 'model-catalog')) {
        setModelOptions({ status: 'loading' });
        // The form is usable before the list arrives, and stays usable (free text) when the list cannot be read.
        requestJson(`/api/admin/modules/${encodeURIComponent(module.name)}/model-options`)
          .then((options: ModuleModelOptionsResponse) => setModelOptions(
            options.available && options.models.length > 0
              ? { status: 'ready', models: options.models }
              : { status: 'unavailable' }))
          .catch(() => setModelOptions({ status: 'unavailable' }));
      } else {
        setModelOptions(undefined);
      }
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to load module parameters.');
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
      const changed = moduleParameters.filter((parameter) => !parameter.isHostPinned && (paramDraftValues[parameter.name] ?? '') !== (parameter.value ?? ''));
      await Promise.all(changed.map((parameter) => requestJson(
        `/api/admin/modules/${encodeURIComponent(configuringModule.name)}/parameters/${encodeURIComponent(parameter.name)}`,
        {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ value: paramDraftValues[parameter.name] ?? '' }),
        }
      )));
      // The saved values change what the list reports ("Needs configuration", the enabled switch, the Updated column):
      // read the list again instead of waiting for a page reload. A failure here must not hide that the save worked.
      try {
        const refreshed = await requestJson('/api/admin/modules') as ModuleStatus[];
        onModulesChange(refreshed);
      } catch {
        onModulesChange(modules.map((candidate) => candidate.name === configuringModule.name
          ? { ...candidate, missingRequiredParameters: candidate.missingRequiredParameters?.filter((name) => !changed.some((parameter) => parameter.name === name && (paramDraftValues[name] ?? '') !== '')) }
          : candidate));
      }
      setConfiguringModule(null);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save parameters.');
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
    }
  };

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="System status" onRetry={loadFailure.retry} />;
  }

  const categoriesPresent = Array.from(new Set(modules.map((module) => module.category)));
  const visibleModules = categoryFilter ? modules.filter((module) => module.category === categoryFilter) : modules;

  const persistenceInfo = persistence ? describePersistence(persistence) : null;
  const requiresText = (module: ModuleStatus, requirementUnmet: boolean) =>
    `Requires: ${MODULE_CATEGORY_LABELS[module.requiredCategory!] ?? module.requiredCategory}${requirementUnmet ? ' (not enabled yet)' : ''}`;

  return (
    <Flex vertical gap="large">
      <Card title={<Space><lariIcons.api /> Modules</Space>}>
        <Typography.Paragraph>
          Extension packages wired into this deployment. Enabling one only makes it available to this tenant; it does not change what is installed on the host.
        </Typography.Paragraph>
        <Flex align="center" gap="small" wrap>
          <Typography.Text>Category:</Typography.Text>
          <Select
            value={categoryFilter || ''}
            aria-label="Module category filter"
            options={[
              { value: '', label: 'All categories' },
              ...categoriesPresent.map((value) => ({ value, label: MODULE_CATEGORY_LABELS[value] ?? value })),
            ]}
            onChange={(value) => {
              setOwnCategory(value);
              onCategoryChange?.(value);
            }}
          />
        </Flex>
        {persistenceInfo && (
          <LariAlert tone={persistenceInfo.tone} heading={`Persistence: ${persistenceInfo.title}`}>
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
        {activeVectorStore && enabledVectorStorageModules.length > 1 && (
          <Flex align="center" gap="small" wrap>
            <Typography.Text>Active vector store:</Typography.Text>
            <Select
              value={activeVectorStore.active ?? undefined}
              disabled={savingActiveVectorStore}
              placeholder="Select a module"
              aria-label="Active vector store:"
              options={enabledVectorStorageModules.map((module) => ({ value: module.name, label: module.displayName }))}
              onChange={selectActiveVectorStore}
            />
            {savingActiveVectorStore && <LariLoader variant="inline" hiddenLabel="Saving" delayMs={0} />}
          </Flex>
        )}
        <Table<ModuleStatus>
          rowKey="name"
          className="lari-module-table"
          dataSource={visibleModules}
          size="small"
          tableLayout="fixed"
          pagination={{ pageSize: 25, hideOnSinglePage: true, showSizeChanger: false }}
          locale={{ emptyText: 'No optional integrations are wired into this host.' }}
          columns={[
            {
              title: 'Module',
              key: 'module',
              width: '25%',
              render: (_value, module) => {
                const requirementUnmet = Boolean(module.requiredCategory && !module.isEnabled && !enabledModuleCategories.has(module.requiredCategory));
                // The note line (what it needs, or why it cannot be turned off) is one line, so every row has the same shape.
                const note = module.requiredCategory
                  ? requiresText(module, requirementUnmet)
                  : module.isCore ? (isHostConfiguredModule(module) ? HOST_CONFIGURED_TEXT : REQUIRED_MODULE_TEXT) : null;
                return <div className="lari-module-cell">
                  <Typography.Text strong ellipsis={{ tooltip: module.displayName }}>{module.displayName}</Typography.Text>
                  {module.description && <Typography.Text type="secondary"><LariClampedText text={module.description} lines={2} maxWidth={420} /></Typography.Text>}
                  {note && <Typography.Text type="secondary" ellipsis={{ tooltip: note }}>{note}</Typography.Text>}
                </div>;
              },
            },
            {
              title: 'Category',
              key: 'category',
              width: '16%',
              render: (_value, module) => <LariStatusTag status={MODULE_CATEGORY_LABELS[module.category] ?? module.category} tone="neutral" />,
            },
            {
              title: 'Updated',
              key: 'updatedAt',
              width: '12%',
              ellipsis: true,
              render: (_value, module) => {
                const updatedAt = module.updatedAt ? formatDate(module.updatedAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'short' }) : '';
                const auditDetails = [updatedAt, readableActor(module.updatedBy)].filter(Boolean).join(' by ');
                return <Typography.Text type="secondary" title={auditDetails || 'Never changed'} ellipsis>{formatRelativeUpdatedAt(module.updatedAt, locale)}</Typography.Text>;
              },
            },
            {
              title: 'Enabled',
              key: 'enabled',
              width: '29%',
              render: (_value, module) => {
                const requirementUnmet = Boolean(module.requiredCategory && !module.isEnabled && !enabledModuleCategories.has(module.requiredCategory));
                if (module.isCore) {
                  return isHostConfiguredModule(module)
                    ? <LariStatusTag status="Host-configured" labels={{ "Host-configured": "Host-configured" }} tone="success" />
                    : <LariStatusTag status="Required" tone="neutral" />;
                }
                const missing = module.missingRequiredParameters ?? [];
                return <Flex vertical gap={2} className="lari-u-min-width-0">
                  <Space title={requirementUnmet ? `Enable a ${MODULE_CATEGORY_LABELS[module.requiredCategory!]} module first.` : undefined}>
                    <Switch
                      aria-label={`Enable ${module.displayName} for this tenant`}
                      checked={module.isEnabled}
                      size="small"
                      disabled={togglingModule === module.name || requirementUnmet}
                      onChange={() => toggleModule(module)}
                    />
                    {module.isEnabled ? 'Enabled' : 'Disabled'}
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
              title: 'Actions',
              key: 'actions',
              width: '18%',
              render: (_value, module) => <Button size="small" icon={<SettingOutlined />} onClick={() => startConfigure(module)}>Configure</Button>,
            },
          ]}
        />
      </Card>

      <Modal
        open={Boolean(configuringModule)}
        destroyOnHidden
        title={configuringModule ? `Configure ${configuringModule.displayName}` : 'Configure module'}
        onCancel={closeConfigure}
        width={840}
        okText="Save module settings"
        okButtonProps={{ loading: savingParams, disabled: loadingParams || hasInvalidParameter }}
        cancelButtonProps={{ disabled: savingParams }}
        onOk={saveParameters}
        footer={allParametersLocked ? <Button onClick={closeConfigure}>Close</Button> : undefined}
      >
        {loadingParams ? <LariLoader variant="page" label="Loading parameters..." /> : moduleParameters.length === 0 ? <Typography.Paragraph>This module has no configurable parameters.</Typography.Paragraph> : (
          <ModuleConfigureForm
            module={configuringModule}
            parameters={moduleParameters}
            values={paramDraftValues}
            onValueChange={(name, value) => setParamDraftValues((previous) => ({ ...previous, [name]: value }))}
            disabled={savingParams}
            modelOptions={modelOptions}
          />
        )}
      </Modal>
    </Flex>
  );
}
