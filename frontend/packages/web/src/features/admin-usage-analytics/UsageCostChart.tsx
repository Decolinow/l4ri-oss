import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { lariChartPalette } from '../../design-system/tokens/tokens';
import type { UsageAnalyticsReport } from '../../types';
import { buildCostSeries, niceTicks, type CostPoint } from './usageBreakdown';
import { formatDisplayCostExact } from '../../utils/formatting';
import { formatAxisCost, formatUsageCost } from './usageCost';
import { showsInReais, useUsdToBrlRate } from '../../utils/reais';
import { t, tn } from '../../i18n';

type DailyBucket = UsageAnalyticsReport['dailyBuckets'][number];

/** The size the plot is drawn at before it is measured (a test environment has no layout). */
const FALLBACK_SIZE = { width: 640, height: 300 };
const MARGIN = { top: 12, right: 12, bottom: 30, left: 12 };
const AXIS_LABEL_PADDING = 10;
const AXIS_CHAR_WIDTH = 7;
const MAX_BAR_WIDTH = 40;
/** The first colour of the chart palette: at least 3:1 against the light and the dark cards. */
const CHART_COLOR = lariChartPalette[0];
const MIN_LABEL_SPACING = 64;
const TOOLTIP = { minWidth: 176, lineHeight: 17, padding: 10, charWidth: 6.6 };

/**
 * The width and height of an element, kept current with a ResizeObserver. The element is tracked through a callback ref, so a plot
 * that unmounts (a skeleton while a range loads, an empty range) and mounts again is measured again. Without layout the fallback
 * size is used.
 */
function useElementSize<T extends HTMLElement>() {
  const [node, ref] = useState<T | null>(null);
  const [size, setSize] = useState(FALLBACK_SIZE);
  useEffect(() => {
    if (!node || typeof ResizeObserver === 'undefined') return undefined;
    const apply = () => {
      const { width, height } = node.getBoundingClientRect();
      if (width > 0 && height > 0) setSize((previous) => (Math.round(previous.width) === Math.round(width) && Math.round(previous.height) === Math.round(height) ? previous : { width, height }));
    };
    apply();
    const observer = new ResizeObserver(apply);
    observer.observe(node);
    return () => observer.disconnect();
  }, [node]);
  return [ref, size] as const;
}

/** The placeholder shown while a new range loads: the same fixed height as the chart, so nothing jumps. */
export function UsageCostChartSkeleton() {
  return <div className="usage-chart__skeleton" role="status" aria-label={t('Loading the cost chart')} data-testid="usage-chart-skeleton" />;
}

/**
 * The cost over the selected range as bars with a value axis, a day (or week) axis, an average line, a legend and a tooltip. The
 * plot has a fixed height (set by the stylesheet) and takes its width from its card, so it never grows the page; a range of more
 * than 45 days is summed per week, a day with no usage is a zero bar (nothing is drawn) so the time axis is continuous, a single
 * point is one bar of normal width, and a range with no cost says so instead of drawing an empty frame. Colours come from the
 * stylesheet and follow the light and dark theme. The tooltip is part of the SVG (the package forbids inline styles) and
 * follows the pointer; the arrow keys move it for keyboard users.
 */
