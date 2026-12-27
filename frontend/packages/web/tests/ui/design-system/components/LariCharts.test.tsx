import React from 'react';
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';

vi.mock('@ant-design/plots', () => {
  const chart = (name: string) => (props: Record<string, unknown>) => (
    <div data-testid={name} data-props={JSON.stringify(props)} />
  );
  return { Line: chart('line'), Column: chart('column'), Area: chart('area'), Bar: chart('bar') };
});

import { LariColumnChart, LariHorizontalBarChart, LariLineChart, LariStackedAreaChart } from '../../../../dist/design-system/components/LariCharts.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/LariThemeProvider.js';
import { lariChartPalette } from '../../../../dist/design-system/tokens/tokens.js';

const data = [{ day: '2026-01-01', value: 3, kind: 'a' }];

async function propsOf(testId: string) {
  const element = await screen.findByTestId(testId);
  return JSON.parse(element.getAttribute('data-props') ?? '{}');
}

afterEach(() => {
  cleanup();
  window.localStorage.clear();
});

describe.each([
  ['dark', 'classicDark', '#b4bbc7'],
  ['light', 'classic', '#59627f'],
] as const)('LariCharts in the %s theme', (mode, plotTheme, secondaryText) => {
  test('line chart takes the theme, readable axis and legend text and the Lari palette', async () => {
    window.localStorage.setItem('lari.theme-mode', mode);
    render(<LariThemeProvider><LariLineChart data={data} xField="day" yField="value" seriesField="kind" /></LariThemeProvider>);

    const props = await propsOf('line');
    expect(props.theme.type).toBe(plotTheme);
    expect(props.theme.view.viewFill).toBe('transparent');
    expect(props.axis.x.labelFill).toBe(secondaryText);
    expect(props.axis.y.labelFillOpacity).toBe(1);
    expect(props.axis.y.labelOpacity).toBe(1);
    expect(props.legend.color.itemLabelFill).toBe(secondaryText);
    expect(props.scale.color.range).toEqual([...lariChartPalette]);
    expect(props.colorField).toBe('kind'); // series get distinct palette colours, not one antv blue
    expect(props.style).toEqual({ lineWidth: 2.5, strokeOpacity: 1 }); // wider than a hairline, no single colour with series
  });

  // One chart per test: the mocked module is imported lazily per chart type.
  test.each([
    ['line', 'stroke', <LariLineChart key="l" data={data} xField="day" yField="value" />],
    ['column', 'fill', <LariColumnChart key="c" data={data} xField="day" yField="value" />],
    ['bar', 'fill', <LariHorizontalBarChart key="b" data={data} xField="day" yField="value" />],
  ] as const)('single-series %s chart uses the first palette colour instead of the antv default', async (testId, styleKey, chart) => {
    window.localStorage.setItem('lari.theme-mode', mode);
    render(<LariThemeProvider>{chart}</LariThemeProvider>);

    expect((await propsOf(testId)).style[styleKey]).toBe(lariChartPalette[0]);
  });

  test('stacked area chart takes the Lari palette for its series', async () => {
    window.localStorage.setItem('lari.theme-mode', mode);
    render(<LariThemeProvider><LariStackedAreaChart data={data} xField="day" yField="value" seriesField="kind" /></LariThemeProvider>);

    expect((await propsOf('area')).scale.color.range).toEqual([...lariChartPalette]);
  });
});

test('charts render with the light theme when no provider is mounted', async () => {
  render(<LariColumnChart data={data} xField="day" yField="value" />);
  expect((await propsOf('column')).theme.type).toBe('classic');
});
