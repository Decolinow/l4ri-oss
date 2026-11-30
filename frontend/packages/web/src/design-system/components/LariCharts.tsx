import React, { lazy, Suspense, useMemo } from 'react';
import { theme as antdTheme } from 'antd';
import { LariLoader } from './LariLoader';
import { useOptionalLariTheme } from '../theme/LariThemeProvider';
import { lariChartPalette } from '../tokens/tokens';

type ChartDatum = Record<string, string | number>;

const LazyLine = lazy(() => import('@ant-design/plots').then(({ Line }) => ({ default: Line })));
const LazyColumn = lazy(() =>
  import('@ant-design/plots').then(({ Column }) => ({ default: Column }))
);
const LazyArea = lazy(() => import('@ant-design/plots').then(({ Area }) => ({ default: Area })));
const LazyBar = lazy(() => import('@ant-design/plots').then(({ Bar }) => ({ default: Bar })));

/** The placeholder keeps the height of a chart (the page loader is 320 px tall and made every chart jump when it arrived). */
function ChartFallback() {
  return <div className="lari-chart-fallback"><LariLoader variant="inline" label="Loading chart…" /></div>;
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
}: {
  data: ChartDatum[];
  xField: string;
  yField: string;
  seriesField?: string;
  height?: number;
}) {
  const chartTheme = useLariChartTheme();
  return (
    <Suspense fallback={<ChartFallback />}>
      <LazyLine
        data={data}
        xField={xField}
        yField={yField}
        seriesField={seriesField}
        colorField={seriesField}
        height={height}
        {...chartTheme}
        {...(seriesField ? {} : { style: { stroke: lariChartPalette[0] } })}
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
}: {
  data: ChartDatum[];
  xField: string;
  yField: string;
  height?: number;
}) {
  const chartTheme = useLariChartTheme();
  return (
    <Suspense fallback={<ChartFallback />}>
      <LazyColumn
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
