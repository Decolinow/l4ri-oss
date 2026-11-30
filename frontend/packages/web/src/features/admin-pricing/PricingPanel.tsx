import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { Button, Select, Space, Switch, Tag, Tooltip, Typography } from 'antd';
import { EditOutlined, UndoOutlined } from '@ant-design/icons';
import { permissionLabel, TENANTS_MANAGE_PERMISSION } from '../admin/accessControl';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import {
  LariAdminCard,
  LariAlert,
  LariEmptyState,
  LariCopyChip,
  LariFilterBar,
  LariLoading as LoadingState,
  LariStatusTag,
  LariTabs,
  LariTechnicalDetails,
} from '../../design-system/components';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import type { LariDataTableColumn } from '../../design-system/components/LariDataTable';
import type { ModuleStatus } from '../../types';
import { PriceOverrideDialog } from './PriceOverrideDialog';
import {
  SOURCE_HINTS,
  SOURCE_LABELS,
  UNIT,
  differencePercent,
  filterRows,
  formatDifference,
  formatPrice,
  overrideAuthor,
  isTokenKind,
  kindLabel,
  mediaPreview,
  otherPrices,
  summarize,
  unitLabel,
  type PriceSource,
  type PriceView,
  type PricingFilters,
  type PricingOverview,
  type PricingRow,
} from './pricingModel';

/**
 * One tone per source, so two sources never share a colour: the price you set (success), the host configuration (warning),
 * the provider's own table (info), the bundled list price (neutral) and no price at all (error).
 */
const SOURCE_TONES: Record<PriceSource, 'info' | 'success' | 'warning' | 'error' | 'neutral'> = {
  override: 'success',
  'host-config': 'warning',
  provider: 'info',
  catalog: 'neutral',
  unknown: 'error',
};

const SOURCE_OPTIONS = (Object.keys(SOURCE_LABELS) as PriceSource[]).map((value) => ({ value, label: SOURCE_LABELS[value] }));

/** The precedence the code implements, written for the person who reads the price table. */
function ResolutionExplainer() {
  return (
    <Space orientation="vertical" size="small" className="pricing-prose">
      <Typography.Text>For each model call the first of these that has a price is used:</Typography.Text>
      <ol className="pricing-precedence">
        <li><strong>Override</strong>: a price set on this screen. It applies to the whole host, every tenant, and replaces the table price completely.</li>
        <li><strong>Host config</strong> and <strong>Provider</strong>: the provider's own table, which holds the prices from the host configuration and the live or seeded data of the provider.</li>
        <li><strong>Catalog</strong>: the public list price bundled with Lari, with the date it was taken.</li>
        <li><strong>Unknown</strong>: no price anywhere.</li>
      </ol>
      <Typography.Text>
        <strong>Unverified</strong> means a catalog entry whose price could not be confirmed. It is treated as unknown, never as zero.
        When no price exists the call still runs, its usage is recorded with an unknown cost, and budgets cannot count it
        (with the Block policy and a cost budget the call is refused until the model has a price).
        A new override applies from the next call. Usage already recorded with a cost keeps it; embedding usage recorded with an unknown cost is priced when budgets and analytics are computed.
      </Typography.Text>
      <Typography.Text>
        <strong>Image, speech, transcription, video and avatar</strong> calls are billed by the unit of the price in force (per image, per 1K characters, per second, minute or hour, per token, plus per request or per input image): an override changes the cost of the next such call recorded in the generation ledger, and the dialog offers only the units a kind can be billed by. A call whose model has no usable price is recorded as unpriced (it shows under Unpriced calls in usage analytics), never as free.
      </Typography.Text>
      <Typography.Text>
        Overrides apply to the whole host, not to one tenant. &quot;Used by agents&quot; covers the agents of your current tenant.
      </Typography.Text>
      <LariTechnicalDetails>
        Prices from the host configuration are read from <code>Modules:&lt;module&gt;:Pricing</code>.
      </LariTechnicalDetails>
    </Space>
  );
}

