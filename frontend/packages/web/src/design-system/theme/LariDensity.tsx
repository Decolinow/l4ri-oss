import React, { createContext, useContext, useMemo } from 'react';
import { ConfigProvider } from 'antd';
import { lariControlTokens } from '../tokens/tokens';
import type { LariDensityName } from '../tokens/tokens';

export type LariDensityValue = LariDensityName;

const LariDensityContext = createContext<LariDensityValue>('comfortable');

/** The control density in effect for the calling subtree. */
export function useLariDensity(): LariDensityValue {
  return useContext(LariDensityContext);
}

/** Internal: lets `LariThemeProvider` publish its `density` prop to descendants. */
export const LariDensityContextProvider = LariDensityContext.Provider;

export interface LariDensityProps {
  /** `compact` gives controls 32 px (small 24 px); `comfortable` restores 40 px (small 32 px). */
  density?: LariDensityValue;
  children: React.ReactNode;
}

/**
 * Switches the control height of every antd control in its subtree. Use it around dense
 * screens (tables, filter bars); forms stay comfortable. It nests inside `LariThemeProvider`
 * and keeps the active colour theme.
 */
export function LariDensity({ density = 'compact', children }: LariDensityProps) {
  const theme = useMemo(() => ({
    token: { ...lariControlTokens[density] },
    cssVar: { key: `lari-density-${density}` },
  }), [density]);

  return (
    <LariDensityContext.Provider value={density}>
      <ConfigProvider theme={theme}>
        {children}
      </ConfigProvider>
    </LariDensityContext.Provider>
  );
}
