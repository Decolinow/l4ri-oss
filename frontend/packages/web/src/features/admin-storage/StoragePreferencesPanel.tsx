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
  LariLoader,
} from '../../design-system/components';
import { ModuleStatus } from '../../types';
import { useLariConfirm } from '../../design-system/hooks/useLariConfirm';
import { LariAdminCard, LariUserLabel } from '../../design-system/components';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { AutoComplete, Button, Space, Typography } from 'antd';
import { CloudOutlined as StorageIcon, LoadingOutlined as Loader2, PlusOutlined as Plus, DeleteOutlined as Trash2 } from '@ant-design/icons';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';
import { msg, t } from '../../i18n';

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
  verified: msg('Verified'),
  marker: msg('Marker found'),
  fresh: msg('Not initialised yet'),
  mismatch: msg('Does not match the store'),
  unavailable: msg('Could not be read'),
};

/** One line that says where the objects of a provider go. */
function describeLayout(layout: StorageProviderLayout): string {
  const path = layout.basePath;
  if (layout.tenantPrefix === null) {
    return path ? t('Base path {path}, organization folder unknown', { path }) : t('No base path, organization folder unknown');
  }
  if (layout.tenantPrefix) {
    return path ? t('Base path {path}, one folder per organization', { path }) : t('No base path, one folder per organization');
  }
  return path ? t('Base path {path}, no organization folder', { path }) : t('No base path, no organization folder');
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
  const { formatDate } = useAdminFormatters();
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
        onNotice(t("Storage preference for '{usage}' saved.", { usage }));
      } else {
        const response = await apiFetch(`/api/admin/storage/preferences/${encodeURIComponent(usage)}`, { method: 'DELETE' });
        if (!response.ok && response.status !== 404) {
          throw new Error(t('Failed to delete (status {status}).', { status: response.status }));
        }
        onNotice(t("Storage preference for '{usage}' removed.", { usage }));
      }
      load();
      loadUsages();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the storage preference.'));
    }
  };

  const selectedUsage = usages.find((candidate) => candidate.usage === newUsage.trim());

  const addPreference = async () => {
    const usage = newUsage.trim();
    if (!usage || !newProvider) {
      onError(t('Usage and provider are both required.'));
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
      onNotice(t("Storage preference for '{usage}' saved.", { usage }));
      load();
      loadUsages();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the storage preference.'));
    } finally {
      setIsSaving(false);
    }
  };

  const deletePreference = async (usage: string) => {
    if (!(await confirm(t("Delete the storage preference for '{usage}'?", { usage })))) {
      return;
    }
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/storage/preferences/${encodeURIComponent(usage)}`, {
        method: 'DELETE',
      });
      if (!response.ok && response.status !== 404) {
        throw new Error(t('Failed to delete (status {status}).', { status: response.status }));
      }
      onNotice(t("Storage preference for '{usage}' removed.", { usage }));
      load();
      loadUsages();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete the storage preference.'));
    }
  };

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LariLoader variant="page" delayMs={0} label={t('Loading storage preferences...')} />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Storage')} onRetry={loadFailure.retry} />;
  }

  const [overrideBefore, overrideAfter] = t('Override which wired Storage provider a usage (e.g. {example}) resolves to for this organization, instead of the server-configured binding/default. A provider must still be enabled for the organization to actually resolve — this only picks which one wins when more than one is available.').split('{example}');

  return (
    <div className="admin-stack storage-panel">
      <LariAdminCard
        title={<Space><StorageIcon aria-hidden className="lari-u-font-size-18px" />{` ${t('Per-organization storage preferences')}`}</Space>}
        description={(
          <>
            {overrideBefore}<code>social-media</code>{overrideAfter}
          </>
        )}
      >
        <Typography.Paragraph type="secondary">
          {t('Provider settings such as bucket, credentials and root path are configured by the operator in the server. Here you choose which enabled provider serves each usage.')}
        </Typography.Paragraph>

        {usages.length > 0 && (
          <LariDataTable
            items={usages}
            getKey={(candidate) => candidate.usage}
            columns={[
              {
                header: t('Usage'),
                render: (candidate) => (
                  <div className="storage-panel__cell">
                    <strong>{t(candidate.displayName ?? candidate.usage)}</strong>
                    <span><code>{candidate.usage}</code>{candidate.deprecatedAlias ? ` ${t('(deprecated alias)')}` : ''}</span>
                  </div>
                ),
              },
              {
                header: t('What it stores'),
                render: (candidate) => (
                  <div className="storage-panel__cell">
                    <span>{t(candidate.description ?? '')}</span>
                    {candidate.writtenBy ? <LariTechnicalDetails><Typography.Text type="secondary">{t('Written by {name}', { name: candidate.writtenBy })}</Typography.Text></LariTechnicalDetails> : null}
                  </div>
                ),
              },
              {
                header: t('Provider'),
                render: (candidate) => {
                  if (!isConfigurable(candidate)) {
                    return (
                      <div className="storage-panel__cell">
                        <strong>{t('Local, not configurable')}</strong>
                        <Typography.Text type="secondary">{t(candidate.reason ?? '')}</Typography.Text>
                        {candidate.defaultBehavior ? <Typography.Text type="secondary">{t(candidate.defaultBehavior)}</Typography.Text> : null}
                      </div>
                    );
                  }
                  return (
                    <FormSelect
                      aria-label={t('Provider for {usage}', { usage: candidate.usage })}
                      value={preferenceByUsage.get(candidate.usage)?.providerName ?? ''}
                      onChange={(event) => void changeUsageProvider(candidate.usage, event.target.value)}
                    >
                      <option value="">{t('Server default ({provider})', { provider: candidate.provider })}</option>
                      {storageModules.map((module) => (
                        <option key={module.name} value={module.name}>{module.displayName}</option>
                      ))}
                    </FormSelect>
                  );
                },
              },
              {
                header: t('Layout'),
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
            <LariSectionTitle className="lari-u-margin-top-16px">{t('Provider layout')}</LariSectionTitle>
            <Typography.Paragraph type="secondary">
              {t('Read-only. The operator sets the base path and the organization folder in the server, once per store: the server refuses a change that would hide existing objects.')}
            </Typography.Paragraph>
            <LariTechnicalDetails>
              <code>Modules:storage:&#123;provider&#125;:BasePath</code> {t('and')} <code>Modules:storage:TenantPrefix</code>
            </LariTechnicalDetails>
            <LariDataTable
              items={layouts}
              getKey={(layout) => layout.provider}
              columns={[
                { header: t('Provider'), render: (layout) => <code>{layout.provider}</code> },
                { header: t('Base path'), render: (layout) => (layout.basePath ? <code>{layout.basePath}</code> : t('Provider root')) },
                {
                  header: t('Organization folder'),
                  render: (layout) => (
                    <div className="storage-panel__cell">
                      <span>{layout.tenantPrefix === null ? t('Unknown') : layout.tenantPrefix ? t('On') : t('Off')}</span>
                      <Typography.Text type="secondary">{t('Setting: {value}', { value: layout.tenantPrefixSetting })}</Typography.Text>
                    </div>
                  ),
                },
                {
                  header: t('Store check'),
                  render: (layout) => (
                    <div className="storage-panel__cell">
                      <span>{layoutStateLabels[layout.state] ? t(layoutStateLabels[layout.state]) : layout.state}</span>
                      {layout.message ? <Typography.Text type="danger">{layout.message}</Typography.Text> : null}
                    </div>
                  ),
                },
              ]}
            />
          </>
        )}

        <LariSectionTitle className="lari-u-margin-top-16px">{t('Stored preferences')}</LariSectionTitle>

        <LariDataTable
          items={preferences}
          getKey={(preference) => preference.usage}
          emptyState={<EmptyState>{t('No storage preferences set. Every usage falls back to the server binding/default.')}</EmptyState>}
          columns={[
            { header: t('Usage'), render: (preference) => <code>{preference.usage}</code> },
            { header: t('Provider'), render: (preference) => preference.providerName },
            {
              header: t('Last updated'),
              render: (preference) => (
                <>{formatDate(preference.updatedAt)}{preference.updatedBy ? <> {t('by')} <LariUserLabel userId={preference.updatedBy} users={users} /></> : null}</>
              ),
            },
            {
              header: t('Actions'),
              kind: 'actions',
              render: (preference) => (
                <LariRowActions
                  rowLabel={preference.usage}
                  actions={[{
                    key: 'remove',
                    label: t('Remove'),
                    icon: <Trash2 aria-hidden className="lari-u-font-size-14px" />,
                    danger: true,
                    onClick: () => void deletePreference(preference.usage),
                  }]}
                />
              ),
            },
          ]}
        />

        {/* The usage table above already sets the provider of every registered usage; only a host without that list needs the form. */}
        {usages.length === 0 && (
        <FormSection
          className="storage-panel__set"
          title={t('Set a preference')}
          description={t('Choose the provider that serves a usage in this organization. An existing preference for the same usage is replaced.')}
        >
          <FormGrid columns={2}>
            <FormField
              label={t('Usage')}
              required
              hint={selectedUsage
                ? `${selectedUsage.description} ${t('The server resolves it to {provider} unless a preference is set.', { provider: selectedUsage.provider })}`
                : usages.length > 0
                  ? t('Choose a usage the server registers, or type another name.')
                  : t('The name of the feature that stores files, for example social-media.')}
            >
              <AutoComplete
                aria-label={t('Usage')}
                virtual={false}
                className="lari-u-width-100-percent"
                value={newUsage}
                onChange={(next) => setNewUsage(next ?? '')}
                placeholder="social-media"
                options={usages.filter(isConfigurable).map((candidate) => ({
                  value: candidate.usage,
                  label: candidate.hasPreference ? t('{usage} (preference set)', { usage: candidate.usage }) : candidate.usage,
                }))}
                filterOption={(input, option) => String(option?.value ?? '').toLowerCase().includes(input.trim().toLowerCase())}
              />
            </FormField>
            <FormField label={t('Provider')} required hint={t('Only providers enabled for this organization are listed.')}>
              <FormSelect
                aria-label={t('New storage provider')}
                value={newProvider}
                onChange={(event) => setNewProvider(event.target.value)}
              >
                <option value="">{t('— Select a provider —')}</option>
                {storageModules.map((module) => (
                  <option key={module.name} value={module.name}>{module.displayName}</option>
                ))}
              </FormSelect>
            </FormField>
          </FormGrid>

          <FormFooter blockedReason={describeMissingFields([!newUsage.trim() && t('Usage'), !newProvider && t('Provider')])}>
            <Button
              type="primary"
              icon={isSaving ? <Loader2 aria-hidden  className="spin lari-u-font-size-16px" /> : <Plus aria-hidden className="lari-u-font-size-16px" />}
              onClick={addPreference}
              disabled={isSaving || !newUsage.trim() || !newProvider}
            >
              {t('Save preference')}
            </Button>
          </FormFooter>
        </FormSection>
        )}
      </LariAdminCard>
    </div>
  );
}





