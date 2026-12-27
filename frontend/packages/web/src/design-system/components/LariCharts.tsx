import React, { lazy, Suspense, useMemo } from 'react';
import { theme as antdTheme } from 'antd';
import { LariLoader } from './LariLoader';
import { useOptionalLariTheme } from '../theme/LariThemeProvider';
import { lariChartPalette } from '../tokens/tokens';
import { t, getLanguage } from '../../i18n';
import { formatCost } from '../../utils/formatting';
import { showsInReais, useUsdToBrlRate } from '../../utils/reais';

type ChartDatum = Record<string, string | number>;

/** The values, axis and tooltip of a chart of money: reais when there is a rate for dollars, the currency's own symbol otherwise. */
export function chartMoney(data: ChartDatum[], field: string, currency: string | undefined, usdToBrl: number | null) {
  const code = currency?.trim().toUpperCase();
  if (!code) return { data, options: {} };
  const inReais = showsInReais(code, usdToBrl);
  const locale = getLanguage() === 'pt-BR' ? 'pt-BR' : undefined;
  const format = (value: number) => formatCost(Number(value), inReais ? 'BRL' : code, locale);
  return {
    data: inReais ? data.map((point) => ({ ...point, [field]: Number(point[field]) * usdToBrl })) : data,
    options: { format, tooltip: { items: [{ channel: 'y', valueFormatter: format }] } },
  };
}

/** The theme of a chart with its values written as money. */
function useMoneyChart(data: ChartDatum[], field: string, currency: string | undefined) {
  const theme = useLariChartTheme();
  const { data: values, options } = chartMoney(data, field, currency, useUsdToBrlRate());
  if (!('format' in options)) return { data: values, props: theme };
  return { data: values, props: { ...theme, axis: { ...theme.axis, y: { ...theme.axis.y, labelFormatter: options.format } }, tooltip: options.tooltip } };
}

const LazyLine = lazy(() => import('@ant-design/plots').then(({ Line }) => ({ default: Line })));
const LazyColumn = lazy(() =>
  import('@ant-design/plots').then(({ Column }) => ({ default: Column }))
);
const LazyArea = lazy(() => import('@ant-design/plots').then(({ Area }) => ({ default: Area })));
const LazyBar = lazy(() => import('@ant-design/plots').then(({ Bar }) => ({ default: Bar })));

/** The placeholder keeps the height of a chart (the page loader is 320 px tall and made every chart jump when it arrived). */
function ChartFallback() {
  return <div className="lari-chart-fallback"><LariLoader variant="inline" label={t('Loading chart…')} /></div>;
}

/**
 * Chart appearance from the active Lari theme. @ant-design/plots draws to canvas/SVG with its own
 * light or dark palette and none of the antd tokens, so without this the axis and legend text is
 * near-invisible on a dark card and the series use the antv blue/teal/orange defaults. The
 * background stays transparent so the card behind shows through.
 */
function useLariChartTheme() {
  const mode = useOptionalLariTheme()?.mode ?? 'light';
  const { token } = antdTheme.useToken();
  return useMemo(() => {
    const axisStyle = {
      labelFill: token.colorTextSecondary,
      labelFillOpacity: 1,
      labelOpacity: 1, // the classic themes dim axis labels to 0.45
      titleFill: token.colorTextSecondary,
      titleFillOpacity: 1,
      lineStroke: token.colorBorder,
      lineStrokeOpacity: 1,
      tickStroke: token.colorBorder,
      tickStrokeOpacity: 1,
      tickOpacity: 1,
      gridStroke: token.colorBorderSecondary,
      gridStrokeOpacity: 1,
    };
    return {
      theme: {
        type: mode === 'dark' ? 'classicDark' : 'classic',
        view: { viewFill: 'transparent', plotFill: 'transparent', mainFill: 'transparent', contentFill: 'transparent' },
      },
      scale: { color: { range: [...lariChartPalette] } },
      axis: { x: axisStyle, y: axisStyle },
      legend: {
        color: {
          itemLabelFill: token.colorTextSecondary,
          itemLabelFillOpacity: 1,
          titleFill: token.colorTextSecondary,
          titleFillOpacity: 1,
        },
      },
    };
  }, [mode, token]);
}

export function LariLineChart({
  data,
  xField,
  yField,
  seriesField,
  height = 280,
  currency,
}: {
  data: ChartDatum[];
  xField: string;
  yField: string;
  seriesField?: string;
  height?: number;
  /** Set when the values are money: the ISO code they are kept in. */
  currency?: string;
}) {
  const chart = useMoneyChart(data, yField, currency);
  // Chart options, not a DOM style: a lone series takes the first palette colour.
  const lineOptions = { style: { lineWidth: 2.5, strokeOpacity: 1, ...(seriesField ? {} : { stroke: lariChartPalette[0] }) } };
  return (
    <Suspense fallback={<ChartFallback />}>
      <LazyLine
        data={chart.data}
        xField={xField}
        yField={yField}
        seriesField={seriesField}
        colorField={seriesField}
        height={height}
        {...chart.props}
        // A hairline disappears on a dark card.
        {...lineOptions}
      />
    </Suspense>
  );
}

/**
 * Stacked area over time. Used for composition — how a total divides between categories — which a
 * set of separate lines cannot show: the reader has to add the lines up mentally, and that is
 * exactly the comparison a mix chart exists to make immediate.
 */
export function LariStackedAreaChart({
  data,
  xField,
  yField,
  seriesField,
  height = 280,
}: {
  data: ChartDatum[];
  xField: string;
  yField: string;
  seriesField: string;
  height?: number;
}) {
  const chartTheme = useLariChartTheme();
  return (
    <Suspense fallback={<ChartFallback />}>
      <LazyArea
        data={data}
        xField={xField}
        yField={yField}
        seriesField={seriesField}
        colorField={seriesField}
        stack
        height={height}
        {...chartTheme}
      />
    </Suspense>
  );
}

/**
 * Horizontal bars for ranked categories. Horizontal rather than vertical because the labels here
 * are reason codes and masked identifiers — long strings that a vertical axis either truncates or
 * rotates.
 */
export function LariHorizontalBarChart({
  data,
  xField,
  yField,
  height = 280,
}: {
  data: ChartDatum[];
  xField: string;
  yField: string;
  height?: number;
}) {
  const chartTheme = useLariChartTheme();
  return (
    <Suspense fallback={<ChartFallback />}>
      <LazyBar
        data={data}
        xField={xField}
        yField={yField}
        height={height}
        {...chartTheme}
        {...{ style: { fill: lariChartPalette[0] } }}
      />
    </Suspense>
  );
}

export function LariColumnChart({
  data,
  xField,
  yField,
  height = 240,
  currency,
}: {
  data: ChartDatum[];
  xField: string;
  yField: string;
  height?: number;
  /** Set when the values are money: the ISO code they are kept in. */
  currency?: string;
}) {
  const chart = useMoneyChart(data, yField, currency);
  return (
    <Suspense fallback={<ChartFallback />}>
      <LazyColumn
        data={chart.data}
        xField={xField}
        yField={yField}
        height={height}
        {...chart.props}
        {...{ style: { fill: lariChartPalette[0] } }}
      />
    </Suspense>
  );
}
