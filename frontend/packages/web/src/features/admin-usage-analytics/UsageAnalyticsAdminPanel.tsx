import React, { useCallback, useEffect, useState } from 'react';
import dayjs from 'dayjs';
import type { Dayjs } from 'dayjs';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariAdminCard, LariFilterBar, LariLoading as LoadingState, LariMetricCard, LariTabs as Tabs } from '../../design-system/components';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { toDateInputValue } from '../../utils/formatting';
import { useFormatters } from '../../hooks/useFormatters';
import { SupportingUsage, UsageAnalyticsReport, UsageRollupStatus } from '../../types';
import { Space } from 'antd';
import { UsageAgentCell, describeUsageAgent } from './usageAgentLabel';
import { UsageExportCard } from './UsageExportCard';
import { UsageCostChart } from './UsageCostChart';
import { UsageEntityTable } from './UsageEntityTable';
import { UsageRankedBars } from './UsageRankedBars';
import type { RankedItem } from './usageBreakdown';
import { formatUsageCost } from './usageCost';
import { UsageMaintenanceDialog, type UsageMaintenanceMode } from './UsageMaintenanceDialog';
import { UsageRollupStatusLine } from './UsageRollupStatusLine';
import { LoadingOutlined as Loader2 } from '@ant-design/icons';

// One icon per concept (the registry): the bar chart is the analytics glyph only, so the token and money tiles use their own.
const AnalyticsIcon = lariIcons.analytics;
const TokensIcon = lariIcons.tokens;
const MoneyIcon = lariIcons.money;
const SessionsIcon = lariIcons.conversation;

type AnalyticsTab = 'usage' | 'costs';

const GENERATION_UNIT_LABELS: Record<string, string> = {
  per_image: 'images',
  per_input_image: 'input images',
  per_request: 'requests',
  per_second: 'seconds',
  per_minute: 'minutes',
  per_hour: 'hours',
  per_1k_characters: '× 1K characters',
};

/** What the quantity of a billed price unit counts; token units are shown in millions. */
const generationUnitLabel = (unit: string): string =>
  GENERATION_UNIT_LABELS[unit] ?? (unit.startsWith('per_1m_') ? '× 1M tokens' : unit);

/**
 * The billed quantity with its unit. Token units count millions of tokens: a quantity under 0.01 million is shown in tokens
 * (a few hundred tokens would otherwise round to 0), and any other quantity keeps up to six decimals.
 */
export function formatGenerationQuantity(units: number, unit: string, locale: string): string {
  if (unit.startsWith('per_1m_') && units > 0 && units < 0.01) {
    return `${new Intl.NumberFormat(locale, { maximumFractionDigits: 0 }).format(Math.round(units * 1_000_000))} tokens`;
  }

  return `${new Intl.NumberFormat(locale, { maximumFractionDigits: 6 }).format(units)} ${generationUnitLabel(unit)}`;
}

