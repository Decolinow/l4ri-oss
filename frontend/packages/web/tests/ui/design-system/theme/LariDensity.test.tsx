import React from 'react';
import { cleanup, render, screen } from '@testing-library/react';
import { theme as antdTheme } from 'antd';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { LariThemeProvider } from '../../../../dist/design-system/theme/LariThemeProvider.js';
import { LariDensity, useLariDensity } from '../../../../dist/design-system/theme/LariDensity.js';
import { createLariThemeConfig } from '../../../../dist/design-system/theme/lariThemeConfig.js';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';

function Probe({ id }: { id: string }) {
  const { token } = antdTheme.useToken();
  const density = useLariDensity();
  return (
    <output data-testid={id}>
      {token.controlHeight}/{token.controlHeightLG}/{token.controlHeightSM}/{density}
    </output>
  );
}

beforeEach(() => window.localStorage.clear());
afterEach(cleanup);

describe('density tokens', () => {
  test('a coarse pointer or a phone window raises every control height to 44, in nested densities too', () => {
    const original = window.matchMedia;
    window.matchMedia = vi.fn((query: string) => ({
      matches: query.includes('pointer: coarse'),
      media: query,
      onchange: null,
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
      addListener: () => undefined,
      removeListener: () => undefined,
      dispatchEvent: () => false,
    }));
    try {
      render(
        <LariThemeProvider>
          <Probe id="outer" />
          <LariDensity density="compact"><Probe id="inner" /></LariDensity>
        </LariThemeProvider>,
      );
      expect(screen.getByTestId('outer').textContent).toBe('44/44/44/comfortable');
      expect(screen.getByTestId('inner').textContent).toBe('44/44/44/compact');
    } finally {
      window.matchMedia = original;
    }
    for (const mode of ['light', 'dark'] as const) {
      const config = createLariThemeConfig(mode, 'compact', true);
      const token = antdTheme.getDesignToken(config);
      expect([token.controlHeight, token.controlHeightSM]).toEqual([44, 44]);
      expect(config.components?.Menu).toMatchObject({ itemHeight: 44 });
      expect(createLariThemeConfig(mode).components?.Menu).toMatchObject({ itemHeight: 38 });
    }
  });

  test('the theme config resolves 40/44/32 comfortable and 32/40/24 compact in both modes', () => {
    for (const mode of ['light', 'dark'] as const) {
      const comfortable = antdTheme.getDesignToken(createLariThemeConfig(mode));
      expect([comfortable.controlHeight, comfortable.controlHeightLG, comfortable.controlHeightSM]).toEqual([40, 44, 32]);
      const compact = antdTheme.getDesignToken(createLariThemeConfig(mode, 'compact'));
      expect([compact.controlHeight, compact.controlHeightSM]).toEqual([32, 24]);
    }
  });

  test('LariThemeProvider is comfortable by default and honours the density prop', () => {
    const { rerender } = render(<LariThemeProvider><Probe id="p" /></LariThemeProvider>);
    expect(screen.getByTestId('p').textContent).toBe('40/44/32/comfortable');
    rerender(<LariThemeProvider density="compact"><Probe id="p" /></LariThemeProvider>);
    expect(screen.getByTestId('p').textContent).toContain('32/');
    expect(screen.getByTestId('p').textContent).toContain('/compact');
  });

  test('a nested LariDensity switches only its subtree and can switch back', () => {
    render(
      <LariThemeProvider>
        <Probe id="outer" />
        <LariDensity density="compact">
          <Probe id="inner" />
          <LariDensity density="comfortable"><Probe id="reset" /></LariDensity>
        </LariDensity>
      </LariThemeProvider>,
    );
    expect(screen.getByTestId('outer').textContent).toBe('40/44/32/comfortable');
    expect(screen.getByTestId('inner').textContent).toBe('32/40/24/compact');
    expect(screen.getByTestId('reset').textContent).toBe('40/44/32/comfortable');
  });

  test('LariDensity defaults to compact and keeps the dark colour theme', () => {
    window.localStorage.setItem('lari.theme-mode', 'dark');
    function Colour() {
      const { token } = antdTheme.useToken();
      return <output data-testid="c">{token.colorBgContainer}|{token.controlHeight}</output>;
    }
    render(<LariThemeProvider><LariDensity><Colour /></LariDensity></LariThemeProvider>);
    expect(screen.getByTestId('c').textContent).toBe('#151a21|32');
  });

  test('LariDataTable density compact applies the compact tokens to its controls', () => {
    function Spy() {
      return <Probe id="table-probe" />;
    }
    render(
      <LariThemeProvider>
        <LariDataTable
          density="compact"
          items={[{ id: '1' }]}
          getKey={(item: { id: string }) => item.id}
          columns={[{ header: 'Spy', render: () => <Spy /> }]}
        />
      </LariThemeProvider>,
    );
    expect(screen.getByTestId('table-probe').textContent).toBe('32/40/24/compact');
  });
});
