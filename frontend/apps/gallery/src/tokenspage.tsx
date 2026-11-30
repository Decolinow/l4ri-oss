import React from 'react';
import { theme, Typography } from 'antd';
import { lariBaseTokens, lariDarkTokens, lariRawTokens } from '@lari-internal/design-system/tokens/tokens';
import { Block } from './common';
import { useLariTheme } from '@lari-internal/design-system/theme';

function lum(hex: string) {
  const m = hex.replace('#', ''); const n = m.length === 3 ? m.split('').map((c) => c + c).join('') : m.slice(0, 6);
  const [r, g, b] = [0, 2, 4].map((i) => parseInt(n.slice(i, i + 2), 16) / 255).map((v) => (v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}
const ratio = (a: string, b: string) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
const isColor = (v: unknown): v is string => typeof v === 'string' && /^#[0-9a-f]{3,8}$/i.test(v);

function Swatch({ name, value }: { name: string; value: string }) {
  return (
    <div className="gallery-token-swatch">
      <svg className="gallery-token-color" viewBox="0 0 150 40" role="img" aria-label={`${name} colour`}>
        <rect width="150" height="40" fill={value} />
      </svg>
      <div className="gallery-token-swatch-label"><b>{name}</b><br />{value}</div>
    </div>
  );
}

export function TokensColors() {
  const { token } = theme.useToken();
  const { mode } = useLariTheme();
  const own = mode === 'dark' ? lariDarkTokens : lariBaseTokens;
  const colorKeys = Object.keys(own).filter((k) => isColor((own as any)[k]));
  const resolvedKeys = ['colorPrimary', 'colorPrimaryHover', 'colorPrimaryActive', 'colorPrimaryBg', 'colorPrimaryBorder', 'colorSuccess', 'colorSuccessBg', 'colorWarning', 'colorWarningBg', 'colorError', 'colorErrorBg', 'colorInfo', 'colorInfoBg', 'colorLink', 'colorText', 'colorTextSecondary', 'colorTextTertiary', 'colorTextQuaternary', 'colorTextDisabled', 'colorTextPlaceholder', 'colorBorder', 'colorBorderSecondary', 'colorSplit', 'colorFill', 'colorFillSecondary', 'colorFillTertiary', 'colorFillQuaternary', 'colorBgLayout', 'colorBgContainer', 'colorBgElevated', 'colorBgSpotlight', 'colorBgMask', 'colorBgContainerDisabled'];
  const pairs: [string, string][] = [['colorText', 'colorBgContainer'], ['colorTextSecondary', 'colorBgContainer'], ['colorTextTertiary', 'colorBgContainer'], ['colorTextQuaternary', 'colorBgContainer'], ['colorTextDisabled', 'colorBgContainer'], ['colorText', 'colorBgLayout'], ['colorTextSecondary', 'colorBgLayout'], ['colorTextTertiary', 'colorBgLayout'], ['colorPrimary', 'colorBgContainer'], ['colorSuccess', 'colorBgContainer'], ['colorWarning', 'colorBgContainer'], ['colorError', 'colorBgContainer'], ['colorInfo', 'colorBgContainer'], ['colorBorder', 'colorBgContainer'], ['colorTextSecondary', 'colorBgElevated']];
  return (
    <>
      <Block title="Lari-defined colour tokens (tokens.ts)" note={`${mode} set: ${colorKeys.length} colours`}>
        <div className="gallery-token-swatch-row">{colorKeys.map((k) => <Swatch key={k} name={k} value={(own as any)[k]} />)}</div>
      </Block>
      <Block title="Resolved antd tokens (after algorithm, incl. derived)" note="theme.useToken()">
        <div className="gallery-token-swatch-grid">{resolvedKeys.map((k) => <Swatch key={k} name={k} value={String((token as any)[k])} />)}</div>
      </Block>
      <Block title="lariRawTokens.brand / ink ramps (theme independent)">
        {(['brand', 'ink'] as const).map((r) => (
          <div key={r} className="gallery-token-swatch-row">
            {Object.entries(lariRawTokens[r]).map(([k, v]) => <Swatch key={r + k} name={`${r}.${k}`} value={v as string} />)}
          </div>
        ))}
      </Block>
      <Block title="Contrast pairs (WCAG ratio, resolved tokens)">
        <table className="gallery-token-contrast-table"><tbody>
          {pairs.map(([f, b]) => {
            const fg = String((token as any)[f]), bg = String((token as any)[b]);
            const r = isColor(fg) && isColor(bg) ? ratio(fg, bg) : NaN;
            return <tr key={f + b}>
              <td className="gallery-token-contrast-name">{f} on {b}</td>
              <td><svg className="gallery-token-contrast-preview" viewBox="0 0 190 36" role="img" aria-label={`${f} on ${b}: sample text`}>
                <rect width="190" height="36" fill={bg} />
                <text x="8" y="24" fontSize="14" fill={fg}>Sample text Aa 123</text>
              </svg></td>
              <td>{isNaN(r) ? 'n/a' : r.toFixed(2)}:1 {r >= 4.5 ? 'AA' : r >= 3 ? 'AA-large only' : 'FAIL'}</td>
            </tr>;
          })}
        </tbody></table>
      </Block>
    </>
  );
}

export function TokensScale() {
  const { token } = theme.useToken();
  const { mode } = useLariTheme();
  const sizes = ['fontSizeSM', 'fontSize', 'fontSizeLG', 'fontSizeXL', 'fontSizeHeading5', 'fontSizeHeading4', 'fontSizeHeading3', 'fontSizeHeading2', 'fontSizeHeading1'];
  const sp = ['marginXXS', 'marginXS', 'marginSM', 'margin', 'marginMD', 'marginLG', 'marginXL', 'marginXXL'];
  const rad = ['borderRadiusXS', 'borderRadiusSM', 'borderRadius', 'borderRadiusLG', 'borderRadiusOuter'];
  const heights = ['controlHeightXS', 'controlHeightSM', 'controlHeight', 'controlHeightLG'];
  return (
    <>
      <Block title="Typography scale" note={`fontFamily: ${token.fontFamily}`}>
        {sizes.map((s) => <div key={s} className="gallery-token-type-row">
          <code className="gallery-token-type-label">{s} = {(token as any)[s]}px</code>
          <span className="gallery-token-type-sample" data-font-token={s}>The quick brown fox jumps over the lazy dog 0123456789</span>
        </div>)}
        <div className="gallery-token-weight-row">{[300, 400, 500, 600, 700].map((w) => <span key={w} className="gallery-token-weight" data-weight={w}>Weight {w}</span>)}</div>
        <div className="gallery-token-meta">lineHeight={String(token.lineHeight)} lineHeightLG={String(token.lineHeightLG)} lineHeightSM={String(token.lineHeightSM)}; monospace: <code>const x = 42;</code></div>
      </Block>
      <Block title="Spacing (margin / padding tokens)">
        {sp.concat(['paddingXXS', 'paddingXS', 'paddingSM', 'padding', 'paddingMD', 'paddingLG', 'paddingXL']).map((s) => <div key={s} className="gallery-token-spacing-row">
          <code className="gallery-token-spacing-label">{s} = {(token as any)[s]}px</code>
          <svg className="gallery-token-spacing-bar" width={(token as any)[s]} height="12" aria-hidden="true"><rect width="100%" height="12" fill={token.colorPrimary} /></svg>
        </div>)}
      </Block>
      <Block title="Radii">
        <div className="gallery-token-radius-row">{rad.map((r) => <div key={r} className="gallery-token-radius-item">
          <svg className="gallery-token-radius-preview" viewBox="0 0 90 60" aria-hidden="true">
            <rect x="1" y="1" width="88" height="58" rx={(token as any)[r]} stroke={token.colorPrimary} strokeWidth="2" fill={token.colorBgContainer} />
          </svg>
          <code>{r}<br />{(token as any)[r]}px</code>
        </div>)}</div>
      </Block>
      <Block title="Shadows">
        <div className="gallery-token-shadow-area" data-theme={mode}>
          {(['boxShadowTertiary', 'boxShadowSecondary', 'boxShadow'] as const).map((s) => <div key={s} className="gallery-token-shadow-card" data-shadow-token={s} data-theme={mode}>
            <code>{s}</code><br /><span className="gallery-token-shadow-value">{String((token as any)[s]).slice(0, 80)}</span>
          </div>)}
        </div>
      </Block>
      <Block title="Control heights / motion / misc">
        {heights.map((h) => <div key={h} className="gallery-token-control-row">
          <code className="gallery-token-control-label">{h}={(token as any)[h]}</code>
          <svg className="gallery-token-control-preview" viewBox="0 0 140 60" aria-hidden="true">
            <rect x="1" y="1" width="138" height={(token as any)[h]} stroke={token.colorBorder} strokeWidth="1" rx={token.borderRadius} fill="none" />
          </svg>
        </div>)}
        <Typography.Text type="secondary" className="gallery-token-caption">motionDurationFast/Mid/Slow = {token.motionDurationFast} / {token.motionDurationMid} / {token.motionDurationSlow}; motionEaseOut = {token.motionEaseOut}; lineWidth={token.lineWidth}; lariRawTokens.sidebarWidth=292px vs Sider width 264 (app layout)</Typography.Text>
      </Block>
    </>
  );
}
