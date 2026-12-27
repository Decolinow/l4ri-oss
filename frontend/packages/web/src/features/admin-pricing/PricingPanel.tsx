import { EditOnComputerNotice } from '../admin/EditOnComputerNotice';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Button, Select, Space, Switch, Tag, Tooltip, Typography } from 'antd';
import { EditOutlined, UndoOutlined } from '@ant-design/icons';
import { permissionLabel, TENANTS_MANAGE_PERMISSION } from '../admin/accessControl';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import {
  LariAdminCard,
  LariAlert,
  LariEmptyState,
  LariCopyChip,
  LariFilterBar,
  LariStatusTag,
  LariTabs,
  LariTechnicalDetails,
} from '../../design-system/components';
import { useDelayedVisible } from '../../design-system/components/LariLoader';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import type { LariDataTableColumn } from '../../design-system/components/LariDataTable';
import type { ModuleStatus } from '../../types';
import { useUsdToBrlRate } from '../../utils/reais';
import { PriceOverrideDialog } from './PriceOverrideDialog';
import { EmbeddingPricesSection } from './EmbeddingPricesSection';
import {
  SOURCE_HINTS,
  SOURCE_LABELS,
  UNIT,
  differencePercent,
  filterRows,
  formatDifference,
  shownPrice,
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
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { msg, t, tn } from '../../i18n';
import { useShowTests } from '../../utils/showTests';
import { isTestName } from '../../utils/testData';
import { useTestRows } from '../admin/useTestRows';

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

const sourceOptions = () => (Object.keys(SOURCE_LABELS) as PriceSource[]).map((value) => ({ value, label: t(SOURCE_LABELS[value]) }));

/** The precedence the code implements, written for the person who reads the price table. */
function ResolutionExplainer() {
  return (
    <Space orientation="vertical" size="small" className="pricing-prose">
      <Typography.Text>{t('For each model call the first of these that has a price is used:')}</Typography.Text>
      <ol className="pricing-precedence">
        <li><strong>{t('Override')}</strong>: {t('a price set on this screen. It applies to the whole server, every organization, and replaces the table price completely.')}</li>
        <li><strong>{t('Server config')}</strong> {t('and')} <strong>{t('Provider')}</strong>: {t("the provider's own table, which holds the prices from the server configuration and the live or seeded data of the provider.")}</li>
        <li><strong>{t('Catalog')}</strong>: {t('the public list price bundled with Lari, with the date it was taken.')}</li>
        <li><strong>{t('Unknown')}</strong>: {t('no price anywhere.')}</li>
      </ol>
      <Typography.Text>
        <strong>{t('Unverified')}</strong> {t('means a catalog entry whose price could not be confirmed. It is treated as unknown, never as zero. When no price exists the call still runs, its usage is recorded with an unknown cost, and budgets cannot count it (with the Block policy and a cost budget the call is refused until the model has a price). A new override applies from the next call. Usage already recorded with a cost keeps it; embedding usage recorded with an unknown cost is priced when budgets and analytics are computed.')}
      </Typography.Text>
      <Typography.Text>
        <strong>{t('Image, speech, transcription, video and avatar')}</strong> {t('calls are billed by the unit of the price in force (per image, per 1K characters, per second, minute or hour, per token, plus per request or per input image): an override changes the cost of the next such call recorded in the generation ledger, and the dialog offers only the units a kind can be billed by. A call whose model has no usable price is recorded as unpriced (it shows under Unpriced calls in usage analytics), never as free.')}
      </Typography.Text>
      <Typography.Text>
        {t('Overrides apply to the whole server, not to one organization. "Used by agents" covers the agents of your current organization.')}
      </Typography.Text>
      <LariTechnicalDetails>
        {t('Prices from the server configuration are read from')} <code>Modules:&lt;module&gt;:Pricing</code>.
      </LariTechnicalDetails>
    </Space>
  );
}

/** The three views of the Pricing screen; the address keeps the choice as `?view=`. */
export type PricingViewId = 'prices' | 'overrides' | 'search' | 'how';
export const PRICING_VIEWS: readonly PricingViewId[] = ['prices', 'overrides', 'search', 'how'];
export const isPricingView = (value: string | null | undefined): value is PricingViewId =>
  PRICING_VIEWS.includes(value as PricingViewId);

function priceCell(view: PriceView, unit: string, locale: string, usdToBrl: number | null) {
  const price = view.prices[unit];
  return price === undefined ? '—' : shownPrice(price, view.currency, locale, usdToBrl);
}

/** What a non-token model is billed by: the units its price in force lists (per image, per second, ...). */
function unitsLabel(row: PricingRow): string {
  const units = Object.keys(row.effective.prices).map((unit) => unitLabel(unit).toLowerCase());
  return units.length > 0 ? units.join(', ') : t('No price yet');
}

/** The name of the revert action: the row goes back to the table price it came from. */
function revertLabel(row: PricingRow): string {
  const source = row.table?.source;
  if (source === 'catalog') return t('Revert to catalog price');
  if (source === 'provider') return t('Revert to provider price');
  return t('Revert to table price');
}

/**
 * The single Pricing screen: which price is in force for each model and where it comes from, how prices are
 * resolved, and how to override one. Backed by `/api/admin/pricing/overview` and `/api/admin/pricing/overrides`.
 */
/** After this long the loading state says the prices are slow, so a person does not wait on a blank screen wondering. */
export const SLOW_PRICES_MS = 5000;

/** The shape of the table while the prices load, with a line that says so when they are slow. */
function PricingLoading() {
  const slow = useDelayedVisible(true, SLOW_PRICES_MS);
  return (
    <div className="admin-stack pricing-loading">
      {/* In words from the first frame: the drawing below can take a moment to show on a large catalogue. */}
      {!slow && <Typography.Text type="secondary" aria-hidden="true">{t('Loading prices')}</Typography.Text>}
      <LariPageSkeleton label={t('Loading prices')} rows={6} card />
      {slow ? (
        <Typography.Text type="secondary" role="status" className="pricing-loading__slow">
          {t('Prices are taking longer than usual to load. The table appears as soon as they arrive; you can leave this page and come back.')}
        </Typography.Text>
      ) : null}
    </div>
  );
}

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
  const { locale, formatDate, formatNumber } = useAdminFormatters();
  const usdToBrl = useUsdToBrlRate();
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

  // The first answer opens the table on the models the agents use; later reloads keep the filters the person chose.
  const opened = useRef(false);
  const load = useCallback(async () => {
    const next = await requestJson('/api/admin/pricing/overview') as PricingOverview;
    if (!opened.current) {
      opened.current = true;
      if (next.items.some((row) => row.usedByAgents.length > 0)) setFilters({ usedByAgents: true });
    }
    setOverview(next);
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

  const testRows = useTestRows(overview?.items ?? [], (row) => [row.modelId, row.displayName]);
  // Keyed on the answer and the count, so the derived lists are not rebuilt on every render.
  // "Used by" counts the agents the agents list shows: without the tests while they are hidden.
  const [showTests] = useShowTests();
  const rows = useMemo(
    () => testRows.visible.map((row) => (showTests ? row : { ...row, usedByAgents: row.usedByAgents.filter((name) => !isTestName(name)) })),
    [overview, testRows.visible.length, showTests],
  );
  // Models without a price come first: they are the ones that need attention.
  const filtered = useMemo(
    () => [...filterRows(rows, filters)].sort((a, b) => Number(b.effective.source === 'unknown') - Number(a.effective.source === 'unknown')),
    [rows, filters],
  );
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
      onError(error instanceof Error ? error.message : t('Failed to revert to the table price.'));
      return;
    }
    onNotice(t('{provider} / {model} is back to its table price.', { provider, model: modelId }));
    // The delete succeeded: a failed reload is a stale screen, not a failed revert.
    try {
      await load();
    } catch {
      onError(t('The override was removed, but the prices could not be reloaded. Refresh the page to see the current prices.'));
    }
  }, [load, onError, onNotice, requestJson]);

  /** The secondary prices and notes of a row (media cost, cache write, other units, tiers, the table price an override replaces). */
  const details = useCallback((row: PricingRow) => {
    const items: { label: string; content: React.ReactNode }[] = [];
    // Every row has details (what it is billed by and who uses it), so every row has the same expand control.
    items.push({
      label: t('Billed by'),
      content: isTokenKind(row.kind) ? t('Per 1M tokens') : unitsLabel(row),
    });
    items.push({
      label: t('Used by agents'),
      content: row.usedByAgents.length > 0 ? row.usedByAgents.join(', ') : t('No agent of your current organization'),
    });
    if (!isTokenKind(row.kind)) {
      const preview = mediaPreview(row.kind, row.effective.prices);
      items.push({
        label: t('Media cost preview'),
        content: preview === null
          ? (row.effective.source === 'unknown' ? t('Cost shows as unknown') : t('No unit a {kind} cost uses', { kind: kindLabel(row.kind).toLowerCase() }))
          : `${preview.description}: ${shownPrice(preview.cost, row.effective.currency, locale, usdToBrl)}${row.effective.source === 'override' ? ` ${t('(your override sets this cost)')}` : ''}`,
      });
    }
    if (row.effective.prices[UNIT.cacheWrite] !== undefined) {
      items.push({ label: t('Cache write / 1M tokens'), content: priceCell(row.effective, UNIT.cacheWrite, locale, usdToBrl) });
    }
    const others = otherPrices(row.effective);
    const tiers = row.effective.tiers ?? [];
    if (others.length > 0 || tiers.length > 0) {
      items.push({
        label: t('Other units'),
        content: (
          <ul className="model-pricing-prices" aria-label={t('Other prices of {model}', { model: row.modelId })}>
            {others.map(([unit, price]) => <li key={unit}>{shownPrice(price, row.effective.currency, locale, usdToBrl)} {unitLabel(unit).toLowerCase()}</li>)}
            {tiers.map((tier) => (
              <li key={tier.minimumPromptTokens}>
                {t('From {tokens} prompt tokens: in {input} / out {output}', {
                  tokens: formatNumber(tier.minimumPromptTokens),
                  input: shownPrice(tier.prices[UNIT.input] ?? 0, row.effective.currency, locale, usdToBrl),
                  output: shownPrice(tier.prices[UNIT.output] ?? 0, row.effective.currency, locale, usdToBrl),
                })}
              </li>
            ))}
          </ul>
        ),
      });
    }
    if (row.effective.source === 'override') {
      if (!row.table) {
        items.push({ label: t('Table price (overridden)'), content: t('No table price') });
      } else {
        const percent = differencePercent(row.table, row.effective, undefined, row.kind);
        items.push({
          label: t('Table price (overridden)'),
          content: `${t(SOURCE_LABELS[row.table.source])}: ${row.table.prices[UNIT.output] !== undefined
            ? t('in {input} / out {output}', { input: priceCell(row.table, UNIT.input, locale, usdToBrl), output: priceCell(row.table, UNIT.output, locale, usdToBrl) })
            : t('in {input}', { input: priceCell(row.table, UNIT.input, locale, usdToBrl) })}. ${t('Your price vs table: {difference}', { difference: formatDifference(percent, locale) })}`,
        });
      }
    }
    if (!row.isVerified) {
      items.push({ label: t('Verification'), content: row.unverifiedReason || t('The price could not be confirmed.') });
    }
    if (row.override?.note) items.push({ label: t('Override note'), content: row.override.note });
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
  }, [formatNumber, locale, usdToBrl]);

  const columns = useMemo<LariDataTableColumn<PricingRow>[]>(() => [
    {
      header: t('Model'),
      key: 'model',
      minWidth: 200,
      sortValue: (row) => `${row.provider}/${row.modelId}`,
      render: (row) => (
        <Space orientation="vertical" size={0} className="model-pricing-model">
          <Typography.Text strong className="lari-cell-clamp">{row.displayName}</Typography.Text>
          <Typography.Text type="secondary" code className="lari-cell-clamp">{`${row.provider} / ${row.modelId}`}</Typography.Text>
          <Space size={4} wrap>
            <Tag>{kindLabel(row.kind)}</Tag>
            {row.usedByAgents.length > 0 && (
              <Tooltip title={row.usedByAgents.join(', ')}>
                <LariStatusTag
                  status={tn(row.usedByAgents.length, 'Used by {count} agent, on or off', 'Used by {count} agents, on or off')}
                  tone={row.effective.source === 'unknown' ? 'error' : 'neutral'}
                />
              </Tooltip>
            )}
            {(row.unpricedGenerationCalls ?? 0) > 0 && (
              <Tooltip title={t('Generation calls of the last 90 days that were recorded with an unknown cost because this model has no usable price.')}>
                <LariStatusTag
                  tone="error"
                  status={tn(row.unpricedGenerationCalls ?? 0, '{count} unpriced generation call', '{count} unpriced generation calls', { count: formatNumber(row.unpricedGenerationCalls ?? 0) })}
                />
              </Tooltip>
            )}
          </Space>
        </Space>
      ),
    },
    {
      header: t('Source'),
      key: 'source',
      minWidth: 140,
      sortValue: (row) => t(SOURCE_LABELS[row.effective.source]),
      render: (row) => {
        const source = row.effective.source;
        return (
          <Space orientation="vertical" size={0}>
            <Tooltip title={t(SOURCE_HINTS[source])}>
              <span><LariStatusTag status={SOURCE_LABELS[source]} labels={{ [SOURCE_LABELS[source]]: t(SOURCE_LABELS[source]) }} tone={SOURCE_TONES[source]} /></span>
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
            {source === 'host-config' && row.configKey && <LariCopyChip value={row.configKey} label={t('configuration key')} />}
            {source === 'unknown' && <Typography.Text type="secondary">{t('Cost shows as unknown')}</Typography.Text>}
          </Space>
        );
      },
    },
    { header: t('Input'), key: 'input', kind: 'money', priority: 1, minWidth: 88, sortValue: (row) => row.effective.prices[UNIT.input], render: (row) => priceCell(row.effective, UNIT.input, locale, usdToBrl) },
    { header: t('Output'), key: 'output', kind: 'money', priority: 1, minWidth: 88, sortValue: (row) => row.effective.prices[UNIT.output], render: (row) => priceCell(row.effective, UNIT.output, locale, usdToBrl) },
    { header: t('Cache'), key: 'cacheRead', kind: 'money', minWidth: 88, render: (row) => priceCell(row.effective, UNIT.cacheRead, locale, usdToBrl) },
    {
      header: t('Status'),
      key: 'status',
      minWidth: 120,
      sortValue: (row) => (row.isVerified ? 'verified' : 'unverified'),
      render: (row) => (
        <Space orientation="vertical" size={0}>
          <Space size={4} wrap>
            {row.effective.source === 'unknown' ? (
              // Nothing to verify: a model without a price must not read as checked.
              <LariStatusTag status="NoPrice" labels={{ NoPrice: t('No price') }} tone="warning" />
            ) : row.isVerified ? (
              <LariStatusTag status="Verified" labels={{ Verified: t('Verified') }} tone="success" />
            ) : (
              <Tooltip title={row.unverifiedReason || t('The price could not be confirmed.')}>
                <span><LariStatusTag status="Unverified" labels={{ Unverified: t('Unverified') }} tone="warning" /></span>
              </Tooltip>
            )}
            {row.isStale && (
              <Tooltip title={t('Older than {count} days; the list price may have changed.', { count: overview?.catalog.staleAfterDays ?? 0 })}>
                <LariStatusTag status="Stale" labels={{ Stale: t('Stale') }} tone="warning" />
              </Tooltip>
            )}
          </Space>
          {row.asOf && <Typography.Text type="secondary" className="pricing-source-line">{t('As of {date}', { date: formatDate(row.asOf, 'date') })}</Typography.Text>}
        </Space>
      ),
    },
  ], [formatDate, locale, overview, usdToBrl]);

  const rowActions = useCallback((row: PricingRow) => !canEdit ? [] : [
    {
      key: 'override',
      label: row.override ? t('Edit override') : t('Override price'),
      icon: <EditOutlined aria-hidden />,
      primary: true,
      onClick: () => setDialog({ row }),
    },
    ...(row.override ? [{
      key: 'revert',
      // A quiet inline icon button (not a red menu entry): the row goes back to the list price it came from.
      label: revertLabel(row),
      icon: <UndoOutlined aria-hidden />,
      onClick: () => { void revert(row); },
      confirm: {
        title: t('Revert to the table price?'),
        description: row.table
          ? t('{provider} / {model} goes back to its {source} price. Your override is removed.', { provider: row.override?.provider ?? row.provider, model: row.override?.modelName ?? row.modelId, source: t(SOURCE_LABELS[row.table.source]).toLowerCase() })
          : t('{provider} / {model} goes back to no price (its cost becomes unknown). Your override is removed.', { provider: row.override?.provider ?? row.provider, model: row.override?.modelName ?? row.modelId }),
        okText: revertLabel(row),
      },
    }] : []),
  ], [canEdit, revert]);

  const overrideColumns = useMemo<LariDataTableColumn<PricingRow>[]>(() => {
    const byKey = (key: string) => columns.find((column) => column.key === key)!;
    return [
      byKey('model'),
      {
        header: t('Source'),
        key: 'overrideSource',
        kind: 'status',
        sortValue: (row) => t(SOURCE_LABELS[row.effective.source]),
        render: (row) => (
          <Tooltip title={t(SOURCE_HINTS[row.effective.source])}>
            <span><LariStatusTag status={SOURCE_LABELS[row.effective.source]} labels={{ [SOURCE_LABELS[row.effective.source]]: t(SOURCE_LABELS[row.effective.source]) }} tone={SOURCE_TONES[row.effective.source]} /></span>
          </Tooltip>
        ),
      },
      byKey('input'),
      byKey('output'),
      {
        header: t('Set by'),
        key: 'setBy',
        minWidth: 140,
        sortValue: (row) => (row.override ? overrideAuthor(row.override) : ''),
        render: (row) => row.override ? (
          <Space orientation="vertical" size={0}>
            <span>{overrideAuthor(row.override)}</span>
            <Typography.Text type="secondary" className="pricing-source-line">{formatDate(row.override.updatedAt, 'date')}</Typography.Text>
          </Space>
        ) : <Typography.Text type="secondary">{t('Server configuration')}</Typography.Text>,
      },
      {
        header: t('Why'),
        key: 'why',
        minWidth: 140,
        render: (row) => {
          if (!row.override) return row.configKey ? <LariCopyChip value={row.configKey} label={t('configuration key')} /> : '—';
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

  if (isLoading) return <PricingLoading />;
  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Pricing')} onRetry={loadFailure.retry} />;
  }
  // An answer without prices must not leave the page blank.
  if (!overview) return <LariEmptyState title={t('No prices yet')} action={{ label: t('Retry'), onClick: loadFailure.retry }} />;

  const { catalog } = overview;

  const unpricedCalls = (overview.items ?? []).reduce((sum, row) => sum + (row.unpricedGenerationCalls ?? 0), 0);

  const unpricedCallsText = unpricedCalls > 0
    ? tn(unpricedCalls, '{count} media generation call of the last 90 days has no known cost, so the real total is a little higher.', '{count} media generation calls of the last 90 days have no known cost, so the real total is a little higher.', { count: formatNumber(unpricedCalls) })
    : null;

  // The summary and the notices belong to the model prices (the overview tab); the other tabs carry only what they need.
  const priceNotices = (
    <Space orientation="vertical" size="small" className="pricing-notices">
          {summary.usedWithoutPrice > 0 && (
            <LariAlert tone="warning">
              {`${tn(summary.usedWithoutPrice,
                '{count} model used by your agents has no price: their cost shows as unknown and budgets cannot count it.',
                '{count} models used by your agents have no price: their cost shows as unknown and budgets cannot count it.',
                { count: formatNumber(summary.usedWithoutPrice) })} `}
              <Button type="link" size="small" className="lari-u-padding-0" onClick={() => { setFilters({ usedByAgents: true, noPrice: true }); changeView('prices'); }}>{t('Show them')}</Button>
              {unpricedCallsText && <div>{unpricedCallsText}</div>}
            </LariAlert>
          )}
      <Typography.Text type="secondary" role="status" className="pricing-prose">
        {t('{models} models; {overridden} overridden; {unknown} with no price.', { models: formatNumber(summary.models), overridden: formatNumber(summary.overridden), unknown: formatNumber(summary.unknown) })}
      </Typography.Text>
          {summary.usedWithoutPrice === 0 && unpricedCallsText && <LariAlert tone="warning">{unpricedCallsText}</LariAlert>}
          {catalog.isStale && (
            <LariAlert tone="warning">
              {t('The oldest catalog file is {age} days old, past the {limit}-day limit. Check those prices against the provider, or override them.', { age: formatNumber(catalog.oldestAgeDays), limit: formatNumber(catalog.staleAfterDays) })}
            </LariAlert>
          )}
          {!canEdit && (
            <LariAlert tone="info" className="pricing-alert">
              {t('You can read the prices but not change them: overrides apply to every organization of the server, so they need the "{permission}" permission.', { permission: permissionLabel(TENANTS_MANAGE_PERMISSION) })}
            </LariAlert>
          )}
    </Space>
  );

  return (
    <div className="admin-stack">
      <EditOnComputerNotice />
      <LariTabs
        ariaLabel={t('Pricing views')}
        activeId={view}
        onChange={(id) => changeView(id as PricingViewId)}
        tabs={[
          {
            id: 'prices',
            label: t('Model prices'),
            children: (
              <LariAdminCard>
                <Space orientation="vertical" size="middle" className="lari-u-max-width-100-percent">
            {priceNotices}
            <LariFilterBar density="compact" className="model-pricing-filters pricing-filters">
              <Select aria-label={t('Provider')} placeholder={t('Provider')} allowClear showSearch popupMatchSelectWidth={false}
                options={providerOptions} value={filters.provider} onChange={(value) => setFilters((current) => ({ ...current, provider: value }))} />
              <Select aria-label={t('Kind')} placeholder={t('Kind')} allowClear popupMatchSelectWidth={false}
                options={kindOptions} value={filters.kind} onChange={(value) => setFilters((current) => ({ ...current, kind: value }))} />
              <Select aria-label={t('Source')} placeholder={t('Source')} allowClear popupMatchSelectWidth={false}
                options={sourceOptions()} value={filters.source} onChange={(value) => setFilters((current) => ({ ...current, source: value }))} />
              <Select aria-label={t('Verification status')} placeholder={t('Verification')} allowClear popupMatchSelectWidth={false}
                options={[{ value: 'verified', label: t('Verified') }, { value: 'unverified', label: t('Unverified') }]}
                value={filters.verification} onChange={(value) => setFilters((current) => ({ ...current, verification: value }))} />
              <Select aria-label={t('Freshness')} placeholder={t('Freshness')} allowClear popupMatchSelectWidth={false}
                options={[{ value: 'current', label: t('Up to date') }, { value: 'stale', label: t('Stale') }]}
                value={filters.freshness} onChange={(value) => setFilters((current) => ({ ...current, freshness: value }))} />
              {/* The two switches stay together: when the bar wraps they move as one group, never leaving one alone in a row. */}
              <span className="pricing-filter-toggles">
                {testRows.testSwitch}
                <Space size="small">
                  <Switch aria-label={t('Used by agents')} checked={Boolean(filters.usedByAgents)}
                    onChange={(checked) => setFilters((current) => ({ ...current, usedByAgents: checked || undefined }))} />
                  <span>{t('Used by agents')}</span>
                </Space>
                <Space size="small">
                  <Switch aria-label={t('No price')} checked={Boolean(filters.noPrice)}
                    onChange={(checked) => setFilters((current) => ({ ...current, noPrice: checked || undefined }))} />
                  <span>{t('No price')}</span>
                </Space>
              </span>
            </LariFilterBar>
            <Typography.Text type="secondary" role="status">
              {hasFilters
                ? tn(rows.length, '{shown} of {count} model match the filters.', '{shown} of {count} models match the filters.', { shown: formatNumber(filtered.length), count: formatNumber(rows.length) })
                : tn(rows.length, '{count} model.', '{count} models.', { count: formatNumber(rows.length) })}
            </Typography.Text>
            <Typography.Text type="secondary">{t('Input, output and cache prices are per million words.')}</Typography.Text>
            <LariDataTable
              items={filtered}
              getKey={(row) => row.key}
              columns={columns}
              expandedRow={details}
              pageSize={25}
              newLabel={t('Add price')}
              onNew={canEdit ? () => setDialog({}) : undefined}
              getRowLabel={(row) => `${row.provider} / ${row.modelId}`}
              rowActions={rowActions}
              searchPlaceholder={t('Search provider or model')}
              getSearchText={(row) => `${row.provider} ${row.modelId} ${row.displayName} ${row.kind} ${row.usedByAgents.join(' ')}`}
              emptyState={rows.length === 0 ? (
                <LariEmptyState title={t('No prices yet')}>{t('No model has a price. Add a price for a model to start.')}</LariEmptyState>
              ) : hasFilters ? (
                <LariEmptyState title={t('No models match the filters')}>{t('Clear a filter or change the search to see more models.')}</LariEmptyState>
              ) : undefined}
            />
                </Space>
              </LariAdminCard>
            ),
          },
          {
            id: 'overrides',
            label: t('Overrides'),
            count: overrideRows.length,
            children: (
              <LariAdminCard>
                <Space orientation="vertical" size="middle" className="lari-u-max-width-100-percent">
            {!canEdit && (
              <LariAlert tone="info" className="pricing-alert">
                {t('You can read the prices but not change them: overrides apply to every organization of the server, so they need the "{permission}" permission.', { permission: permissionLabel(TENANTS_MANAGE_PERMISSION) })}
              </LariAlert>
            )}
            <Typography.Text type="secondary" role="status" className="pricing-prose">
              {tn(summary.overridden,
                '{count} override of yours, {host} from the server configuration (read-only here). Overrides apply to the whole server.',
                '{count} overrides of yours, {host} from the server configuration (read-only here). Overrides apply to the whole server.',
                { count: formatNumber(summary.overridden), host: formatNumber(overrideRows.length - summary.overridden) })}
            </Typography.Text>
            <LariDataTable
              items={overrideRows}
              getKey={(row) => row.key}
              columns={overrideColumns}
              expandedRow={details}
              pageSize={25}
              newLabel={t('Add override')}
              onNew={canEdit ? () => setDialog({}) : undefined}
              getRowLabel={(row) => `${row.provider} / ${row.modelId}`}
              rowActions={(row) => row.override ? rowActions(row) : []}
              searchPlaceholder={t('Search provider or model')}
              getSearchText={(row) => `${row.provider} ${row.modelId} ${row.displayName} ${row.kind} ${row.override ? overrideAuthor(row.override) : ''} ${row.override?.note ?? ''}`}
              emptyState={(
                <LariEmptyState title={t('No overrides')}>
                  {t('Every price comes from the tables. Use Add override, or Override price on the Model prices tab, to set your own.')}
                </LariEmptyState>
              )}
            />
                </Space>
              </LariAdminCard>
            ),
          },
          {
            id: 'search',
            label: t('Search price'),
            children: (
              <EmbeddingPricesSection
                models={rows.filter((row) => row.kind === 'embedding').map((row) => ({ provider: row.provider, modelId: row.modelId }))}
                modules={modules}
                canEdit={canEdit}
                onNotice={(message) => { onNotice(message); load().catch(() => undefined); }}
              />
            ),
          },
          {
            id: 'how',
            label: t('How prices are resolved'),
            children: (
              <LariAdminCard title={t('Resolution order')}>
                <ResolutionExplainer />
                <Typography.Paragraph type="secondary" className="pricing-prose">
                  {t(catalog.disclaimer ?? msg('Public list prices as of the stated dates. They may be outdated or differ from an invoice.'))}
                  {` ${t('Token prices are per 1M tokens (Cached is the cached-input price; other prices are under the row arrow). Overrides apply to the whole server, and "Used by agents" covers the agents of your current organization. Catalog as of {date} (oldest file {oldest}, stale after {days} days).', { date: formatDate(catalog.asOf, 'date'), oldest: formatDate(catalog.oldestAsOf, 'date'), days: formatNumber(catalog.staleAfterDays) })}`}
                  {usdToBrl !== null && ` ${t('Reais at {rate} per US$ 1; overrides are typed in the currency of the price.', { rate: formatNumber(usdToBrl) })}`}
                </Typography.Paragraph>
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
            load().catch((error) => onError(error instanceof Error ? error.message : t('Failed to reload the prices.')));
          }}
        />
      )}
    </div>
  );
}