export function UsageCostChart({
  buckets: storedBuckets,
  currency: storedCurrency,
  since,
  until,
  loading = false,
}: {
  buckets: DailyBucket[];
  currency: string | null | undefined;
  since?: string | null;
  until?: string | null;
  loading?: boolean;
}) {
  const { formatDate, formatNumber, locale } = useAdminFormatters();
  const [plotRef, size] = useElementSize<HTMLDivElement>();
  const [active, setActive] = useState<number | null>(null);
  // Money is kept in dollars and drawn in reais when there is a rate; the dollars stay in the tooltips.
  const usdToBrl = useUsdToBrlRate();
  const reais = showsInReais(storedCurrency, usdToBrl) ? usdToBrl : null;
  const currency = reais === null ? storedCurrency : 'BRL';
  const buckets = useMemo(() => (reais === null ? storedBuckets : storedBuckets.map((bucket) => ({ ...bucket, totalCost: bucket.totalCost * reais }))), [storedBuckets, reais]);

  const { points, granularity } = useMemo(() => buildCostSeries(buckets, { since, until }), [buckets, since, until]);
  const maxCost = Math.max(0, ...points.map((point) => point.cost));
  const totalCost = points.reduce((sum, point) => sum + point.cost, 0);
  const ticks = useMemo(() => niceTicks(maxCost), [maxCost]);
  const top = ticks[ticks.length - 1];
  const step = ticks.length > 1 ? ticks[1] - ticks[0] : 1;
  const money = useCallback((amount: number) => formatUsageCost(amount, currency, locale), [currency, locale]);
  // The hover shows the exact figure; the totals around the plot are the two-decimal summary.
  const exactMoney = useCallback((amount: number) => formatDisplayCostExact(amount, currency), [currency]);
  const axis = useCallback((amount: number) => formatAxisCost(amount, step, currency, locale), [currency, locale, step]);

  useEffect(() => { setActive(null); }, [points]);

  if (loading) return <UsageCostChartSkeleton />;
  if (points.length === 0) return <p className="empty-state">{t('No usage data in this range.')}</p>;

  const weekly = granularity === 'week';
  const dayLabel = (date: string, withYear = false) => formatDate(`${date}T00:00:00Z`, 'date', 'UTC', withYear ? { year: 'numeric', month: 'short', day: 'numeric' } : { month: 'short', day: 'numeric' }) || date;
  const describe = (point: CostPoint) => (point.date === point.endDate
    ? dayLabel(point.date, true)
    : t('{from} to {to}', { from: dayLabel(point.date), to: dayLabel(point.endDate, true) }));

  const labelWidth = Math.max(...ticks.map((tick) => axis(tick).length)) * AXIS_CHAR_WIDTH + AXIS_LABEL_PADDING;
  const left = Math.max(MARGIN.left, labelWidth + 8);
  const plotWidth = Math.max(40, size.width - left - MARGIN.right);
  const plotHeight = Math.max(40, size.height - MARGIN.top - MARGIN.bottom);
  const band = plotWidth / points.length;
  const barWidth = Math.max(3, Math.min(MAX_BAR_WIDTH, band * 0.7));
  const yOf = (value: number) => MARGIN.top + plotHeight * (1 - Math.min(1, value / top));
  const xOf = (index: number) => left + index * band + (band - barWidth) / 2;
  const average = points.length > 1 && totalCost > 0 ? totalCost / points.length : null;
  const empty = totalCost <= 0;

  const labelEvery = Math.max(1, Math.ceil(MIN_LABEL_SPACING / band));
  const activePoint = active === null ? null : points[active];

  const indexAt = (clientX: number, element: SVGSVGElement) => {
    const rect = element.getBoundingClientRect();
    const scale = rect.width > 0 ? size.width / rect.width : 1;
    const x = (clientX - rect.left) * scale - left;
    return Math.min(points.length - 1, Math.max(0, Math.floor(x / band)));
  };

  const onKeyDown = (event: React.KeyboardEvent<SVGSVGElement>) => {
    const last = points.length - 1;
    const next: Record<string, number> = {
      ArrowRight: active === null ? 0 : Math.min(last, active + 1),
      ArrowLeft: active === null ? last : Math.max(0, active - 1),
      Home: 0,
      End: last,
    };
    if (event.key === 'Escape') { setActive(null); return; }
    if (event.key in next) {
      event.preventDefault();
      setActive(next[event.key]);
    }
  };

  const tooltipLines = activePoint
    ? [
        { label: describe(activePoint), value: '' },
        { label: t('Cost'), value: exactMoney(activePoint.cost) },
        ...(reais === null ? [] : [{ label: 'US$', value: formatDisplayCostExact(activePoint.cost / reais, 'USD') }]),
        { label: t('Tokens'), value: formatNumber(activePoint.tokens) },
        { label: t('Sessions'), value: formatNumber(activePoint.sessions) },
      ]
    : [];
  // The box grows with its longest line (a week range in another language is longer), within the plot.
  const tooltipWidth = Math.min(
    Math.max(40, size.width - left - MARGIN.right),
    Math.max(TOOLTIP.minWidth, ...tooltipLines.map((line) => (line.label.length + (line.value ? line.value.length + 4 : 0)) * TOOLTIP.charWidth + TOOLTIP.padding * 2)),
  );
  const tooltipHeight = tooltipLines.length * TOOLTIP.lineHeight + TOOLTIP.padding * 2 - 4;
  let tooltipX = 0;
  if (active !== null) {
    const barCenter = xOf(active) + barWidth / 2;
    tooltipX = barCenter < size.width / 2 ? barCenter + barWidth / 2 + 8 : barCenter - barWidth / 2 - 8 - tooltipWidth;
    tooltipX = Math.max(left, Math.min(size.width - MARGIN.right - tooltipWidth, tooltipX));
  }

  return (
    <figure className="usage-chart" aria-label={weekly ? t('Estimated cost per week') : t('Estimated cost per day')}>
      <figcaption className="usage-chart__legend">
        <ul className="usage-chart__legend-items">
          <li><svg className="usage-chart__swatch" viewBox="0 0 12 12" aria-hidden="true" focusable="false"><rect className="usage-chart__swatch-bar" fill={CHART_COLOR} x="1" y="1" width="10" height="10" rx="2" /></svg>{weekly ? t('Cost per week') : t('Cost per day')}</li>
          {average !== null && (
            <li><svg className="usage-chart__swatch" viewBox="0 0 12 12" aria-hidden="true" focusable="false"><line className="usage-chart__swatch-average" x1="0" y1="6" x2="12" y2="6" /></svg>{t('Average {amount}', { amount: money(average) })}</li>
          )}
        </ul>
        <span className="usage-chart__total" title={reais === null ? undefined : formatDisplayCostExact(totalCost / reais, 'USD')}>{weekly
          ? tn(points.length, '{amount} in {count} week', '{amount} in {count} weeks', { amount: money(totalCost), count: formatNumber(points.length) })
          : tn(points.length, '{amount} in {count} day', '{amount} in {count} days', { amount: money(totalCost), count: formatNumber(points.length) })}</span>
      </figcaption>

      <div className="usage-chart__plot" ref={plotRef}>
        <svg
          className="usage-chart__svg"
          width={size.width}
          height={size.height}
          viewBox={`0 0 ${size.width} ${size.height}`}
          role="group"
          aria-label={weekly
            ? t('Estimated cost per week. Use the left and right arrow keys to read each week.')
            : t('Estimated cost per day. Use the left and right arrow keys to read each day.')}
          tabIndex={0}
          onPointerMove={(event) => setActive(indexAt(event.clientX, event.currentTarget))}
          onPointerLeave={() => setActive(null)}
          onBlur={() => setActive(null)}
          onKeyDown={onKeyDown}
        >
          {ticks.map((tick) => (
            <g key={tick}>
              <line className={tick === 0 ? 'usage-chart__baseline' : 'usage-chart__grid'} x1={left} x2={left + plotWidth} y1={yOf(tick)} y2={yOf(tick)} />
              <text className="usage-chart__tick" x={left - 8} y={yOf(tick)} textAnchor="end" dominantBaseline="middle">{axis(tick)}</text>
            </g>
          ))}

          {points.map((point, index) => {
            if (point.cost <= 0) return null;
            const y = yOf(point.cost);
            const height = Math.max(2, MARGIN.top + plotHeight - y);
            return (
              <rect
                key={point.date}
                className={index === active ? 'usage-chart__bar usage-chart__bar--active' : 'usage-chart__bar'}
                fill={CHART_COLOR}
                x={xOf(index)}
                y={MARGIN.top + plotHeight - height}
                width={barWidth}
                height={height}
                rx={Math.min(3, barWidth / 2)}
              />
            );
          })}

          {average !== null && <line className="usage-chart__average" x1={left} x2={left + plotWidth} y1={yOf(average)} y2={yOf(average)} />}

          {points.map((point, index) => (index % labelEvery === 0 ? (
            <text key={point.date} className="usage-chart__tick" x={left + index * band + band / 2} y={MARGIN.top + plotHeight + 18} textAnchor="middle">{dayLabel(point.date)}</text>
          ) : null))}

          {empty && <text className="usage-chart__empty" x={left + plotWidth / 2} y={MARGIN.top + plotHeight / 2} textAnchor="middle">{t('No cost recorded in this range')}</text>}

          {active !== null && (
            <g className="usage-chart__cursor" pointerEvents="none">
              <line className="usage-chart__crosshair" x1={xOf(active) + barWidth / 2} x2={xOf(active) + barWidth / 2} y1={MARGIN.top} y2={MARGIN.top + plotHeight} />
              <g transform={`translate(${tooltipX} ${MARGIN.top + 4})`} data-testid="usage-chart-tooltip">
                <rect className="usage-chart__tooltip-box" width={tooltipWidth} height={tooltipHeight} rx="6" />
                {tooltipLines.map((line, index) => (
                  <g key={line.label}>
                    <text className={index === 0 ? 'usage-chart__tooltip-title' : 'usage-chart__tooltip-label'} x={TOOLTIP.padding} y={TOOLTIP.padding + 8 + index * TOOLTIP.lineHeight}>{line.label}</text>
                    {line.value && <text className="usage-chart__tooltip-value" x={tooltipWidth - TOOLTIP.padding} y={TOOLTIP.padding + 8 + index * TOOLTIP.lineHeight} textAnchor="end">{line.value}</text>}
                  </g>
                ))}
              </g>
            </g>
          )}
        </svg>
      </div>
      <p className="sr-only" role="status">
        {activePoint ? t('{period}: {cost}, {tokens} tokens, {sessions} sessions', { period: describe(activePoint), cost: exactMoney(activePoint.cost), tokens: formatNumber(activePoint.tokens), sessions: formatNumber(activePoint.sessions) }) : ''}
      </p>
    </figure>
  );
}
