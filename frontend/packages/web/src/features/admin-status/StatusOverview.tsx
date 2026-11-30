import React, { ReactNode, useCallback, useEffect, useState } from 'react';
import { Card, Flex, Statistic, Typography } from 'antd';
import { CloudServerOutlined, TeamOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { LariLoading } from '../../design-system/components/LariLoading';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { useFormatters } from '../../hooks/useFormatters';
import type {
  AdminAgent,
  AdminBudget,
  ApiTool,
  McpServer,
  RagCollection,
  SystemStatusReport,
  UserAccessProfile,
} from '../../types';
import { ApprovalsCard, BackupCard, LimitsCard, RetentionCard } from './ApprovalsAndLimitsCards';
import { HealthTable } from './HealthTable';
import { StatusCard, plural } from './StatusCard';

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
    // Every call is mandatory: a failure of any of them is the retry state, never a screen with a part missing.
    const [tools, servers, placeholders, report] = await Promise.all([
      requestJson('/api/admin/integrations/api-tools'),
      requestJson('/api/admin/integrations/mcp-servers'),
      requestJson('/api/admin/placeholders'),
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
}: {
  section: StatusSection;
  data: SystemStatusData;
  agents: AdminAgent[];
  budgets: AdminBudget[];
  ragCollections: RagCollection[];
  users: UserAccessProfile[];
  onOpenModules: (category?: string) => void;
  /** Opens the Storage and health tab (the `storage` link of an attention item). */
  onOpenStorage: () => void;
}) {
  const { formatDate } = useFormatters();
  const { status, apiTools, mcpServers, placeholderCount, failure: loadFailure } = data;

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="System status" onRetry={loadFailure.retry} />;
  }

  if (!status) {
    return <LariLoading label="Loading system status..." />;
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
        title="Persistence"
        icon={<lariIcons.knowledge />}
        tone={host.persistence.isDurable ? 'success' : 'warning'}
        state={host.persistence.isDurable ? 'Durable' : 'Not durable'}
        value={host.persistence.displayName}
        lines={host.persistence.isDurable ? ['Data survives a restart.'] : ['In memory: configuration, users and history are lost on restart.']}
      />
    ) : (
      <StatusCard
        key="persistence"
        id="persistence"
        title="Persistence"
        icon={<lariIcons.knowledge />}
        tone="neutral"
        state="Restricted"
        value="Not shown"
        lines={['Host details need the platform permission.']}
      />
    ),
    <StatusCard
      key="stores"
      id="stores"
      title="Vector and graph store"
      icon={<lariIcons.graph />}
      tone={status.vectorStore.available.length > 0 || status.graphStore.available.length > 0 ? 'info' : 'neutral'}
      state={status.vectorStore.active || status.graphStore.active ? 'Active' : 'None active'}
      value={status.vectorStore.active ?? 'No vector store'}
      lines={[
        `Graph store: ${status.graphStore.active ?? 'none enabled'}`,
        ...(host ? [`Entity extraction: ${host.entityExtractionEnabled ? 'on' : 'off'}`] : []),
        ...(host?.entityExtractionEnabled && extraction
          ? [`Batch of ${extraction.batchSize} chunks, up to ${extraction.maxEntitiesPerChunk} entities per chunk, at least ${extraction.minMentions} mentions`]
          : []),
      ]}
    />,
    <StatusCard
      key="providers"
      id="providers"
      title="Model providers"
      icon={<CloudServerOutlined />}
      tone={providers.enabled === 0 ? 'error' : providers.enabledWithoutConfiguration > 0 ? 'warning' : 'success'}
      state={providers.enabled === 0 ? 'None enabled' : providers.enabledWithoutConfiguration > 0 ? 'Needs configuration' : 'Ready'}
      value={`${providers.configured} configured`}
      lines={[
        `${providers.enabled} enabled of ${providers.registered} registered`,
        providers.defaultAgentProvider
          ? `Default agent: ${providers.defaultAgentProviderName ?? providers.defaultAgentProvider}${providers.defaultAgentModel ? ` (${providers.defaultAgentModel})` : ''}`
          : 'Default agent: no usable provider',
      ]}
    />,
  ];
  if (host) {
    const telemetry = host.telemetry;
    const destinations = [
      telemetry.otlpHost ? `OTLP: ${telemetry.otlpHost}` : null,
      telemetry.scrapeEnabled ? 'Metrics scrape on' : null,
      telemetry.lokiHost ? `Loki: ${telemetry.lokiHost}` : null,
    ].filter((line): line is string => Boolean(line));
    serviceCards.push(
      <StatusCard
        key="observability"
        id="observability"
        title="Observability"
        icon={<lariIcons.analytics />}
        tone={telemetry.enabled ? 'success' : 'neutral'}
        state={telemetry.enabled ? 'On' : 'Off'}
        value={telemetry.enabled ? 'Telemetry on' : 'Telemetry off'}
        lines={destinations}
      />,
      <StatusCard
        key="storage"
        id="storage"
        title="Storage provider"
        icon={<lariIcons.knowledge />}
        tone="info"
        state="In use"
        value={host.storageProvider}
      />,
      <StatusCard
        key="mcp"
        id="mcp"
        title="Remote MCP"
        icon={<lariIcons.api />}
        tone={host.mcp.allowedHostCount > 0 ? 'success' : 'neutral'}
        state={host.mcp.allowedHostCount > 0 ? 'Allowed' : 'Refused'}
        value={plural(host.mcp.allowedHostCount, 'allowed host')}
        lines={host.mcp.allowedHosts.slice(0, 3)}
      />,
      ...(host.accessCache ? [(
        <StatusCard
          key="access-cache"
          id="access-cache"
          title="Access cache"
          icon={<lariIcons.authentication />}
          tone={/open|degraded|down/i.test(host.accessCache.circuit) ? 'warning' : 'info'}
          state={host.accessCache.circuit}
          value={`Mode: ${host.accessCache.mode}`}
          lines={[`Feed: ${host.accessCache.feed}`, `${plural(host.accessCache.l1Entries, 'cached entry', 'cached entries')}`, ...(host.accessCache.strict ? ['Strict: a stale answer is refused.'] : []), ...(host.accessCache.note ? [host.accessCache.note] : [])]}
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
        title="Budgets"
        icon={<lariIcons.money />}
        tone={status.budgets.breached > 0 ? 'error' : 'success'}
        state={status.budgets.breached > 0 ? 'Breached' : 'Within limits'}
        value={`${status.budgets.active} active`}
        lines={[`${status.budgets.breached} breached`]}
      />,
    );
  }
  if (status.approvals) {
    operationCards.push(<ApprovalsCard key="approvals" approvals={status.approvals} />);
  }
  if (host) {
    if (host.backup) operationCards.push(<BackupCard key="backup" backup={host.backup} thresholds={host.thresholds} />);
    if (host.retention && host.retention.length > 0) operationCards.push(<RetentionCard key="retention" rows={host.retention} />);
    if (host.limits) operationCards.push(<LimitsCard key="limits" limits={host.limits} />);
    operationCards.push(
      <StatusCard
        key="build"
        id="build"
        title="Build"
        icon={<lariIcons.tool />}
        tone="neutral"
        state="Running"
        value={host.build.version}
        lines={host.build.startedAt ? [`Started ${formatDate(host.build.startedAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'short' })}`] : []}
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
    onOpenModules(category);
  };

  const hostWithheldNote = status.hostWithheld && (
    <div>
      <Typography.Text type="secondary">
        Persistence, dependency health, retention, limits, backup, telemetry, storage, remote MCP and build details are shown only to administrators with the platform permission.
      </Typography.Text>
      <LariTechnicalDetails>Permission: <code>lari.platform.view</code></LariTechnicalDetails>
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
      <section aria-label="Needs attention">
        {status.attention.length === 0 ? (
          <LariAlert tone="success" heading="Nothing needs attention">
            Providers, persistence and budgets are in the expected state.
          </LariAlert>
        ) : (
          <Flex vertical gap="small">
            <Typography.Title level={5} className="lari-u-margin-0">Needs attention</Typography.Title>
            {status.attention.map((item) => (
              <LariAlert
                key={`${item.code}-${item.title}`}
                tone={item.severity === 'critical' ? 'error' : 'warning'}
                heading={item.title}
                action={item.link === 'storage'
                  ? { label: 'Open Storage and health', onClick: () => openLink(item.link) }
                  : item.link?.startsWith('modules')
                    ? { label: 'Open Modules', onClick: () => openLink(item.link) }
                    : undefined}
              >
                {item.detail}
              </LariAlert>
            ))}
          </Flex>
        )}
      </section>

      {status.unavailable.length > 0 && (
        <LariAlert tone="info" heading="Some parts could not be collected">
          The rest of the screen is complete; the parts below are missing from this report.
          <LariTechnicalDetails>
            <ul className="lari-status-unavailable">
              {status.unavailable.map((item) => <li key={item.key}><code>{item.key}</code>: {item.reason}</li>)}
            </ul>
          </LariTechnicalDetails>
        </LariAlert>
      )}

      <div className="usage-metrics lari-status-counts">
        <Card size="small" className="usage-metrics__tile"><Statistic title="Agents enabled" value={`${enabledAgents}/${agents.length}`} prefix={<lariIcons.agent />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title="Integrations connected" value={`${connectedIntegrations}/${totalIntegrations}`} prefix={<lariIcons.api />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title="Users active" value={`${activeUsers}/${users.length}`} prefix={<TeamOutlined />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title="Budgets active" value={`${activeBudgets}/${budgets.length}`} prefix={<lariIcons.money />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title="RAG collections enabled" value={`${enabledCollections}/${ragCollections.length}`} prefix={<lariIcons.knowledge />} /></Card>
        <Card size="small" className="usage-metrics__tile"><Statistic title="Placeholders registered" value={placeholderCount} prefix={<lariIcons.labels />} /></Card>
      </div>

      {host?.health && <HealthTable health={host.health} thresholds={host.thresholds} />}
      {hostWithheldNote}
    </Flex>
  );
}
