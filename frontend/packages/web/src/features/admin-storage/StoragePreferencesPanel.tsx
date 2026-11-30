import React, { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useAuth } from '../../app/AuthContext';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariRowActions } from '../../design-system/components/LariRowActions';
import {
  LariEmptyState as EmptyState,
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  describeMissingFields,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
  LariFormSelect as FormSelect,
  LariTechnicalDetails,
  LariLoading as LoadingState,
} from '../../design-system/components';
import { ModuleStatus } from '../../types';
import { useLariConfirm } from '../../design-system/hooks/useLariConfirm';
import { LariAdminCard, LariUserLabel } from '../../design-system/components';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { AutoComplete, Button, Space, Typography } from 'antd';
import { CloudOutlined as StorageIcon, LoadingOutlined as Loader2, PlusOutlined as Plus, DeleteOutlined as Trash2 } from '@ant-design/icons';
import { useFormatters } from '../../hooks/useFormatters';

interface StoragePreference {
  tenantId: string;
  usage: string;
  providerName: string;
  updatedAt: string;
  updatedBy: string;
}

/** One usage the host knows (`GET /api/admin/storage/preferences/usages`). */
interface StorageUsageOption {
  usage: string;
  description: string;
  source: 'known' | 'binding' | 'preference';
  /** The provider the host resolves without a tenant override. */
  provider: string;
  hasPreference: boolean;
  deprecatedAlias: boolean;
  /** Short name for the screen. Absent on a host that predates the usage registry. */
  displayName?: string;
  /** The component that writes and reads the usage. */
  writtenBy?: string;
  /** Where the usage goes when nothing is configured. */
  defaultBehavior?: string;
  /** False for a storage area that is bound to a local path by design. */
  configurable?: boolean;
  /** Why a usage that is not configurable stays local. */
  reason?: string | null;
  /** The layout of the provider the host resolves for the usage; absent on an older host. */
  layout?: StorageProviderLayout | null;
}

/** The layout of one provider (`GET /api/admin/storage/preferences/layout`), read-only: set by the operator in the host. */
export interface StorageProviderLayout {
  provider: string;
  /** Folder inside the provider that holds everything of this install; empty for the root. */
  basePath: string;
  /** The configured `Modules:storage:TenantPrefix`: auto, true or false. */
  tenantPrefixSetting: 'auto' | 'true' | 'false';
  /** Whether each tenant has its own folder; null when it cannot be told. */
  tenantPrefix: boolean | null;
  state: 'verified' | 'marker' | 'fresh' | 'mismatch' | 'unavailable';
  message: string | null;
}

/** The narrowest the Layout column of the usage table gets, in pixels; the table scrolls inside its container below the sum of its columns. */
export const LAYOUT_COLUMN_MIN_WIDTH = 300;

const layoutStateLabels: Record<StorageProviderLayout['state'], string> = {
  verified: 'Verified',
  marker: 'Marker found',
  fresh: 'Not initialised yet',
  mismatch: 'Does not match the store',
  unavailable: 'Could not be read',
};

/** One line that says where the objects of a provider go. */
function describeLayout(layout: StorageProviderLayout): string {
  const base = layout.basePath ? `Base path ${layout.basePath}` : 'No base path';
  const tenant = layout.tenantPrefix === null ? 'tenant folder unknown' : layout.tenantPrefix ? 'one folder per tenant' : 'no tenant folder';
  return `${base}, ${tenant}`;
}