/** The three views of the Pricing screen; the address keeps the choice as `?view=`. */
export type PricingViewId = 'prices' | 'overrides' | 'how';
export const PRICING_VIEWS: readonly PricingViewId[] = ['prices', 'overrides', 'how'];
export const isPricingView = (value: string | null | undefined): value is PricingViewId =>
  PRICING_VIEWS.includes(value as PricingViewId);

function priceCell(view: PriceView, unit: string, locale: string) {
  const price = view.prices[unit];
  return price === undefined ? '—' : formatPrice(price, view.currency, locale);
}

/** What a non-token model is billed by: the units its price in force lists (per image, per second, ...). */
function unitsLabel(row: PricingRow): string {
  const units = Object.keys(row.effective.prices).map((unit) => unitLabel(unit).toLowerCase());
  return units.length > 0 ? units.join(', ') : 'No price yet';
}

/** The name of the revert action: the row goes back to the table price it came from. */
function revertLabel(row: PricingRow): string {
  const source = row.table?.source;
  if (source === 'catalog') return 'Revert to catalog price';
  if (source === 'provider') return 'Revert to provider price';
  return 'Revert to table price';
}

/**
 * The single Pricing screen: which price is in force for each model and where it comes from, how prices are
 * resolved, and how to override one. Backed by `/api/admin/pricing/overview` and `/api/admin/pricing/overrides`.
 */
