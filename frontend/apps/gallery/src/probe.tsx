import React from 'react';
import { theme } from 'antd';
import { lariBaseTokens, lariDarkTokens, lariRawTokens } from '@lari-internal/design-system/tokens/tokens';

/** Exposes resolved antd tokens + CSS variables to the page for JSON extraction. */
export function TokenProbe() {
  const { token } = theme.useToken();
  React.useEffect(() => {
    (window as any).__resolvedToken = token;
    (window as any).__lariTokens = { base: lariBaseTokens, dark: lariDarkTokens, raw: lariRawTokens };
  });
  return null;
}
