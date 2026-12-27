import React, { ReactNode, useCallback, useEffect, useState } from 'react';
import { Card, Flex, Statistic, Typography } from 'antd';
import { CloudServerOutlined, TeamOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { LariLoader } from '../../design-system/components/LariLoader';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { useAdminFormatters } from '../../hooks/useFormatters';
import type {
  AdminAgent,
  AdminBudget,
  ApiTool,
  McpServer,
  RagCollection,
  SystemStatusReport,
  UserAccessProfile,
} from '../../types';
import { ApprovalsCard, BackupCard, LimitsCard, RetentionCard, ScheduledTriggersCard } from './ApprovalsAndLimitsCards';
import { HealthTable } from './HealthTable';
import { StatusCard } from './StatusCard';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';
import { t, tn } from '../../i18n';
import { ModuleSpendNotices } from '../../app/frontend/ModuleSpendNotices';

/** What the report views (Status, Services, Operations) share: one load of GET /api/admin/system/status and the integration lists. */
export interface SystemStatusData {
  status: SystemStatusReport | null;
  apiTools: ApiTool[];
  mcpServers: McpServer[];
  placeholderCount: number;
  failure: ReturnType<typeof useLoadFailure>;
}

/**
 * Loads the report once, the first time one of the report views is open (`enabled`), and keeps it while the user moves between
 * the views, so the three views cost the calls the single Status screen cost before and the Storage and Modules views none.
 */
function emptyWhenRefused(error: unknown): [] {
  if ((error as { status?: number } | null)?.status === 403) return [];
  throw error;
}

export function useSystemStatusData(enabled: boolean): SystemStatusData {
  const requestJson = useApiRequest();
  const failure = useLoadFailure();
  const [requested, setRequested] = useState(enabled);
  const [status, setStatus] = useState<SystemStatusReport | null>(null);
  const [apiTools, setApiTools] = useState<ApiTool[]>([]);
  const [mcpServers, setMcpServers] = useState<McpServer[]>([]);
  const [placeholderCount, setPlaceholderCount] = useState(0);

  useEffect(() => {
    if (enabled) setRequested(true);
  }, [enabled]);

  const load = useCallback(async () => {
    // A failure of any call is the retry state, never a screen with a part missing. The one exception: a refused list of
    // another area counts as empty, so who may only view the status still gets it.
    const [tools, servers, placeholders, report] = await Promise.all([
      requestJson('/api/admin/integrations/api-tools').catch(emptyWhenRefused),
      requestJson('/api/admin/integrations/mcp-servers').catch(emptyWhenRefused),
      requestJson('/api/admin/placeholders').catch(emptyWhenRefused),
      requestJson('/api/admin/system/status'),
    ]);
    setApiTools(tools);
    setMcpServers(servers);
    setPlaceholderCount(placeholders.length);
    setStatus(report as SystemStatusReport);
  }, [requestJson]);

  useEffect(() => {
    if (!requested) return;
    load().catch(failure.fail);
  }, [requested, load, failure.attempt, failure.fail]);

  return { status, apiTools, mcpServers, placeholderCount, failure };
}

export type StatusSection = 'status' | 'services' | 'operations';

/** A version built with a source revision ends in the full commit hash: it is shown short and on its own line. */
function describeBuild(version: string): { version: string; commit?: string } {
  const match = /^(.+?)[+.]([0-9a-f]{40,64})$/i.exec(version);
  return match ? { version: match[1], commit: match[2].slice(0, 7) } : { version };
}

/** The second sentence of the unpriced calls item, which the server also writes in English. */
export function unpricedDetail(detail: string | null | undefined): string | null | undefined {
  const match = /^In the last (\d+) days they count as zero in costs and money budgets\.(?: Models: (.+)\.)?$/.exec(detail ?? '');
  if (!match) return detail;
  const [, days, models] = match;
  const sentence = t('In the last {days} days they count as zero in costs and money budgets.', { days });
  return models ? `${sentence} ${t('Models: {models}.', { models })}` : sentence;
}

/**
 * The three report views fed by one load. Status: "Needs attention", the counts of the install and the dependency health table.
 * Services: the cards of what the install runs on (persistence, stores, providers, telemetry, storage provider, remote MCP).
 * Operations: the cards of how it is kept running (budgets, approvals, backup, retention, limits, build).
 */
export default function StatusOverview({
  section,
  data,
  agents,
  budgets,
  ragCollections,
  users,
  onOpenModules,
  onOpenStorage,
  onOpenBudgets,
  onOpenPricing,
}: {
  section: StatusSection;
  data: SystemStatusData;
  agents: AdminAgent[];
  budgets: AdminBudget[];
  ragCollections: RagCollection[];
  users: UserAccessProfile[];
  onOpenModules?: (category?: string) => void;
  /** Opens the Storage and health tab (the `storage` link of an attention item). */
  onOpenStorage: () => void;
  /** Opens the Budgets screen (the "Create a budget" action of the no-spend-limit warning); without it the warning has no button. */
  onOpenBudgets?: () => void;
  /** Opens the Model prices screen ("See prices" of the calls with no known cost); without it the warning has no button. */
  onOpenPricing?: () => void;
}) {
  const { formatDate } = useAdminFormatters();
  const { status, apiTools, mcpServers, placeholderCount, failure: loadFailure } = data;

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('System status')} onRetry={loadFailure.retry} />;
  }

  if (!status) {
    return <LariLoader variant="page" delayMs={0} label={t('Loading system status...')} />;
  }

  const enabledAgents = agents.filter((agent) => agent.isEnabled).length;
  const activeUsers = users.filter((user) => user.isActive).length;
  const activeBudgets = budgets.filter((budget) => budget.isActive).length;
  const enabledCollections = ragCollections.filter((collection) => collection.isEnabled).length;
  const connectedIntegrations = apiTools.filter((tool) => tool.isEnabled).length
    + mcpServers.filter((server) => server.status === 'Ready').length;
  const totalIntegrations = apiTools.length + mcpServers.length;

  const host = status.host;
  const providers = status.providers;
  const extraction = host?.extraction;
  const serviceCards: ReactNode[] = [
    host ? (
      <StatusCard
        key="persistence"
        id="persistence"
        title={t('Persistence')}
        icon={<lariIcons.knowledge aria-hidden />}
        tone={host.persistence.isDurable ? 'success' : 'warning'}
        state={host.persistence.isDurable ? t('Durable') : t('Not durable')}
        value={host.persistence.displayName}
        lines={host.persistence.isDurable ? [t('Data survives a restart.')] : [t('In memory: configuration, users and history are lost on restart.')]}
      />
    ) : (
      <StatusCard
        key="persistence"
        id="persistence"
        title={t('Persistence')}
        icon={<lariIcons.knowledge aria-hidden />}
        tone="neutral"
        state={t('Restricted')}
        value={t('Not shown')}
        lines={[t('Server details need the platform permission.')]}
      />
    ),
    <StatusCard
      key="stores"
      id="stores"
      title={t('Vector and graph store')}
      icon={<lariIcons.graph aria-hidden />}
      tone={status.vectorStore.available.length > 0 || status.graphStore.available.length > 0 ? 'info' : 'neutral'}
      state={status.vectorStore.active || status.graphStore.active ? t('Active') : t('None active')}
      value={status.vectorStore.active ?? t('No vector store')}
      lines={[
        t('Graph store: {name}', { name: status.graphStore.active ?? t('none enabled') }),
        ...(host ? [host.entityExtractionEnabled ? t('Entity extraction: on') : t('Entity extraction: off')] : []),
        ...(host?.entityExtractionEnabled && extraction
          ? [t('Batch of {batch} chunks, up to {max} entities per chunk, at least {min} mentions', { batch: extraction.batchSize, max: extraction.maxEntitiesPerChunk, min: extraction.minMentions })]
          : []),
      ]}
    />,
    <StatusCard
      key="providers"
      id="providers"
      title={t('Model providers')}
      icon={<CloudServerOutlined aria-hidden />}
      tone={providers.enabled === 0 ? 'error' : providers.enabledWithoutConfiguration > 0 ? 'warning' : 'success'}
      state={providers.enabled === 0 ? t('None enabled') : providers.enabledWithoutConfiguration > 0 ? t('Needs configuration') : t('Ready')}
      value={tn(providers.configured, '{count} configured', '{count} configured', { count: providers.configured })}
      lines={[
        t('{enabled} enabled of {registered} registered', { enabled: providers.enabled, registered: providers.registered }),
        providers.defaultAgentProvider
          ? t('Default agent: {provider}', { provider: `${providers.defaultAgentProviderName ?? providers.defaultAgentProvider}${providers.defaultAgentModel ? ` (${providers.defaultAgentModel})` : ''}` })
          : t('Default agent: no usable provider'),
      ]}
    />,
  ];
  if (host) {
    const telemetry = host.telemetry;
    const destinations = [
      telemetry.otlpHost ? `OTLP: ${telemetry.otlpHost}` : null,
      telemetry.scrapeEnabled ? t('Metrics scrape on') : null,
      telemetry.lokiHost ? `Loki: ${telemetry.lokiHost}` : null,
    ].filter((line): line is string => Boolean(line));
    serviceCards.push(
      <StatusCard
        key="observability"
        id="observability"
        title={t('Observability')}
        icon={<lariIcons.analytics aria-hidden />}
        tone={telemetry.enabled ? 'success' : 'neutral'}
        state={telemetry.enabled ? t('On') : t('Off')}
        value={telemetry.enabled ? t('Telemetry on') : t('Telemetry off')}
        lines={destinations}
      />,
      <StatusCard
        key="storage"
        id="storage"
        title={t('Storage provider')}
        icon={<lariIcons.knowledge aria-hidden />}
        tone="info"
        state={t('In use')}
        value={host.storageProvider}
      />,
      <StatusCard
        key="mcp"
        id="mcp"
        title={t('Remote MCP')}
        icon={<lariIcons.api aria-hidden />}
        tone={host.mcp.allowedHostCount > 0 ? 'success' : 'neutral'}
        state={host.mcp.allowedHostCount > 0 ? t('Allowed') : t('Refused')}
        value={tn(host.mcp.allowedHostCount, '{count} allowed host', '{count} allowed servers', { count: host.mcp.allowedHostCount })}
        lines={host.mcp.allowedHosts.slice(0, 3)}
      />,
      ...(host.accessCache ? [(
        <StatusCard
          key="access-cache"
          id="access-cache"
          title={t('Access cache')}
          icon={<lariIcons.authentication aria-hidden />}
          tone={/open|degraded|down/i.test(host.accessCache.circuit) ? 'warning' : 'info'}
          state={host.accessCache.circuit}
          value={t('Mode: {mode}', { mode: host.accessCache.mode })}
          lines={[t('Feed: {feed}', { feed: host.accessCache.feed }), tn(host.accessCache.l1Entries, '{count} cached entry', '{count} cached entries', { count: host.accessCache.l1Entries }), ...(host.accessCache.strict ? [t('Strict: a stale answer is refused.')] : []), ...(host.accessCache.note ? [host.accessCache.note] : [])]}
        />
      )] : []),
    );
  }
  const operationCards: ReactNode[] = [];
  if (status.budgets) {
    operationCards.push(
      <StatusCard
        key="budgets"
        id="budgets"
        title={t('Budgets')}
        icon={<lariIcons.money aria-hidden />}
        tone={status.budgets.breached > 0 ? 'error' : 'success'}
        state={status.budgets.breached > 0 ? t('Breached') : t('Within limits')}
        value={tn(status.budgets.active, '{count} active', '{count} active', { count: status.budgets.active })}
        lines={[tn(status.budgets.breached, '{count} breached', '{count} breached', { count: status.budgets.breached })]}
      />,
    );
  }
  if (status.approvals) {
    operationCards.push(<ApprovalsCard key="approvals" approvals={status.approvals} />);
  }
  if (status.scheduledTriggers?.length) {
    operationCards.push(<ScheduledTriggersCard key="scheduled-jobs" triggers={status.scheduledTriggers} />);
  }
  if (host) {
    if (host.backup) operationCards.push(<BackupCard key="backup" backup={host.backup} thresholds={host.thresholds} />);
    if (host.retention && host.retention.length > 0) operationCards.push(<RetentionCard key="retention" rows={host.retention} />);
    if (host.limits) operationCards.push(<LimitsCard key="limits" limits={host.limits} />);
    const build = describeBuild(host.build.version);
    operationCards.push(
      <StatusCard
        key="build"
        id="build"
        title={t('Build')}
        icon={<lariIcons.tool aria-hidden />}
        tone="neutral"
        state={t('Running')}
        value={build.version}
        lines={[
          ...(build.commit ? [t('Commit {commit}', { commit: build.commit })] : []),
          ...(host.build.startedAt ? [t('Started {date}', { date: formatDate(host.build.startedAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'short' }) })] : []),
        ]}
      />,
    );
  }

  // `modules` and `modules?category=X` open the Modules tab, `storage` the Storage and health tab; any other value renders no button.
  const openLink = (link: string | null) => {
    if (link === 'storage') {
      onOpenStorage();
      return;
    }
    if (!link?.startsWith('modules')) return;
    const category = new URLSearchParams(link.split('?')[1] ?? '').get('category') ?? undefined;
    onOpenModules?.(category);
  };

  // The report counts the active budgets of the tenant. With none, nothing stops a run on cost, and "all is fine" would be false.
  const noSpendLimit = status.budgets ? status.budgets.active === 0 : false;

  const hostWithheldNote = status.hostWithheld && (
    <div>
      <Typography.Text type="secondary">
        {t('Persistence, dependency health, retention, limits, backup, telemetry, storage, remote MCP and build details are shown only to administrators with the platform permission.')}
      </Typography.Text>
      <LariTechnicalDetails>{t('Permission:')} <code>lari.platform.view</code></LariTechnicalDetails>
    </div>
  );

  if (section === 'services') {
    return (
      <Flex vertical gap="middle">
        <div className="usage-metrics lari-status-grid" data-testid="status-cards">{serviceCards}</div>
        {hostWithheldNote}
      </Flex>
    );
  }

  if (section === 'operations') {
    return (
      <Flex vertical gap="middle">
        <div className="usage-metrics lari-status-grid" data-testid="status-cards-operations">{operationCards}</div>
        {hostWithheldNote}
      </Flex>
    );
  }

  return (
    <Flex vertical gap="middle">
      <section aria-label={t('Needs attention')}>
        {noSpendLimit && (
          <LariAlert
            tone="warning"
            heading={t('No limit for agent runs.')}
            action={onOpenBudgets ? { label: t('Create a budget'), onClick: onOpenBudgets } : undefined}
          >
            {t('Chat and agent runs are not stopped by cost or tokens.')}
          </LariAlert>
        )}
        <ModuleSpendNotices />
        {status.attention.length === 0 ? (
          noSpendLimit ? null : (
            <LariAlert tone="success" heading={t('Everything is working')}>
              {t('Providers, persistence and budgets are in the expected state.')}
            </LariAlert>
          )
        ) : (
          <Flex vertical gap="small">
            <LariSectionTitle className="lari-u-margin-0">{t('Needs attention')}</LariSectionTitle>
            {status.attention.map((item) => (
              <LariAlert
                key={`${item.code}-${item.title}`}
                tone={item.severity === 'critical' ? 'error' : 'warning'}
                // The server writes English; this one sentence is shared with Usage and Prices, so it is translated here.
                heading={item.code === 'unpriced-model-calls' && Number.parseInt(item.title, 10) > 0
                  ? tn(Number.parseInt(item.title, 10), '{count} call has no known cost, so the real total is a little higher.', '{count} calls have no known cost, so the real total is a little higher.')
                  : item.title}
                action={item.link === 'pricing' && onOpenPricing
                  ? { label: t('See prices'), onClick: onOpenPricing }
                  : item.link === 'storage'
                  ? { label: t('Open Storage and health'), onClick: () => openLink(item.link) }
                  : item.link?.startsWith('modules')
                    ? { label: t('Open Modules'), onClick: () => openLink(item.link) }
                    : undefined}
              >
                {item.code === 'unpriced-model-calls' ? unpricedDetail(item.detail) : item.detail}
              </LariAlert>
            ))}
          </Flex>
        )}
      </section>

      {status.unavailable.length > 0 && (
        <LariAlert tone="info" heading={t('Some parts could not be collected')}>
          {t('The rest of the screen is complete; the parts below are missing from this report.')}
          <LariTechnicalDetails>
            <ul className="lari-status-unavailable">
              {status.unavailable.map((item) => <li key={item.key}><code>{item.key}</code>: {item.reason}</li>)}
            </ul>
          </LariTechnicalDetails>
        </LariAlert>
      )}

      <div className="usage-metrics lari-status-counts">
        <Card size="small" className="usage-metrics__tile"><Statistic title={t('Agents enabled')} value={`${enabledAgents}/${agents.length}`} prefix={<lariIcons.agent aria-hidden />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title={t('Custom tools on')} value={t('{on} of {total}', { on: connectedIntegrations, total: totalIntegrations })} prefix={<lariIcons.api aria-hidden />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title={t('Users active')} value={`${activeUsers}/${users.length}`} prefix={<TeamOutlined aria-hidden />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title={t('Budgets active')} value={`${activeBudgets}/${budgets.length}`} prefix={<lariIcons.money aria-hidden />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title={t('RAG collections enabled')} value={`${enabledCollections}/${ragCollections.length}`} prefix={<lariIcons.knowledge aria-hidden />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title={t('Placeholders registered')} value={placeholderCount} prefix={<lariIcons.labels aria-hidden />} /></Card>
      </div>

      {host?.health && <HealthTable health={host.health} thresholds={host.thresholds} />}
      {hostWithheldNote}
    </Flex>
  );
}