export default function StoragePreferencesPanel({
  modules,
  onNotice,
  onError,
}: {
  modules: ModuleStatus[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const { formatDate } = useFormatters();
  const users = useTenantUserOptions();
  const [preferences, setPreferences] = useState<StoragePreference[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [newUsage, setNewUsage] = useState('');
  const [newProvider, setNewProvider] = useState('');
  // The usages the host registers. An older host has no such list: the field then stays free text.
  const [usages, setUsages] = useState<StorageUsageOption[]>([]);
  // Where each provider stores its objects (base path, tenant folder). Read-only; an older host has none.
  const [layouts, setLayouts] = useState<StorageProviderLayout[]>([]);

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { apiFetch } = useAuth();
  const { confirm } = useLariConfirm();

  const storageModules = modules.filter((m) => m.category === 'Storage');

  const load = () => {
    setIsLoading(true);
    requestJson('/api/admin/storage/preferences')
      .then((data) => setPreferences(data as StoragePreference[]))
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  };

  const loadUsages = () => {
    requestJson('/api/admin/storage/preferences/usages')
      .then((data) => setUsages(Array.isArray(data) ? (data as StorageUsageOption[]) : []))
      .catch(() => setUsages([]));
  };

  const loadLayouts = () => {
    requestJson('/api/admin/storage/preferences/layout')
      .then((data) => setLayouts(Array.isArray(data) ? (data as StorageProviderLayout[]) : []))
      .catch(() => setLayouts([]));
  };

  useEffect(() => {
    load();
    loadUsages();
    loadLayouts();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loadFailure.attempt]);

  const preferenceByUsage = new Map(preferences.map((preference) => [preference.usage, preference]));
  const isConfigurable = (candidate: StorageUsageOption) => candidate.configurable !== false;
  const layoutByProvider = new Map(layouts.map((layout) => [layout.provider, layout]));

  /** Sets the provider of one usage, or removes the preference when the host default is chosen. */
  const changeUsageProvider = async (usage: string, providerName: string) => {
    onError(null);
    try {
      if (providerName) {
        await requestJson(`/api/admin/storage/preferences/${encodeURIComponent(usage)}`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ providerName }),
        });
        onNotice(`Storage preference for '${usage}' saved.`);
      } else {
        const response = await apiFetch(`/api/admin/storage/preferences/${encodeURIComponent(usage)}`, { method: 'DELETE' });
        if (!response.ok && response.status !== 404) {
          throw new Error(`Failed to delete (status ${response.status}).`);
        }
        onNotice(`Storage preference for '${usage}' removed.`);
      }
      load();
      loadUsages();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save the storage preference.');
    }
  };

  const selectedUsage = usages.find((candidate) => candidate.usage === newUsage.trim());

  const addPreference = async () => {
    const usage = newUsage.trim();
    if (!usage || !newProvider) {
      onError('Usage and provider are both required.');
      return;
    }

    setIsSaving(true);
    onError(null);
    try {
      await requestJson(`/api/admin/storage/preferences/${encodeURIComponent(usage)}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ providerName: newProvider }),
      });
      setNewUsage('');
      setNewProvider('');
      onNotice(`Storage preference for '${usage}' saved.`);
      load();
      loadUsages();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save the storage preference.');
    } finally {
      setIsSaving(false);
    }
  };

  const deletePreference = async (usage: string) => {
    if (!(await confirm(`Delete the storage preference for '${usage}'?`))) {
      return;
    }
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/storage/preferences/${encodeURIComponent(usage)}`, {
        method: 'DELETE',
      });
      if (!response.ok && response.status !== 404) {
        throw new Error(`Failed to delete (status ${response.status}).`);
      }
      onNotice(`Storage preference for '${usage}' removed.`);
      load();
      loadUsages();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete the storage preference.');
    }
  };

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LoadingState className="admin-loading-inline" label="Loading storage preferences..." />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Storage" onRetry={loadFailure.retry} />;
  }

  return (
    <div className="admin-stack storage-panel">
      <LariAdminCard
        title={<Space><StorageIcon className="lari-u-font-size-18px" /> Per-tenant storage preferences</Space>}
        description={(
          <>
            Override which wired Storage provider a usage (e.g. <code>social-media</code>)
            resolves to for this tenant, instead of the host-configured binding/default.
            A provider must still be enabled for the tenant to actually resolve — this only
            picks which one wins when more than one is available.
          </>
        )}
      >
        <Typography.Paragraph type="secondary">
          Provider settings such as bucket, credentials and root path are configured by the operator in the host.
          Here you choose which enabled provider serves each usage.
        </Typography.Paragraph>

        {usages.length > 0 && (
          <LariDataTable
            items={usages}
            getKey={(candidate) => candidate.usage}
            columns={[
              {
                header: 'Usage',
                render: (candidate) => (
                  <div className="storage-panel__cell">
                    <strong>{candidate.displayName ?? candidate.usage}</strong>
                    <span><code>{candidate.usage}</code>{candidate.deprecatedAlias ? ' (deprecated alias)' : ''}</span>
                  </div>
                ),
              },
              {
                header: 'What it stores',
                render: (candidate) => (
                  <div className="storage-panel__cell">
                    <span>{candidate.description}</span>
                    {candidate.writtenBy ? <Typography.Text type="secondary">Written by {candidate.writtenBy}</Typography.Text> : null}
                  </div>
                ),
              },
              {
                header: 'Provider',
                render: (candidate) => {
                  if (!isConfigurable(candidate)) {
                    return (
                      <div className="storage-panel__cell">
                        <strong>Local, not configurable</strong>
                        <Typography.Text type="secondary">{candidate.reason}</Typography.Text>
                        {candidate.defaultBehavior ? <Typography.Text type="secondary">{candidate.defaultBehavior}</Typography.Text> : null}
                      </div>
                    );
                  }
                  return (
                    <FormSelect
                      aria-label={`Provider for ${candidate.usage}`}
                      value={preferenceByUsage.get(candidate.usage)?.providerName ?? ''}
                      onChange={(event) => void changeUsageProvider(candidate.usage, event.target.value)}
                    >
                      <option value="">{`Host default (${candidate.provider})`}</option>
                      {storageModules.map((module) => (
                        <option key={module.name} value={module.name}>{module.displayName}</option>
                      ))}
                    </FormSelect>
                  );
                },
              },
              {
                header: 'Layout',
                // The line ("Base path lari/prod, one folder per tenant") needs room: the column keeps a minimum width and the text wraps inside it.
                minWidth: LAYOUT_COLUMN_MIN_WIDTH,
                render: (candidate) => {
                  const providerName = preferenceByUsage.get(candidate.usage)?.providerName ?? candidate.provider;
                  const layout = isConfigurable(candidate) ? (layoutByProvider.get(providerName) ?? candidate.layout) : null;
                  return (
                    <div className="storage-panel__cell">
                      <Typography.Text type="secondary">{layout ? describeLayout(layout) : '—'}</Typography.Text>
                    </div>
                  );
                },
              },
            ]}
          />
        )}

        {layouts.length > 0 && (
          <>
            <Typography.Title level={5} className="lari-u-margin-top-16px">Provider layout</Typography.Title>
            <Typography.Paragraph type="secondary">
              Read-only. The operator sets the base path and the tenant folder in the host, once per store: the host
              refuses a change that would hide existing objects.
            </Typography.Paragraph>
            <LariTechnicalDetails>
              <code>Modules:storage:&#123;provider&#125;:BasePath</code> and <code>Modules:storage:TenantPrefix</code>
            </LariTechnicalDetails>
            <LariDataTable
              items={layouts}
              getKey={(layout) => layout.provider}
              columns={[
                { header: 'Provider', render: (layout) => <code>{layout.provider}</code> },
                { header: 'Base path', render: (layout) => (layout.basePath ? <code>{layout.basePath}</code> : 'Provider root') },
                {
                  header: 'Tenant folder',
                  render: (layout) => (
                    <div className="storage-panel__cell">
                      <span>{layout.tenantPrefix === null ? 'Unknown' : layout.tenantPrefix ? 'On' : 'Off'}</span>
                      <Typography.Text type="secondary">Setting: {layout.tenantPrefixSetting}</Typography.Text>
                    </div>
                  ),
                },
                {
                  header: 'Store check',
                  render: (layout) => (
                    <div className="storage-panel__cell">
                      <span>{layoutStateLabels[layout.state] ?? layout.state}</span>
                      {layout.message ? <Typography.Text type="danger">{layout.message}</Typography.Text> : null}
                    </div>
                  ),
                },
              ]}
            />
          </>
        )}

        <Typography.Title level={5} className="lari-u-margin-top-16px">Stored preferences</Typography.Title>

        <LariDataTable
          items={preferences}
          getKey={(preference) => preference.usage}
          emptyState={<EmptyState>No storage preferences set. Every usage falls back to the host binding/default.</EmptyState>}
          columns={[
            { header: 'Usage', render: (preference) => <code>{preference.usage}</code> },
            { header: 'Provider', render: (preference) => preference.providerName },
            {
              header: 'Last updated',
              render: (preference) => (
                <>{formatDate(preference.updatedAt)}{preference.updatedBy ? <> by <LariUserLabel userId={preference.updatedBy} users={users} /></> : null}</>
              ),
            },
            {
              header: 'Actions',
              kind: 'actions',
              render: (preference) => (
                <LariRowActions
                  rowLabel={preference.usage}
                  actions={[{
                    key: 'remove',
                    label: 'Remove',
                    icon: <Trash2 className="lari-u-font-size-14px" />,
                    danger: true,
                    onClick: () => void deletePreference(preference.usage),
                  }]}
                />
              ),
            },
          ]}
        />

        <FormSection
          className="storage-panel__set"
          title="Set a preference"
          description="Choose the provider that serves a usage in this tenant. An existing preference for the same usage is replaced."
        >
          <FormGrid columns={2}>
            <FormField
              label="Usage"
              required
              hint={selectedUsage
                ? `${selectedUsage.description} The host resolves it to ${selectedUsage.provider} unless a preference is set.`
                : usages.length > 0
                  ? 'Choose a usage the host registers, or type another name.'
                  : 'The name of the feature that stores files, for example social-media.'}
            >
              <AutoComplete
                aria-label="Usage"
                virtual={false}
                className="lari-u-width-100-percent"
                value={newUsage}
                onChange={(next) => setNewUsage(next ?? '')}
                placeholder="social-media"
                options={usages.filter(isConfigurable).map((candidate) => ({
                  value: candidate.usage,
                  label: candidate.hasPreference ? `${candidate.usage} (preference set)` : candidate.usage,
                }))}
                filterOption={(input, option) => String(option?.value ?? '').toLowerCase().includes(input.trim().toLowerCase())}
              />
            </FormField>
            <FormField label="Provider" required hint="Only providers enabled for this tenant are listed.">
              <FormSelect
                aria-label="New storage provider"
                value={newProvider}
                onChange={(event) => setNewProvider(event.target.value)}
              >
                <option value="">— Select a provider —</option>
                {storageModules.map((module) => (
                  <option key={module.name} value={module.name}>{module.displayName}</option>
                ))}
              </FormSelect>
            </FormField>
          </FormGrid>

          <FormFooter blockedReason={describeMissingFields([!newUsage.trim() && 'Usage', !newProvider && 'Provider'])}>
            <Button
              type="primary"
              icon={isSaving ? <Loader2  className="spin lari-u-font-size-16px" /> : <Plus className="lari-u-font-size-16px" />}
              onClick={addPreference}
              disabled={isSaving || !newUsage.trim() || !newProvider}
            >
              Save preference
            </Button>
          </FormFooter>
        </FormSection>
      </LariAdminCard>
    </div>
  );
}





