import React, { useCallback, useEffect, useState } from 'react';
import dayjs from 'dayjs';
import type { Dayjs } from 'dayjs';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariAdminCard, LariFilterBar, LariLoader, LariMoney } from '../../design-system/components';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { toDateInputValue } from '../../utils/formatting';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { SupportingUsage, UsageAnalyticsReport, UsageRollupStatus } from '../../types';
import { Button, Dropdown, Radio, Space, Switch } from 'antd';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { DownOutlined } from '@ant-design/icons';
import { UsageAgentCell, describeUsageAgent } from './usageAgentLabel';
import { UsageExportCard } from './UsageExportCard';
import { PERMISSIONS } from '../admin/adminPermissions';
import { useCanUse } from '../admin/useCanUse';
import { UsageCostChart } from './UsageCostChart';
import { UsageEntityTable } from './UsageEntityTable';
import { UsageRankedBars } from './UsageRankedBars';
import { modelSpendItems } from './usageBreakdown';
import { describeUser } from '../../utils/userLabels';
import { formatUsageCost } from './usageCost';
import { formatDisplayCostExact } from '../../utils/formatting';
import { showsInReais, useUsdToBrlRate } from '../../utils/reais';
import { UsageMaintenanceDialog, type UsageMaintenanceMode } from './UsageMaintenanceDialog';
import { UsageRollupStatusLine } from './UsageRollupStatusLine';
import { UsageKpiStrip } from './UsageKpiStrip';
import { UsageSourcesCard } from './UsageSourcesCard';
import { UsageTopRunsCard } from './UsageTopRunsCard';
import { VoiceLatencyPanel } from './VoiceLatencyPanel';
import { VoiceMinutesCard } from './VoiceMinutesCard';
import { USAGE_RANGE_PRESETS, buildUsageKpis, matchUsagePreset, previousPeriod } from './usageKpis';
import { LoadingOutlined as Loader2 } from '@ant-design/icons';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { msg, t, tn } from '../../i18n';
import { useTestRows } from '../admin/useTestRows';

// One icon per concept (the registry): the bar chart is the analytics glyph only, so the token and money tiles use their own.
const AnalyticsIcon = lariIcons.analytics;
const MoneyIcon = lariIcons.money;

const GENERATION_UNIT_LABELS: Record<string, string> = {
  per_image: msg('images'),
  per_input_image: msg('input images'),
  per_input_megapixel: msg('input megapixels'),
  per_request: msg('requests'),
  per_second: msg('seconds'),
  per_minute: msg('minutes'),
  per_hour: msg('hours'),
  per_1k_characters: msg('× 1K characters'),
};

/** What the quantity of a billed price unit counts; token units are shown in millions. */
const generationUnitLabel = (unit: string): string =>
  GENERATION_UNIT_LABELS[unit] ? t(GENERATION_UNIT_LABELS[unit]) : unit.startsWith('per_1m_') ? t('× 1M tokens') : unit;

/**
 * The billed quantity with its unit. Token units count millions of tokens: a quantity under 0.01 million is shown in tokens
 * (a few hundred tokens would otherwise round to 0), and any other quantity keeps up to six decimals.
 */
export function formatGenerationQuantity(units: number, unit: string, locale: string): string {
  if (unit.startsWith('per_1m_') && units > 0 && units < 0.01) {
    return t('{count} tokens', { count: new Intl.NumberFormat(locale, { maximumFractionDigits: 0 }).format(Math.round(units * 1_000_000)) });
  }

  return `${new Intl.NumberFormat(locale, { maximumFractionDigits: 6 }).format(units)} ${generationUnitLabel(unit)}`;
}