export default function PricingPanel({
  modules,
  canEdit = true,
  view: controlledView,
  onViewChange,
  onNotice,
  onError,
}: {
  /** The wired modules; the enabled model providers feed the provider choice of "Add price for a model not listed". */
  modules?: ModuleStatus[];
  /** Whether the user may change prices (the host-level permission); without it the screen only shows them. */
  canEdit?: boolean;
  /** The open view (address `?view=`); when omitted the panel keeps it itself, starting on the model prices. */
  view?: PricingViewId;
  onViewChange?: (view: PricingViewId) => void;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { locale, formatDate, formatNumber } = useFormatters();
  const [overview, setOverview] = useState<PricingOverview | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [filters, setFilters] = useState<PricingFilters>({});
  const [ownView, setOwnView] = useState<PricingViewId>('prices');
  const view = controlledView ?? ownView;
  const changeView = useCallback((next: PricingViewId) => {
    setOwnView(next);
    onViewChange?.(next);
  }, [onViewChange]);
  const [dialog, setDialog] = useState<{ row?: PricingRow } | null>(null);

  const load = useCallback(async () => {
    setOverview(await requestJson('/api/admin/pricing/overview') as PricingOverview);
  }, [requestJson]);

  useEffect(() => {
    let active = true;
    setIsLoading(true);
    onError(null);
    load()
      .catch((error) => { if (active) loadFailure.fail(error); })
      .finally(() => { if (active) setIsLoading(false); });
    return () => { active = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [load, loadFailure.attempt]);

  const rows = useMemo(() => overview?.items ?? [], [overview]);
  const filtered = useMemo(() => filterRows(rows, filters), [rows, filters]);
  const summary = useMemo(() => summarize(rows), [rows]);
  // The prices in force that were set on purpose: yours (editable) and those of the host configuration (read-only here).
  const overrideRows = useMemo(
    () => rows.filter((row) => row.effective.source === 'override' || row.effective.source === 'host-config'),
    [rows],
  );
  const providerOptions = useMemo(
    () => Array.from(new Set(rows.map((row) => row.provider))).sort().map((value) => ({ value, label: value })),
    [rows],
  );
  const kindOptions = useMemo(
    () => Array.from(new Set(rows.map((row) => row.kind))).sort().map((value) => ({ value, label: kindLabel(value) })),
    [rows],
  );
  const hasFilters = Object.values(filters).some(Boolean);

  const revert = useCallback(async (row: PricingRow) => {
    if (!row.override) return;
    onError(null);
    // The identity the override is stored under: the row may only be a sibling the override also covers.
    const provider = row.override.provider ?? row.provider;
    const modelId = row.override.modelName ?? row.modelId;
    try {
      await requestJson(`/api/admin/pricing/overrides/${row.override.id}`, { method: 'DELETE' });
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to revert to the table price.');
      return;
    }
    onNotice(`${provider} / ${modelId} is back to its table price.`);
    // The delete succeeded: a failed reload is a stale screen, not a failed revert.
    try {
      await load();
    } catch {
      onError('The override was removed, but the prices could not be reloaded. Refresh the page to see the current prices.');
    }
  }, [load, onError, onNotice, requestJson]);

  /** The secondary prices and notes of a row (media cost, cache write, other units, tiers, the table price an override replaces). */
  const details = useCallback((row: PricingRow) => {
    const items: { label: string; content: React.ReactNode }[] = [];
    // Every row has details (what it is billed by and who uses it), so every row has the same expand control.
    items.push({
      label: 'Billed by',
      content: isTokenKind(row.kind) ? 'Per 1M tokens' : unitsLabel(row),
    });
    items.push({
      label: 'Used by agents',
      content: row.usedByAgents.length > 0 ? row.usedByAgents.join(', ') : 'No agent of your current tenant',
    });
    if (!isTokenKind(row.kind)) {
      const preview = mediaPreview(row.kind, row.effective.prices);
      items.push({
        label: 'Media cost preview',
        content: preview === null
          ? (row.effective.source === 'unknown' ? 'Cost shows as unknown' : `No unit a ${kindLabel(row.kind).toLowerCase()} cost uses`)
          : `${preview.description}: ${formatPrice(preview.cost, row.effective.currency, locale)}${row.effective.source === 'override' ? ' (your override sets this cost)' : ''}`,
      });
    }
    if (row.effective.prices[UNIT.cacheWrite] !== undefined) {
      items.push({ label: 'Cache write / 1M tokens', content: priceCell(row.effective, UNIT.cacheWrite, locale) });
    }
    const others = otherPrices(row.effective);
    const tiers = row.effective.tiers ?? [];
    if (others.length > 0 || tiers.length > 0) {
      items.push({
        label: 'Other units',
        content: (
          <ul className="model-pricing-prices" aria-label={`Other prices of ${row.modelId}`}>
            {others.map(([unit, price]) => <li key={unit}>{formatPrice(price, row.effective.currency, locale)} {unitLabel(unit).toLowerCase()}</li>)}
            {tiers.map((tier) => (
              <li key={tier.minimumPromptTokens}>
                {`From ${formatNumber(tier.minimumPromptTokens)} prompt tokens: in ${formatPrice(tier.prices[UNIT.input] ?? 0, row.effective.currency, locale)} / out ${formatPrice(tier.prices[UNIT.output] ?? 0, row.effective.currency, locale)}`}
              </li>
            ))}
          </ul>
        ),
      });
    }
    if (row.effective.source === 'override') {
      if (!row.table) {
        items.push({ label: 'Table price (overridden)', content: 'No table price' });
      } else {
        const percent = differencePercent(row.table, row.effective, undefined, row.kind);
        items.push({
          label: 'Table price (overridden)',
          content: `${SOURCE_LABELS[row.table.source]}: in ${priceCell(row.table, UNIT.input, locale)}${row.table.prices[UNIT.output] !== undefined ? ` / out ${priceCell(row.table, UNIT.output, locale)}` : ''}. Your price vs table: ${formatDifference(percent, locale)}`,
        });
      }
    }
    if (!row.isVerified) {
      items.push({ label: 'Verification', content: row.unverifiedReason || 'The price could not be confirmed.' });
    }
    if (row.override?.note) items.push({ label: 'Override note', content: row.override.note });
    return (
      <dl className="pricing-details">
        {items.map((item) => (
          <div key={item.label} className="pricing-details__item">
            <dt>{item.label}</dt>
            <dd>{item.content}</dd>
          </div>
        ))}
      </dl>
    );
  }, [formatNumber, locale]);

  const columns = useMemo<LariDataTableColumn<PricingRow>[]>(() => [
    {
      header: 'Model',
      key: 'model',
      minWidth: 200,
      sortValue: (row) => `${row.provider}/${row.modelId}`,
      render: (row) => (
        <Space orientation="vertical" size={0}>
          <Typography.Text strong className="lari-cell-clamp">{row.displayName}</Typography.Text>
          <Typography.Text type="secondary" code className="lari-cell-clamp">{`${row.provider} / ${row.modelId}`}</Typography.Text>
          <Space size={4} wrap>
            <Tag>{kindLabel(row.kind)}</Tag>
            {row.usedByAgents.length > 0 && (
              <Tooltip title={row.usedByAgents.join(', ')}>
                <LariStatusTag
                  status={`Used by ${row.usedByAgents.length} ${row.usedByAgents.length === 1 ? 'agent' : 'agents'}`}
                  tone={row.effective.source === 'unknown' ? 'error' : 'neutral'}
                />
              </Tooltip>
            )}
            {(row.unpricedGenerationCalls ?? 0) > 0 && (
              <Tooltip title="Generation calls of the last 90 days that were recorded with an unknown cost because this model has no usable price.">
                <LariStatusTag
                  tone="error"
                  status={`${formatNumber(row.unpricedGenerationCalls ?? 0)} unpriced generation ${row.unpricedGenerationCalls === 1 ? 'call' : 'calls'}`}
                />
              </Tooltip>
            )}
          </Space>
        </Space>
      ),
    },
    {
      header: 'Source',
      key: 'source',
      minWidth: 140,
      sortValue: (row) => SOURCE_LABELS[row.effective.source],
      render: (row) => {
        const source = row.effective.source;
        return (
          <Space orientation="vertical" size={0}>
            <Tooltip title={SOURCE_HINTS[source]}>
              <span><LariStatusTag status={SOURCE_LABELS[source]} tone={SOURCE_TONES[source]} /></span>
            </Tooltip>
            {source === 'override' && row.override && (
              <>
                <Typography.Text type="secondary" className="pricing-source-line">
                  {`${overrideAuthor(row.override)} · ${formatDate(row.override.updatedAt, 'date')}`}
                </Typography.Text>
                {row.override.note && (
                  <Tooltip title={row.override.note}>
                    <Typography.Text type="secondary" className="lari-cell-clamp">{row.override.note}</Typography.Text>
                  </Tooltip>
                )}
              </>
            )}
            {source === 'host-config' && row.configKey && <LariCopyChip value={row.configKey} label="configuration key" />}
            {source === 'unknown' && <Typography.Text type="secondary">Cost shows as unknown</Typography.Text>}
          </Space>
        );
      },
    },
    { header: 'Input /1M', key: 'input', kind: 'money', minWidth: 88, sortValue: (row) => row.effective.prices[UNIT.input], render: (row) => priceCell(row.effective, UNIT.input, locale) },
    { header: 'Output /1M', key: 'output', kind: 'money', minWidth: 88, sortValue: (row) => row.effective.prices[UNIT.output], render: (row) => priceCell(row.effective, UNIT.output, locale) },
    { header: 'Cached /1M', key: 'cacheRead', kind: 'money', minWidth: 88, render: (row) => priceCell(row.effective, UNIT.cacheRead, locale) },
    {
      header: 'Status',
      key: 'status',
      minWidth: 120,
      sortValue: (row) => (row.isVerified ? 'verified' : 'unverified'),
      render: (row) => (
        <Space orientation="vertical" size={0}>
          <Space size={4} wrap>
            {row.isVerified ? (
              <LariStatusTag status="Verified" tone="success" />
            ) : (
              <Tooltip title={row.unverifiedReason || 'The price could not be confirmed.'}>
                <span><LariStatusTag status="Unverified" tone="warning" /></span>
              </Tooltip>
            )}
            {row.isStale && (
              <Tooltip title={`Older than ${overview?.catalog.staleAfterDays ?? 0} days; the list price may have changed.`}>
                <LariStatusTag status="Stale" tone="warning" />
              </Tooltip>
            )}
          </Space>
          {row.asOf && <Typography.Text type="secondary" className="pricing-source-line">{`As of ${formatDate(row.asOf, 'date')}`}</Typography.Text>}
        </Space>
      ),
    },
  ], [formatDate, locale, overview]);

  const rowActions = useCallback((row: PricingRow) => !canEdit ? [] : [
    {
      key: 'override',
      label: row.override ? 'Edit override' : 'Override price',
      icon: <EditOutlined />,
      primary: true,
      onClick: () => setDialog({ row }),
    },
    ...(row.override ? [{
      key: 'revert',
      // A quiet inline icon button (not a red menu entry): the row goes back to the list price it came from.
      label: revertLabel(row),
      icon: <UndoOutlined />,
      onClick: () => { void revert(row); },
      confirm: {
        title: 'Revert to the table price?',
        description: `${row.override?.provider ?? row.provider} / ${row.override?.modelName ?? row.modelId} goes back to ${row.table ? `its ${SOURCE_LABELS[row.table.source].toLowerCase()} price` : 'no price (its cost becomes unknown)'}. Your override is removed.`,
        okText: revertLabel(row),
      },
    }] : []),
  ], [canEdit, revert]);

  const overrideColumns = useMemo<LariDataTableColumn<PricingRow>[]>(() => {
    const byKey = (key: string) => columns.find((column) => column.key === key)!;
    return [
      byKey('model'),
      {
        header: 'Source',
        key: 'overrideSource',
        kind: 'status',
        sortValue: (row) => SOURCE_LABELS[row.effective.source],
        render: (row) => (
          <Tooltip title={SOURCE_HINTS[row.effective.source]}>
            <span><LariStatusTag status={SOURCE_LABELS[row.effective.source]} tone={SOURCE_TONES[row.effective.source]} /></span>
          </Tooltip>
        ),
      },
      byKey('input'),
      byKey('output'),
      {
        header: 'Set by',
        key: 'setBy',
        minWidth: 140,
        sortValue: (row) => (row.override ? overrideAuthor(row.override) : ''),
        render: (row) => row.override ? (
          <Space orientation="vertical" size={0}>
            <span>{overrideAuthor(row.override)}</span>
            <Typography.Text type="secondary" className="pricing-source-line">{formatDate(row.override.updatedAt, 'date')}</Typography.Text>
          </Space>
        ) : <Typography.Text type="secondary">Host configuration</Typography.Text>,
      },
      {
        header: 'Why',
        key: 'why',
        minWidth: 140,
        render: (row) => {
          if (!row.override) return row.configKey ? <LariCopyChip value={row.configKey} label="configuration key" /> : '—';
          const text = row.override.note;
          if (!text) return '—';
          return (
            <Tooltip title={text}>
              <span className="lari-cell-clamp">{text}</span>
            </Tooltip>
          );
        },
      },
    ];
  }, [columns, formatDate]);

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LoadingState className="admin-loading-inline" label="Loading prices..." />
      </div>
    );
  }
  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Pricing" onRetry={loadFailure.retry} />;
  }
  if (!overview) return null;

  const { catalog } = overview;

  // The summary and the notices belong to the model prices (the overview tab); the other tabs carry only what they need.
  const priceNotices = (
    <Space orientation="vertical" size="small" className="pricing-notices">
      <Typography.Text type="secondary" role="status" className="pricing-prose">
        {`${formatNumber(summary.models)} models; ${formatNumber(summary.overridden)} overridden; ${formatNumber(summary.unknown)} with no price.`}
      </Typography.Text>
          {summary.usedWithoutPrice > 0 && (
            <LariAlert tone="warning">
              {`${formatNumber(summary.usedWithoutPrice)} ${summary.usedWithoutPrice === 1 ? 'model used by your agents has' : 'models used by your agents have'} no price: their cost shows as unknown and budgets cannot count it. `}
              <Button type="link" size="small" className="lari-u-padding-0" onClick={() => { setFilters({ usedByAgents: true, noPrice: true }); changeView('prices'); }}>Show them</Button>
            </LariAlert>
          )}
          {catalog.isStale && (
            <LariAlert tone="warning">
              The oldest catalog file is {formatNumber(catalog.oldestAgeDays)} days old, past the {formatNumber(catalog.staleAfterDays)}-day limit.
              Check those prices against the provider, or override them.
            </LariAlert>
          )}
          <LariAlert tone="info" className="pricing-alert">
            {catalog.disclaimer ?? 'Public list prices as of the stated dates. They may be outdated or differ from an invoice.'}
            {` Token prices are per 1M tokens (Cached is the cached-input price; other prices are under the row arrow). Overrides apply to the whole host, and "Used by agents" covers the agents of your current tenant. Catalog as of ${formatDate(catalog.asOf, 'date')} (oldest file ${formatDate(catalog.oldestAsOf, 'date')}, stale after ${formatNumber(catalog.staleAfterDays)} days).`}
            {!canEdit && ` You can read the prices but not change them: overrides apply to every tenant of the host, so they need the "${permissionLabel(TENANTS_MANAGE_PERMISSION)}" permission.`}
          </LariAlert>
    </Space>
  );

  return (
    <div className="admin-stack">
      <LariTabs
        ariaLabel="Pricing views"
        activeId={view}
        onChange={(id) => changeView(id as PricingViewId)}
        tabs={[
          {
            id: 'prices',
            label: 'Model prices',
            children: (
              <LariAdminCard>
                <Space orientation="vertical" size="middle" className="lari-u-max-width-100-percent">
            {priceNotices}
            <LariFilterBar density="compact" className="model-pricing-filters pricing-filters">
              <Select aria-label="Provider" placeholder="Provider" allowClear showSearch popupMatchSelectWidth={false}
                options={providerOptions} value={filters.provider} onChange={(value) => setFilters((current) => ({ ...current, provider: value }))} />
              <Select aria-label="Kind" placeholder="Kind" allowClear popupMatchSelectWidth={false}
                options={kindOptions} value={filters.kind} onChange={(value) => setFilters((current) => ({ ...current, kind: value }))} />
              <Select aria-label="Source" placeholder="Source" allowClear popupMatchSelectWidth={false}
                options={SOURCE_OPTIONS} value={filters.source} onChange={(value) => setFilters((current) => ({ ...current, source: value }))} />
              <Select aria-label="Verification status" placeholder="Verification" allowClear popupMatchSelectWidth={false}
                options={[{ value: 'verified', label: 'Verified' }, { value: 'unverified', label: 'Unverified' }]}
                value={filters.verification} onChange={(value) => setFilters((current) => ({ ...current, verification: value }))} />
              <Select aria-label="Freshness" placeholder="Freshness" allowClear popupMatchSelectWidth={false}
                options={[{ value: 'current', label: 'Up to date' }, { value: 'stale', label: 'Stale' }]}
                value={filters.freshness} onChange={(value) => setFilters((current) => ({ ...current, freshness: value }))} />
              {/* The two switches stay together: when the bar wraps they move as one group, never leaving one alone in a row. */}
              <span className="pricing-filter-toggles">
                <Space size="small">
                  <Switch aria-label="Used by agents" checked={Boolean(filters.usedByAgents)}
                    onChange={(checked) => setFilters((current) => ({ ...current, usedByAgents: checked || undefined }))} />
                  <span>Used by agents</span>
                </Space>
                <Space size="small">
                  <Switch aria-label="No price" checked={Boolean(filters.noPrice)}
                    onChange={(checked) => setFilters((current) => ({ ...current, noPrice: checked || undefined }))} />
                  <span>No price</span>
                </Space>
              </span>
            </LariFilterBar>
            <Typography.Text type="secondary" role="status">
              {hasFilters
                ? `${formatNumber(filtered.length)} of ${formatNumber(rows.length)} models match the filters.`
                : `${formatNumber(rows.length)} models.`}
            </Typography.Text>
            <LariDataTable
              items={filtered}
              getKey={(row) => row.key}
              columns={columns}
              expandedRow={details}
              pageSize={25}
              newLabel="Add price"
              onNew={canEdit ? () => setDialog({}) : undefined}
              getRowLabel={(row) => `${row.provider} / ${row.modelId}`}
              rowActions={rowActions}
              searchPlaceholder="Search provider or model"
              getSearchText={(row) => `${row.provider} ${row.modelId} ${row.displayName} ${row.kind} ${row.usedByAgents.join(' ')}`}
              emptyState={rows.length === 0 ? (
                <LariEmptyState title="No prices yet">No model has a price. Add a price for a model to start.</LariEmptyState>
              ) : hasFilters ? (
                <LariEmptyState title="No models match the filters">Clear a filter or change the search to see more models.</LariEmptyState>
              ) : undefined}
            />
                </Space>
              </LariAdminCard>
            ),
          },
          {
            id: 'overrides',
            label: 'Overrides',
            count: overrideRows.length,
            children: (
              <LariAdminCard>
                <Space orientation="vertical" size="middle" className="lari-u-max-width-100-percent">
            {!canEdit && (
              <LariAlert tone="info" className="pricing-alert">
                You can read the prices but not change them: overrides apply to every tenant of the host, so they need the "{permissionLabel(TENANTS_MANAGE_PERMISSION)}" permission.
              </LariAlert>
            )}
            <Typography.Text type="secondary" role="status" className="pricing-prose">
              {`${formatNumber(summary.overridden)} ${summary.overridden === 1 ? 'override' : 'overrides'} of yours, ${formatNumber(overrideRows.length - summary.overridden)} from the host configuration (read-only here). Overrides apply to the whole host.`}
            </Typography.Text>
            <LariDataTable
              items={overrideRows}
              getKey={(row) => row.key}
              columns={overrideColumns}
              expandedRow={details}
              pageSize={25}
              newLabel="Add override"
              onNew={canEdit ? () => setDialog({}) : undefined}
              getRowLabel={(row) => `${row.provider} / ${row.modelId}`}
              rowActions={(row) => row.override ? rowActions(row) : []}
              searchPlaceholder="Search provider or model"
              getSearchText={(row) => `${row.provider} ${row.modelId} ${row.displayName} ${row.kind} ${row.override ? overrideAuthor(row.override) : ''} ${row.override?.note ?? ''}`}
              emptyState={(
                <LariEmptyState title="No overrides">
                  Every price comes from the tables. Use Add override, or Override price on the Model prices tab, to set your own.
                </LariEmptyState>
              )}
            />
                </Space>
              </LariAdminCard>
            ),
          },
          {
            id: 'how',
            label: 'How prices are resolved',
            children: (
              <LariAdminCard title="Resolution order">
                <ResolutionExplainer />
              </LariAdminCard>
            ),
          },
        ]}
      />

      {dialog && (
        <PriceOverrideDialog
          row={dialog.row}
          kinds={overview.kinds}
          unitsByKind={overview.unitsByKind}
          modules={modules}
          onError={onError}
          onClose={() => setDialog(null)}
          onSaved={(message) => {
            setDialog(null);
            onNotice(message);
            load().catch((error) => onError(error instanceof Error ? error.message : 'Failed to reload the prices.'));
          }}
        />
      )}
    </div>
  );
}