export default function UsageAnalyticsAdminPanel({
  onError,
}: {
  onError: (message: string | null) => void;
}) {
  const { formatDate, formatNumber, currency: tenantCurrency, locale } = useFormatters();
  // A cost has two decimals, or four significant digits when it is a fraction of a cent (never eight decimals).
  const formatMoney = (amount: number, code?: string | null) => formatUsageCost(amount, code ?? tenantCurrency, locale);
  const [report, setReport] = useState<UsageAnalyticsReport | null>(null);
  const [range, setRange] = useState<[Dayjs, Dayjs] | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [isRefreshing, setIsRefreshing] = useState(false);
  const [activeTab, setActiveTab] = useState<AnalyticsTab>('usage');
  const [rollupStatus, setRollupStatus] = useState<UsageRollupStatus | null>(null);
  const [dialog, setDialog] = useState<UsageMaintenanceMode | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  // The report names its agents (the current name, or the one a deleted agent had); users are named from the tenant's user list.
  const users = useTenantUserOptions();
  const userLabel = (id?: string | null) => {
    if (!id) return 'Unattributed (no user)';
    const user = users?.find((candidate) => candidate.userId === id);
    return user?.displayName || user?.userName || id;
  };

  // The status line is secondary: a failure of this route leaves it out and never replaces the report.
  const loadRollupStatus = useCallback(async () => {
    try {
      const status = await requestJson('/api/admin/analytics/usage/rollups') as UsageRollupStatus;
      setRollupStatus(typeof status?.enabled === 'boolean' ? status : null);
    } catch {
      setRollupStatus(null);
    }
  }, [requestJson]);

  const load = useCallback(async (since?: string, until?: string) => {
    const query = new URLSearchParams();
    if (since) query.set('since', `${since}T00:00:00Z`);
    if (until) query.set('until', `${until}T23:59:59Z`);
    const suffix = query.toString();
    const data = await requestJson(
      `/api/admin/analytics/usage${suffix ? `?${suffix}` : ''}`
    ) as UsageAnalyticsReport;
    setReport(data);
    setRange([dayjs(toDateInputValue(data.since)), dayjs(toDateInputValue(data.until))]);
    void loadRollupStatus();
  }, [requestJson, loadRollupStatus]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loadFailure.attempt]);

  const applyRange = async (value?: readonly (Dayjs | null | undefined)[] | null) => {
    const [start, end] = value ?? [null, null];
    if (start && end) setRange([start, end]);
    setIsRefreshing(true);
    onError(null);
    try {
      // Clearing the picker returns to the default window.
      if (start && end) await load(start.format('YYYY-MM-DD'), end.format('YYYY-MM-DD'));
      else await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to apply the date range.');
    } finally {
      setIsRefreshing(false);
    }
  };

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LoadingState className="admin-loading-inline" label="Loading usage analytics..." />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Analytics" onRetry={loadFailure.retry} />;
  }

  if (!report) {
    return null;
  }

  const supportingTokens = (supporting?: SupportingUsage) => {
    if (!supporting || supporting.calls === 0) return '—';
    return supporting.estimatedCalls > 0
      ? `${formatNumber(supporting.tokens)} (${formatNumber(supporting.estimatedCalls)} estimated)`
      : formatNumber(supporting.tokens);
  };
  const supportingCost = (supporting?: SupportingUsage) => {
    if (!supporting || supporting.calls === 0) return '—';
    const cost = formatMoney(supporting.cost, report.currency);
    return supporting.unpricedCalls > 0 ? `${cost} (+ ${formatNumber(supporting.unpricedCalls)} unpriced)` : cost;
  };

  const agentCostItems: RankedItem[] = report.byAgent.map((row) => ({ key: row.agentId || 'unknown', label: describeUsageAgent(row).text, value: row.totalCost }));
  const modelCostItems: RankedItem[] = report.byModel.map((row) => ({ key: `${row.provider}|${row.modelId}`, label: [row.provider, row.modelId].filter(Boolean).join(' / ') || 'Unknown model', value: row.totalCost }));

  return (
    <div className="admin-stack">
      <LariAdminCard
        title={<Space><span className="lari-u-font-size-18px"><AnalyticsIcon /></span> Aggregated usage and cost</Space>}
        description={(
          <>
            Token consumption and estimated cost of the tenant: every chat call plus embeddings and supporting model calls
            (entity extraction, query expansion, reranking, context summarization), on the day of the call and attributed to the
            user and agent that made it. Sessions are the sessions created in the range.
          </>
        )}
      >
        <Space align="center" wrap className="lari-u-margin-bottom-16px">
          <LariFilterBar
            density="compact"
            dateRange={{
              value: range,
              onChange: (value) => void applyRange(value),
              presets: true,
              ariaLabel: 'Date range',
            }}
          />
          {isRefreshing && <Loader2  className="spin lari-u-font-size-16px" aria-label="Refreshing" />}
        </Space>

        {rollupStatus && (
          <UsageRollupStatusLine
            status={rollupStatus}
            report={report}
            onReprice={() => setDialog('reprice')}
            onRecompute={() => setDialog('recompute')}
          />
        )}
        {notice && <LariAlert tone="success" onDismiss={() => setNotice(null)}>{notice}</LariAlert>}

        <div className="usage-metrics">
          <LariMetricCard
            className="usage-metrics__tile"
            title="Sessions"
            icon={<span className="lari-u-font-size-14px"><SessionsIcon /></span>}
            value={formatNumber(report.sessionCount)}
          />
          <LariMetricCard
            className="usage-metrics__tile"
            title="Total tokens"
            icon={<span className="lari-u-font-size-14px"><TokensIcon /></span>}
            value={formatNumber(report.totalTokens)}
          />
          <LariMetricCard
            className="usage-metrics__tile"
            title="Estimated cost"
            icon={<span className="lari-u-font-size-14px"><MoneyIcon /></span>}
            value={formatMoney(report.totalCost, report.currency)}
          />
        </div>

        {(report.supporting?.calls ?? 0) > 0 && (
          <p className="admin-card__meta" data-testid="supporting-summary">
            Included in the totals: {formatNumber(report.supporting!.tokens)} tokens and{' '}
            {formatMoney(report.supporting!.cost, report.currency)} from {formatNumber(report.supporting!.calls)} embedding and
            supporting calls
            {report.supporting!.estimatedCalls > 0 && <> ({formatNumber(report.supporting!.estimatedCalls)} with estimated tokens)</>}
            {report.supporting!.unpricedCalls > 0 && <>; {formatNumber(report.supporting!.unpricedCalls)} have no price, so the cost is a lower bound</>}.
          </p>
        )}
        <p className="admin-card__meta">
          Range: {formatDate(report.since, 'date')} to{' '}
          {formatDate(report.until, 'date')}. Every ledger row in the range is counted.
          {report.rolledDays !== undefined && report.rawDays !== undefined && (
            <span data-testid="usage-source"> {formatNumber(report.rolledDays)} days from daily rollups, {formatNumber(report.rawDays)} from the raw rows.</span>
          )}
        </p>
        {(report.unavailableCalls ?? 0) > 0 && (
          <p className="admin-card__meta" data-testid="unavailable-summary">
            {formatNumber(report.unavailableCalls!)} calls reported no usage; they are counted as unavailable, not as free, so the totals are a lower bound.
          </p>
        )}
        {report.ledgerTruncated && (
          <LariAlert tone="warning">
            The ledger scan stopped at its row limit, so figures from the usage ledger (embeddings, executions) cover only
            the oldest rows of this range. Narrow the date range for exact totals.
          </LariAlert>
        )}
      </LariAdminCard>

      <Tabs
        tabs={[
          { id: 'usage', label: 'Usage', icon: <span className="lari-u-font-size-16px"><TokensIcon /></span> },
          { id: 'costs', label: 'Costs', icon: <span className="lari-u-font-size-16px"><MoneyIcon /></span> },
        ]}
        activeId={activeTab}
        onChange={(id) => setActiveTab(id as AnalyticsTab)}
      />

      {activeTab === 'usage' && (
        <>
          <LariAdminCard title="By agent" description="Sessions, tokens and cost grouped by agent, with each agent's share of the total and the part caused by embeddings and supporting model calls (the supporting columns). Click a column header to sort.">
            <UsageEntityTable
              rows={report.byAgent}
              getKey={(row) => row.agentId || 'unknown'}
              getName={(row) => describeUsageAgent(row).text}
              renderName={(row) => <UsageAgentCell agent={row} />}
              entityHeader="Agent"
              label="Usage by agent"
              noun={{ one: 'agent', other: 'agents' }}
              totalCost={report.totalCost}
              totalTokens={report.totalTokens}
              currency={report.currency}
            />
          </LariAdminCard>

          <LariAdminCard title="By user" description="Sessions, tokens and cost grouped by user, with each user's share of the total and the part caused by embeddings and supporting model calls (the supporting columns).">
            <UsageEntityTable
              rows={report.byUser}
              getKey={(row) => row.userId || 'unknown'}
              getName={(row) => userLabel(row.userId)}
              renderName={(row) => userLabel(row.userId)}
              entityHeader="User"
              label="Usage by user"
              noun={{ one: 'user', other: 'users' }}
              totalCost={report.totalCost}
              totalTokens={report.totalTokens}
              currency={report.currency}
            />
          </LariAdminCard>
        </>
      )}

      {activeTab === 'usage' && (report.byExecution?.length ?? 0) > 0 && (
        <LariAdminCard
          title="Executions"
          description="Chat and agent calls by executor, provider, model and agent, including runs without a session and failed attempts. Calls that reported no usage are counted as unavailable and have no cost."
        >
          <LariDataTable
                narrowLayout="scroll"
            items={report.byExecution ?? []}
            getKey={(row) => [row.executor, row.provider ?? '', row.model ?? '', row.agentId ?? ''].join('|')}
            emptyState={<span className="empty-state">No data.</span>}
            columns={[
              { header: 'Executor', render: (row) => row.executor },
              { header: 'Provider', render: (row) => row.provider || '—' },
              { header: 'Model', render: (row) => row.model || '—' },
              { header: 'Agent', kind: 'text', render: (row) => <UsageAgentCell agent={row} /> },
              { header: 'Calls', kind: 'number', render: (row) => formatNumber(row.records) },
              { header: 'Tokens', kind: 'number', render: (row) => formatNumber(row.tokens) },
              { header: 'Cost', kind: 'money', render: (row) => formatMoney(row.cost, report.currency) },
              { header: 'Unpriced', kind: 'number', render: (row) => (row.unpricedRecords > 0 ? formatNumber(row.unpricedRecords) : '—') },
            ]}
          />
        </LariAdminCard>
      )}

      {activeTab === 'costs' && (
        <>
          <LariAdminCard
            title={<Space><span className="lari-u-font-size-18px"><MoneyIcon /></span> Cost over time</Space>}
            description="Estimated cost per day, or per week for ranges longer than 45 days. Hover the chart or use the arrow keys for the exact figures."
          >
            <UsageCostChart buckets={report.dailyBuckets} currency={report.currency} since={report.since} until={report.until} loading={isRefreshing} />
          </LariAdminCard>

          <div className="admin-columns">
            <LariAdminCard title="Top agents by cost" description="The six agents that cost the most; the rest is summed as Other.">
              <UsageRankedBars label="Cost by agent" items={agentCostItems} total={report.totalCost} currency={report.currency} />
            </LariAdminCard>
            <LariAdminCard title="Top models by cost" description="The six models that cost the most, chat and embedding models alike.">
              <UsageRankedBars label="Cost by model" items={modelCostItems} total={report.totalCost} currency={report.currency} />
            </LariAdminCard>
          </div>

          <div className="admin-stack">
            <LariAdminCard title="By model" description="Tokens and estimated cost grouped by provider and model, chat and embedding models alike.">
              <LariDataTable
                narrowLayout="scroll"
                items={report.byModel}
                getKey={(row) => row.provider + '|' + row.modelId}
                emptyState={<span className="empty-state">No data.</span>}
                columns={[
                  { header: 'Provider', render: (row) => row.provider || '—' },
                  { header: 'Model', render: (row) => row.modelId || '—' },
                  { header: 'Tokens', kind: 'number', render: (row) => formatNumber(row.totalTokens) },
                  { header: 'Cost', kind: 'money', render: (row) => formatMoney(row.totalCost, report.currency) },
                  { header: 'Embeddings and supporting tokens', kind: 'number', minWidth: 200, render: (row) => supportingTokens(row.supporting) },
                  { header: 'Embeddings and supporting cost', kind: 'money', minWidth: 200, render: (row) => supportingCost(row.supporting) },
                ]}
              />
            </LariAdminCard>

            <LariAdminCard title="Embeddings by purpose" description="Embedding and supporting-call tokens and estimated cost split by tracking purpose (embeddings, entity extraction, query expansion, reranking, summarization).">
              <LariDataTable
                narrowLayout="scroll"
                items={report.embeddingByPurpose}
                getKey={(row) => row.purpose}
                emptyState={<span className="empty-state">No data.</span>}
                columns={[
                  { header: 'Purpose', render: (row) => row.purpose },
                  { header: 'Tokens', kind: 'number', render: (row) => formatNumber(row.tokens) },
                  { header: 'Cost', kind: 'money', render: (row) => formatMoney(row.cost, report.currency) },
                ]}
              />
            </LariAdminCard>
          </div>

          {(report.byGeneration?.length ?? 0) > 0 && (
            <LariAdminCard
              title="Generation by model"
              description="Images, speech, video and avatars: the billed quantity and estimated cost per provider and model. Calls without a price are counted as unpriced and are not in the cost."
            >
              <LariDataTable
                narrowLayout="scroll"
                items={report.byGeneration ?? []}
                getKey={(row) => [row.kind, row.unit ?? 'unpriced', row.currency ?? '', row.provider, row.modelId ?? ''].join('|')}
                emptyState={<span className="empty-state">No data.</span>}
                columns={[
                  { header: 'Kind', render: (row) => row.kind },
                  { header: 'Provider', render: (row) => row.provider || '—' },
                  { header: 'Model', render: (row) => row.modelId || '—' },
                  { header: 'Billed', kind: 'number', minWidth: 140, render: (row) => (row.unit ? formatGenerationQuantity(row.units, row.unit, locale) : '—') },
                  { header: 'Cost', kind: 'money', render: (row) => (row.unit ? formatMoney(row.cost, row.currency) : '—') },
                  { header: 'Unpriced calls', kind: 'number', render: (row) => (row.unpricedRecords > 0 ? formatNumber(row.unpricedRecords) : '—') },
                ]}
              />
            </LariAdminCard>
          )}
        </>
      )}

      <UsageExportCard onError={onError} />

      {dialog && range && (
        <UsageMaintenanceDialog
          mode={dialog}
          initialRange={range}
          onClose={() => setDialog(null)}
          onDone={(message) => {
            setDialog(null);
            setNotice(message);
            const [start, end] = range;
            void load(start.format('YYYY-MM-DD'), end.format('YYYY-MM-DD')).catch((error) => onError(error instanceof Error ? error.message : 'Failed to reload the report.'));
          }}
        />
      )}
    </div>
  );
}