export default function UsageAnalyticsAdminPanel({
  onError,
  onOpenPricing,
  onOpenRun,
}: {
  onError: (message: string | null) => void;
  /** Opens the Model prices screen; without it the warning about calls with no known cost has no button. */
  onOpenPricing?: () => void;
  /** Opens the run of a row of the most expensive runs. */
  onOpenRun?: (runId: string) => void;
}) {
  const { formatDate, formatNumber, currency: tenantCurrency, locale } = useAdminFormatters();
  // A cost has two decimals, or four significant digits when it is a fraction of a cent (never eight decimals).
  const usdToBrl = useUsdToBrlRate();
  const formatMoney = (amount: number, code?: string | null) => (showsInReais(code ?? tenantCurrency, usdToBrl)
    ? formatUsageCost(amount * usdToBrl, 'BRL', locale)
    : formatUsageCost(amount, code ?? tenantCurrency, locale));
  const [report, setReport] = useState<UsageAnalyticsReport | null>(null);
  const [range, setRange] = useState<[Dayjs, Dayjs] | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [isRefreshing, setIsRefreshing] = useState(false);
  const [rollupStatus, setRollupStatus] = useState<UsageRollupStatus | null>(null);
  const [dialog, setDialog] = useState<UsageMaintenanceMode | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  // The spend of the period before the shown one, for "vs previous period"; a failure leaves the comparison out.
  const [previous, setPrevious] = useState<{ totalCost: number } | null>(null);
  const [comparing, setComparing] = useState(false);
  const [hideDeleted, setHideDeleted] = useState(false);

  const requestJson = useApiRequest();
  // Rollups, maintenance and export need the billing permission; reading the report does not.
  const canManageBilling = useCanUse()(PERMISSIONS.billingManage);
  const loadFailure = useLoadFailure();
  // The report names its agents (the current name, or the one a deleted agent had); users are named from the tenant's user list.
  const users = useTenantUserOptions();
  const unnamed = new Map<string, number>();
  const userLabel = (id?: string | null) => {
    if (!id) return t('Unattributed (no user)');
    const label = describeUser(id, users);
    if (label.known) return label.text;
    // Two people who cannot be named stay two rows: a number tells them apart, never a piece of their id.
    if (!unnamed.has(id)) unnamed.set(id, unnamed.size + 1);
    return t('Unknown user {number}', { number: unnamed.get(id)! });
  };

  // The status line is secondary: a failure of this route leaves it out and never replaces the report.
  const loadRollupStatus = useCallback(async () => {
    if (!canManageBilling) {
      setRollupStatus(null);
      return;
    }
    try {
      const status = await requestJson('/api/admin/analytics/usage/rollups') as UsageRollupStatus;
      setRollupStatus(typeof status?.enabled === 'boolean' ? status : null);
    } catch {
      setRollupStatus(null);
    }
  }, [canManageBilling, requestJson]);

  const loadPrevious = useCallback(async (shown: [Dayjs, Dayjs]) => {
    const [start, end] = previousPeriod(shown);
    setComparing(true);
    try {
      const query = new URLSearchParams({ since: `${start.format('YYYY-MM-DD')}T00:00:00Z`, until: `${end.format('YYYY-MM-DD')}T23:59:59Z` });
      const data = await requestJson(`/api/admin/analytics/usage?${query.toString()}`) as UsageAnalyticsReport;
      setPrevious({ totalCost: data.totalCost });
    } catch {
      setPrevious(null);
    } finally {
      setComparing(false);
    }
  }, [requestJson]);

  // Without a range the screen shows this month.
  const load = useCallback(async (since?: string, until?: string) => {
    const [monthStart, today] = USAGE_RANGE_PRESETS.find((preset) => preset.id === 'month')!.range();
    const query = new URLSearchParams({
      since: `${since ?? monthStart.format('YYYY-MM-DD')}T00:00:00Z`,
      until: `${until ?? today.format('YYYY-MM-DD')}T23:59:59Z`,
    });
    const data = await requestJson(`/api/admin/analytics/usage?${query.toString()}`) as UsageAnalyticsReport;
    setReport(data);
    const shown: [Dayjs, Dayjs] = [dayjs(toDateInputValue(data.since)), dayjs(toDateInputValue(data.until))];
    setRange(shown);
    void loadRollupStatus();
    void loadPrevious(shown);
  }, [requestJson, loadRollupStatus, loadPrevious]);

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
      onError(error instanceof Error ? error.message : t('Failed to apply the date range.'));
    } finally {
      setIsRefreshing(false);
    }
  };

  // Test assistants and people stay out of the breakdowns until asked for; the totals still count what they spent.
  const listed = [
    ...(report?.byAgent ?? []).map((row) => ({ row, name: describeUsageAgent(row).text })),
    ...(report?.byUser ?? []).map((row) => ({ row, name: userLabel(row.userId) })),
  ];
  const testRows = useTestRows(listed, (entry) => [entry.name]);
  const shownRows = new Set<unknown>(testRows.visible.map((entry) => entry.row));

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LariPageSkeleton label={t('Loading usage analytics')} rows={6} card />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Analytics')} onRetry={loadFailure.retry} />;
  }

  if (!report) {
    return null;
  }

  const supportingTokens = (supporting?: SupportingUsage) => {
    if (!supporting || supporting.calls === 0) return '—';
    return supporting.estimatedCalls > 0
      ? t('{tokens} ({count} estimated)', { tokens: formatNumber(supporting.tokens), count: formatNumber(supporting.estimatedCalls) })
      : formatNumber(supporting.tokens);
  };
  const supportingCost = (supporting?: SupportingUsage) => {
    if (!supporting || supporting.calls === 0) return '—';
    const cost = formatMoney(supporting.cost, report.currency);
    return supporting.unpricedCalls > 0 ? t('{cost} (+ {count} unpriced)', { cost, count: formatNumber(supporting.unpricedCalls) }) : cost;
  };

  const unpricedCalls = (report.byExecution ?? []).reduce((sum, row) => sum + row.unpricedRecords, 0) + (report.supporting?.unpricedCalls ?? 0);

  const visibleAgents = report.byAgent.filter((row) => shownRows.has(row) && !(hideDeleted && row.deleted));
  const visibleExecutions = (report.byExecution ?? []).filter((row) => !(hideDeleted && row.deleted));

  return (
    <div className="admin-stack">
      <LariAdminCard
        title={<Space><span className="lari-u-font-size-18px"><AnalyticsIcon aria-hidden /></span> {t('Aggregated usage and cost')}</Space>}
        description={(
          <>
            {t('Token consumption and estimated cost of the organization: every chat call plus embeddings and supporting model calls (entity extraction, query expansion, reranking, context summarization), on the day of the call and attributed to the user and agent that made it. Sessions are the sessions created in the range.')}
          </>
        )}
      >
        <div className="usage-toolbar">
          {testRows.testSwitch}
          {/* A radio group, not a Segmented control: a custom range selects none of the presets. */}
          <Radio.Group
            aria-label={t('Period')}
            optionType="button"
            value={matchUsagePreset(range)}
            options={USAGE_RANGE_PRESETS.map((preset) => ({ value: preset.id, label: t(preset.label) }))}
            onChange={(event) => void applyRange(USAGE_RANGE_PRESETS.find((preset) => preset.id === event.target.value)?.range())}
          />
          <LariFilterBar
            density="compact"
            dateRange={{
              value: range,
              onChange: (value) => void applyRange(value),
              ariaLabel: t('Date range'),
            }}
          />
          {isRefreshing && <Loader2  className="spin lari-u-font-size-16px" aria-label={t('Refreshing')} />}
          <span className="usage-toolbar__spacer" />
          <Space size="small" align="center">
            <Switch size="small" checked={hideDeleted} onChange={setHideDeleted} aria-label={t('Hide deleted agents')} id="usage-hide-deleted" />
            <label htmlFor="usage-hide-deleted">{t('Hide deleted agents')}</label>
          </Space>
          {rollupStatus && (
            <Dropdown
              trigger={['click']}
              menu={{
                items: [{
                  type: 'group',
                  key: 'maintenance',
                  label: <span className="usage-maintenance__about">{t('Redoes the cost of past days, for example after a price was corrected.')}</span>,
                  children: [
                    { key: 'reprice', label: t('Reprice interval') },
                    ...(rollupStatus.storeAvailable ? [{ key: 'recompute', label: t('Recompute rollups') }] : []),
                  ],
                }],
                onClick: ({ key }) => setDialog(key === 'recompute' ? 'recompute' : 'reprice'),
              }}
            >
              <Button>{t('Maintenance')} <DownOutlined aria-hidden="true" /></Button>
            </Dropdown>
          )}
        </div>

        <p className="usage-scope-note">{t('This total is what the AI models of chat and agents cost in the chosen period. Media generation, voice and WhatsApp are counted on their own pages.')}</p>

        <UsageKpiStrip kpis={buildUsageKpis(report, previous)} comparing={comparing} />

        {rollupStatus && (
          <UsageRollupStatusLine
            status={rollupStatus}
            report={report}
          />
        )}
        {notice && <LariAlert tone="success" onDismiss={() => setNotice(null)}>{notice}</LariAlert>}

        {(report.unavailableCalls ?? 0) > 0 && (
          <p className="admin-card__meta" data-testid="unavailable-summary">
            {t('{count} model calls in this period reported no usage; they are counted as unavailable, not as free, so the totals are a lower bound.', { count: formatNumber(report.unavailableCalls!) })}
          </p>
        )}
        {report.ledgerTruncated && (
          <LariAlert tone="warning">
            {t('The ledger scan stopped at its row limit, so figures from the usage ledger (embeddings, executions) cover only the oldest rows of this range. Narrow the date range for exact totals.')}
          </LariAlert>
        )}
      </LariAdminCard>

      <LariAdminCard
        title={<Space><span className="lari-u-font-size-18px"><MoneyIcon aria-hidden /></span> {t('Daily spend')}</Space>}
        description={t('Estimated cost per day, or per week for ranges longer than 45 days. Hover the chart or use the arrow keys for the exact figures.')}
      >
        <UsageCostChart buckets={report.dailyBuckets} currency={report.currency} since={report.since} until={report.until} loading={isRefreshing} />
      </LariAdminCard>

      <UsageSourcesCard since={toDateInputValue(report.since)} until={toDateInputValue(report.until)} />

      <LariAdminCard title={t('Top models by cost')} description={t('The six models that cost the most, including images, speech and video.')}>
        <UsageRankedBars label={t('Cost by model')} items={modelSpendItems(report)} total={report.totalCost} currency={report.currency} />
      </LariAdminCard>

      <UsageTopRunsCard
        since={toDateInputValue(report.since)}
        until={toDateInputValue(report.until)}
        agentName={(agentId) => {
          const agent = report.byAgent.find((row) => row.agentId === agentId);
          return agent ? describeUsageAgent(agent).text : t('Unknown assistant');
        }}
        onOpenRun={onOpenRun}
      />

          <LariAdminCard title={t('By agent')} description={t('Sessions, tokens and cost grouped by agent, with each agent\'s share of the total and the part caused by embeddings and supporting model calls (the supporting columns). Click a column header to sort.')}>
            <UsageEntityTable
              rows={visibleAgents}
              getKey={(row) => row.agentId || 'unknown'}
              getName={(row) => describeUsageAgent(row).text}
              renderName={(row) => <UsageAgentCell agent={row} />}
              entityHeader={t('Agent')}
              label={t('Usage by agent')}
              noun={{ one: t('agent'), other: t('agents') }}
              totalCost={report.totalCost}
              totalTokens={report.totalTokens}
              currency={report.currency}
            />
          </LariAdminCard>

          <LariAdminCard title={t('By user')} description={t('Sessions, tokens and cost grouped by user, with each user\'s share of the total and the part caused by embeddings and supporting model calls (the supporting columns).')}>
            <UsageEntityTable
              rows={report.byUser.filter((row) => shownRows.has(row))}
              getKey={(row) => row.userId || 'unknown'}
              getName={(row) => userLabel(row.userId)}
              renderName={(row) => userLabel(row.userId)}
              entityHeader={t('User')}
              label={t('Usage by user')}
              noun={{ one: t('user'), other: t('users') }}
              totalCost={report.totalCost}
              totalTokens={report.totalTokens}
              currency={report.currency}
            />
          </LariAdminCard>

      <VoiceMinutesCard />

      <VoiceLatencyPanel />

      <LariTechnicalDetails className="usage-details">
        <div className="admin-stack">
        {unpricedCalls > 0 && (
          <LariAlert tone="warning" action={onOpenPricing ? { label: t('See prices'), onClick: onOpenPricing } : undefined}>
            {tn(unpricedCalls, '{count} model call in this period has no known cost, so the real total is a little higher.', '{count} model calls in this period have no known cost, so the real total is a little higher.')}
          </LariAlert>
        )}

        {(report.supporting?.calls ?? 0) > 0 && (
          <p className="admin-card__meta" data-testid="supporting-summary" title={showsInReais(report.currency, usdToBrl) ? formatDisplayCostExact(report.supporting!.cost, 'USD') : undefined}>
            {t('Included in the totals: {tokens} tokens and {cost} from {calls} embedding and supporting calls', {
              tokens: formatNumber(report.supporting!.tokens),
              cost: formatMoney(report.supporting!.cost, report.currency),
              calls: formatNumber(report.supporting!.calls),
            })}
            {report.supporting!.estimatedCalls > 0 && <> {t('({count} with estimated tokens)', { count: formatNumber(report.supporting!.estimatedCalls) })}</>}
            .
          </p>
        )}
        <p className="admin-card__meta">
          {t('Range: {since} to {until}. Every ledger row in the range is counted.', { since: formatDate(report.since, 'date'), until: formatDate(report.until, 'date') })}
          {report.rolledDays !== undefined && report.rawDays !== undefined && (
            <span data-testid="usage-source"> {t('{rolled} days from daily rollups, {raw} from the raw rows.', { rolled: formatNumber(report.rolledDays), raw: formatNumber(report.rawDays) })}</span>
          )}
        </p>
      {visibleExecutions.length > 0 && (
        <LariAdminCard
          title={t('Executions')}
          description={t('Chat and agent calls by executor, provider, model and agent, including runs without a session and failed attempts. Calls that reported no usage are counted as unavailable and have no cost.')}
        >
          <LariDataTable
                narrowLayout="scroll"
            items={visibleExecutions}
            defaultSort={{ key: 'cost', direction: 'descend' }}
            getKey={(row) => [row.executor, row.provider ?? '', row.model ?? '', row.agentId ?? ''].join('|')}
            emptyState={<span className="empty-state">{t('No data.')}</span>}
            columns={[
              { header: t('Executor'), render: (row) => row.executor },
              { header: t('Provider'), render: (row) => row.provider || '—' },
              { header: t('Model'), render: (row) => row.model || '—' },
              { header: t('Agent'), key: 'agent', kind: 'text', sortValue: (row) => describeUsageAgent(row).text, render: (row) => <UsageAgentCell agent={row} /> },
              { header: t('Calls'), kind: 'number', render: (row) => formatNumber(row.records) },
              { header: t('Tokens'), kind: 'number', render: (row) => formatNumber(row.tokens) },
              { header: t('Cost'), key: 'cost', kind: 'money', sortValue: (row) => row.cost, firstSort: 'descend', render: (row) => <LariMoney amount={row.cost} currency={report.currency} /> },
              { header: t('Unpriced'), kind: 'number', render: (row) => (row.unpricedRecords > 0 ? formatNumber(row.unpricedRecords) : '—') },
            ]}
          />
        </LariAdminCard>
      )}

          <div className="admin-stack">
            <LariAdminCard title={t('By model')} description={t('Tokens and estimated cost grouped by provider and model, chat and embedding models alike.')}>
              <LariDataTable
                narrowLayout="scroll"
                items={report.byModel}
                getKey={(row) => row.provider + '|' + row.modelId}
                emptyState={<span className="empty-state">{t('No data.')}</span>}
                columns={[
                  { header: t('Provider'), render: (row) => row.provider || '—' },
                  { header: t('Model'), render: (row) => row.modelId || '—' },
                  { header: t('Tokens'), kind: 'number', render: (row) => formatNumber(row.totalTokens) },
                  { header: t('Cost'), kind: 'money', render: (row) => <LariMoney amount={row.totalCost} currency={report.currency} /> },
                  { header: t('Embeddings and supporting tokens'), kind: 'number', minWidth: 200, render: (row) => supportingTokens(row.supporting) },
                  { header: t('Embeddings and supporting cost'), kind: 'money', minWidth: 200, render: (row) => supportingCost(row.supporting) },
                ]}
              />
            </LariAdminCard>

            <LariAdminCard title={t('Embeddings by purpose')} description={t('Embedding and supporting-call tokens and estimated cost split by tracking purpose (embeddings, entity extraction, query expansion, reranking, summarization).')}>
              <LariDataTable
                narrowLayout="scroll"
                items={report.embeddingByPurpose}
                getKey={(row) => row.purpose}
                emptyState={<span className="empty-state">{t('No data.')}</span>}
                columns={[
                  { header: t('Purpose'), render: (row) => row.purpose },
                  { header: t('Tokens'), kind: 'number', render: (row) => formatNumber(row.tokens) },
                  { header: t('Cost'), kind: 'money', render: (row) => <LariMoney amount={row.cost} currency={report.currency} /> },
                ]}
              />
            </LariAdminCard>
          </div>

          {(report.byGeneration?.length ?? 0) > 0 && (
            <LariAdminCard
              title={t('Generation by model')}
              description={t('Images, speech, video and avatars: the billed quantity and estimated cost per provider and model. Calls without a price are counted as unpriced and are not in the cost.')}
            >
              <LariDataTable
                narrowLayout="scroll"
                items={report.byGeneration ?? []}
                getKey={(row) => [row.kind, row.unit ?? 'unpriced', row.currency ?? '', row.provider, row.modelId ?? ''].join('|')}
                emptyState={<span className="empty-state">{t('No data.')}</span>}
                columns={[
                  { header: t('Kind'), render: (row) => row.kind },
                  { header: t('Provider'), render: (row) => row.provider || '—' },
                  { header: t('Model'), render: (row) => row.modelId || '—' },
                  { header: t('Billed'), kind: 'number', minWidth: 140, render: (row) => (row.unit ? formatGenerationQuantity(row.units, row.unit, locale) : '—') },
                  { header: t('Cost'), kind: 'money', render: (row) => (row.unit || row.cost > 0 ? <LariMoney amount={row.cost} currency={row.currency} /> : '—') },
                  { header: t('Unpriced calls'), kind: 'number', render: (row) => (row.unpricedRecords > 0 ? formatNumber(row.unpricedRecords) : '—') },
                ]}
              />
            </LariAdminCard>
          )}
          {canManageBilling && <UsageExportCard onError={onError} />}
        </div>
      </LariTechnicalDetails>

      {dialog && range && (
        <UsageMaintenanceDialog
          mode={dialog}
          initialRange={range}
          onClose={() => setDialog(null)}
          onDone={(message) => {
            setDialog(null);
            setNotice(message);
            const [start, end] = range;
            void load(start.format('YYYY-MM-DD'), end.format('YYYY-MM-DD')).catch((error) => onError(error instanceof Error ? error.message : t('Failed to reload the report.')));
          }}
        />
      )}
    </div>
  );
}




