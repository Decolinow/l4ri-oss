import React, { useCallback, useEffect, useState } from 'react';
import { Button, Flex, Segmented, Typography } from 'antd';
import { ReloadOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { LariAlert } from '../../design-system/components/LariAlert';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import type { StorageSourceCard as StorageSourceCardData, StorageStatusReport, SystemStatusHealthItem, SystemStatusReport } from '../../types';
import { StorageSourceCard } from './StorageSourceCard';
import { t } from '../../i18n';

const STORAGE_PATH = '/api/admin/system/storage';

/** The health probe that belongs to a storage source (the names differ only for object storage). */
function healthName(sourceKey: string): string {
  return sourceKey === 'object-storage' ? 'storage' : sourceKey;
}

interface StorageService {
  key: string;
  name: string;
  tenant?: StorageSourceCardData;
  host?: StorageSourceCardData;
}

/** One entry per service: the tenant's and the install's cards of the same source are one service (Neo4j and MongoDB report both). */
function mergeServices(report: StorageStatusReport): StorageService[] {
  const services = new Map<string, StorageService>();
  for (const card of report.tenant.sources) services.set(card.key, { key: card.key, name: card.displayName, tenant: card });
  for (const card of report.host?.sources ?? []) {
    const existing = services.get(card.key);
    services.set(card.key, existing ? { ...existing, host: card } : { key: card.key, name: card.displayName, host: card });
  }
  return [...services.values()];
}

/**
 * The Storage and health tab: one card per service (the tenant's and the install-wide figures of a service in the same card, one service shown at a time) with the health row of the Status tab on top and what the service holds below, from
 * GET /api/admin/system/storage (cached on the server for ten minutes). It loads when the tab opens and when Refresh is pressed (accepted
 * once a minute) and never polls. The tenant block is for every administrator; the install-wide block needs the platform permission.
 */
export default function StorageHealthPanel() {
  const requestJson = useApiRequest();
  const { formatDate } = useAdminFormatters();
  const loadFailure = useLoadFailure();
  const [report, setReport] = useState<StorageStatusReport | null>(null);
  const [health, setHealth] = useState<SystemStatusHealthItem[]>([]);
  const [refreshing, setRefreshing] = useState(false);
  const [refreshError, setRefreshError] = useState<string | null>(null);
  const [now, setNow] = useState(() => Date.now());
  const [selectedService, setSelectedService] = useState<string | null>(null);

  const load = useCallback(async () => {
    // Both calls are mandatory: a failure of either is the retry state, never a view with a part missing.
    const [storage, status] = await Promise.all([requestJson(STORAGE_PATH), requestJson('/api/admin/system/status')]);
    setReport(storage as StorageStatusReport);
    setHealth(((status as SystemStatusReport).host?.health?.items) ?? []);
  }, [requestJson]);

  useEffect(() => {
    load().catch(loadFailure.fail);
  }, [load, loadFailure.attempt, loadFailure.fail]);

  // One timer, set to the moment Refresh is accepted again: the view never polls the server.
  useEffect(() => {
    if (!report) return undefined;
    const wait = Date.parse(report.refreshAllowedAt) - Date.now();
    if (wait <= 0) {
      setNow(Date.now());
      return undefined;
    }
    const timer = window.setTimeout(() => setNow(Date.now()), wait + 50);
    return () => window.clearTimeout(timer);
  }, [report]);

  const refresh = async () => {
    setRefreshing(true);
    setRefreshError(null);
    try {
      setReport(await requestJson(`${STORAGE_PATH}/refresh`, { method: 'POST' }) as StorageStatusReport);
    } catch (error) {
      setRefreshError(error instanceof Error && error.message ? error.message : t('The storage figures could not be refreshed.'));
    } finally {
      setRefreshing(false);
    }
  };

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Storage and health')} onRetry={loadFailure.retry} />;
  }

  if (!report) {
    return <LariLoader variant="page" delayMs={0} label={t('Loading storage and health...')} />;
  }

  const when = (iso: string) => formatDate(iso, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'medium' });
  const refreshAllowed = Date.parse(report.refreshAllowedAt) <= now;
  const healthOf = (key: string) => health.find((item) => item.name === healthName(key));
  const services = mergeServices(report);
  const activeService = services.some((service) => service.key === selectedService) ? selectedService : services[0]?.key;

  return (
    <Flex vertical gap="large" data-testid="storage-health">
      <Flex justify="space-between" align="center" gap="small" wrap>
        <Typography.Text type="secondary" data-testid="storage-as-of">
          {t('As of {date}. The figures are kept for {minutes} minutes.', { date: when(report.asOf), minutes: Math.round(report.cacheSeconds / 60) })}
        </Typography.Text>
        <Button
          icon={<ReloadOutlined aria-hidden />}
          onClick={() => void refresh()}
          loading={refreshing}
          disabled={!refreshAllowed}
          title={refreshAllowed ? undefined : t('Available again at {date}', { date: when(report.refreshAllowedAt) })}
        >
          {t('Refresh')}
        </Button>
      </Flex>
      {refreshError && <LariAlert tone="warning" onDismiss={() => setRefreshError(null)}>{refreshError}</LariAlert>}

      {services.length === 0 ? (
        <Typography.Text type="secondary">{t('No storage figures to show.')}</Typography.Text>
      ) : (
        <Flex vertical gap="middle">
          <Segmented
            block
            className="lari-storage-services"
            aria-label={t('Storage service')}
            value={activeService}
            onChange={(value) => setSelectedService(String(value))}
            options={services.map((service) => ({ value: service.key, label: service.name }))}
          />
          {services.map((service) => (
            // Every service stays in the page (hidden unless picked), so what is not shown is still there for the page's tools.
            <div key={service.key} hidden={service.key !== activeService}>
              <StorageSourceCard tenant={service.tenant} host={service.host} health={service.host ? healthOf(service.key) : undefined} />
            </div>
          ))}
        </Flex>
      )}

      {!report.host && (
        <div data-testid="storage-restricted">
          <Typography.Text type="secondary">
            {t('Database sizes, Redis memory, disk and object storage are install-wide figures: they are shown only to administrators with the platform permission.')}
          </Typography.Text>
          <LariTechnicalDetails>{t('Permission:')} <code>lari.platform.view</code></LariTechnicalDetails>
        </div>
      )}
    </Flex>
  );
}
