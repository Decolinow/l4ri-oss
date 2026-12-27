import { readFileSync } from 'node:fs';
import path from 'node:path';
import { theme } from 'antd';
import { describe, expect, test } from 'vitest';
import { createLariThemeConfig } from '../../../../dist/design-system/theme/lariThemeConfig.js';
import { readAppStyles } from '../../../appStyles.mjs';
import {
  lariBaseTokens,
  lariChartPalette,
  lariColorTokens,
  lariDarkColorTokens,
  lariDarkSeedOverrides,
  lariDarkTokens,
  lariPresetTagText,
} from '../../../../dist/design-system/tokens/tokens.js';

/** WCAG 2.x relative-luminance contrast ratio of two #rrggbb colours. */
function contrast(foreground: string, background: string): number {
  const luminance = (hex: string) => {
    const [r, g, b] = [1, 3, 5].map((i) => {
      const channel = parseInt(hex.slice(i, i + 2), 16) / 255;
      return channel <= 0.03928 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
    });
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  };
  const [lighter, darker] = [luminance(foreground), luminance(background)].sort((a, b) => b - a);
  return (lighter + 0.05) / (darker + 0.05);
}

type Resolved = Record<string, string>;
type ComponentTokens = Record<string, Record<string, string>>;

const resolve = (mode: 'light' | 'dark'): Resolved => {
  // cssVar would make antd return `var(--ant-...)` strings; the pure config is what is measured.
  const { cssVar: _cssVar, ...config } = createLariThemeConfig(mode);
  return theme.getDesignToken(config) as unknown as Resolved;
};

const resolved = { light: resolve('light'), dark: resolve('dark') };

/**
 * Text pairs that must reach 4.5:1 (WCAG 1.4.3). Disabled and quaternary text is exempt
 * (inactive controls) and is deliberately absent. Each entry is [text token, background token].
 */
const textPairs: Array<[string, string]> = [
  ['colorText', 'colorBgContainer'],
  ['colorText', 'colorBgLayout'],
  ['colorText', 'colorBgElevated'],
  ['colorTextSecondary', 'colorBgContainer'],
  ['colorTextSecondary', 'colorBgLayout'],
  ['colorTextSecondary', 'colorBgElevated'],
  ['colorTextTertiary', 'colorBgContainer'],
  ['colorTextTertiary', 'colorBgLayout'],
  ['colorTextTertiary', 'colorBgElevated'],
  ['colorTextDescription', 'colorBgContainer'],
  ['colorTextPlaceholder', 'colorBgContainer'],
  ['colorTextPlaceholder', 'colorBgLayout'],
  ['colorLink', 'colorBgContainer'],
  ['colorLink', 'colorBgLayout'],
  ['colorLink', 'colorBgElevated'],
  ['colorLinkHover', 'colorBgContainer'],
  ['colorLinkActive', 'colorBgContainer'],
  ['colorPrimaryText', 'colorBgContainer'],
  ['colorPrimaryText', 'colorBgLayout'],
  ['colorPrimaryText', 'colorBgElevated'],
  ['colorPrimaryText', 'colorPrimaryBg'],
  ['colorPrimaryTextHover', 'colorBgContainer'],
  ['colorPrimaryTextActive', 'colorBgContainer'],
  ['colorErrorText', 'colorBgContainer'],
  ['colorErrorText', 'colorBgLayout'],
  ['colorErrorText', 'colorBgElevated'],
  ['colorErrorText', 'colorErrorBg'],
  ['colorErrorTextHover', 'colorBgContainer'],
  ['colorSuccessText', 'colorBgContainer'],
  ['colorSuccessText', 'colorBgLayout'],
  ['colorSuccessText', 'colorSuccessBg'],
  ['colorWarningText', 'colorBgContainer'],
  ['colorWarningText', 'colorBgLayout'],
  ['colorWarningText', 'colorWarningBg'],
  ['colorInfoText', 'colorBgContainer'],
  ['colorInfoText', 'colorInfoBg'],
  // Selected navigation item and other primary-tinted rows.
  ['colorText', 'colorPrimaryBg'],
  ['colorTextSecondary', 'colorPrimaryBg'],
  ['colorTextTertiary', 'colorPrimaryBg'],
  ['colorLink', 'colorPrimaryBg'],
  // Status text on the elevated surfaces (dropdowns, modals, drawers).
  ['colorSuccessText', 'colorBgElevated'],
  ['colorWarningText', 'colorBgElevated'],
  ['colorInfoText', 'colorBgElevated'],
];

describe.each(['light', 'dark'] as const)('%s theme text contrast', (mode) => {
  const tokens = resolved[mode];

  test.each(textPairs)('%s on %s reaches 4.5:1', (foreground, background) => {
    const ratio = contrast(tokens[foreground], tokens[background]);
    expect(ratio, `${foreground} ${tokens[foreground]} on ${background} ${tokens[background]}`).toBeGreaterThanOrEqual(4.5);
  });

  test('labels on solid fills reach 4.5:1', () => {
    expect(contrast('#ffffff', tokens.colorPrimary)).toBeGreaterThanOrEqual(4.5);
    // The dark theme uses a text-safe light red, so its solid danger button takes a dark label
    // (Button.dangerColor); the badge keeps a white label on a darker red.
    const config = createLariThemeConfig(mode).components as ComponentTokens;
    const dangerLabel = config.Button.dangerColor ?? '#ffffff';
    expect(contrast(dangerLabel, tokens.colorError)).toBeGreaterThanOrEqual(4.5);
    if (mode === 'dark') {
      expect(contrast('#ffffff', config.Badge.colorError)).toBeGreaterThanOrEqual(4.5);
      expect(contrast('#ffffff', config.Avatar.colorTextPlaceholder)).toBeGreaterThanOrEqual(4.5);
    }
  });

  test('every preset tag label reaches 4.5:1 on its tint, with the Lari overrides applied', () => {
    const overrides = lariPresetTagText[mode] as Record<string, string>;
    const presets = ['blue', 'purple', 'cyan', 'green', 'magenta', 'pink', 'red', 'orange', 'yellow', 'volcano', 'geekblue', 'gold', 'lime'];
    for (const preset of presets) {
      const label = overrides[preset] ?? tokens[`${preset}7`];
      expect(contrast(label, tokens[`${preset}1`]), `${mode} ${preset} ${label} on ${tokens[`${preset}1`]}`).toBeGreaterThanOrEqual(4.5);
    }
  });
});

/** Alpha-blends `#rrggbb` or `rgba(...)` over an opaque `#rrggbb` background. */
function blend(foreground: string, background: string): string {
  const rgba = foreground.match(/rgba?\(([^)]+)\)/);
  if (!rgba) return foreground;
  const [r, g, b, a = '1'] = rgba[1].split(',').map((part) => parseFloat(part));
  const base = [1, 3, 5].map((i) => parseInt(background.slice(i, i + 2), 16));
  return `#${[r, g, b].map((channel, i) => Math.round(channel * Number(a) + base[i] * (1 - Number(a))).toString(16).padStart(2, '0')).join('')}`;
}

describe.each(['light', 'dark'] as const)('%s theme shell surfaces', (mode) => {
  const tokens = resolved[mode];

  test('body and secondary text stay at 4.5:1 on the menu hover fill', () => {
    for (const fill of [tokens.colorBgTextHover]) {
      const surface = blend(fill, tokens.colorBgContainer);
      for (const text of [tokens.colorText, tokens.colorTextSecondary]) {
        expect(contrast(text, surface), `${text} on ${fill} over the card surface`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  test('the primary label colour reaches 3:1 as a focus ring against the card and the page', () => {
    for (const background of [tokens.colorBgContainer, tokens.colorBgLayout]) {
      expect(contrast(tokens.colorPrimaryText, background)).toBeGreaterThanOrEqual(3);
    }
  });

  // antd draws every focus ring in colorPrimaryBorder. The light value is a pale tint that also paints selected-card borders
  // (1.4:1), so only the dark ring, which measured 2.2:1, is raised here.
  test.runIf(mode === 'dark')('the focus ring that antd draws (colorPrimaryBorder) reaches 3:1 on the page, the card and the elevated surface', () => {
    for (const background of [tokens.colorBgContainer, tokens.colorBgLayout, tokens.colorBgElevated]) {
      expect(contrast(tokens.colorPrimaryBorder, background), `${tokens.colorPrimaryBorder} on ${background}`).toBeGreaterThanOrEqual(3);
    }
  });

  test('links and their hover and active steps reach 4.5:1 on every surface', () => {
    for (const background of [tokens.colorBgContainer, tokens.colorBgLayout, tokens.colorBgElevated]) {
      for (const link of [tokens.colorLink, tokens.colorLinkHover, tokens.colorLinkActive]) {
        expect(contrast(link, background), `${link} on ${background}`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  test('the borders separate the layers: page, card and elevated surfaces are distinct and ordered', () => {
    expect(contrast(tokens.colorBorder, tokens.colorBgContainer)).toBeGreaterThanOrEqual(1.25);
    expect(contrast(tokens.colorBorderSecondary, tokens.colorBgContainer)).toBeGreaterThanOrEqual(1.1);
    if (mode === 'dark') {
      const luminance = (hex: string) => contrast(hex, '#000000');
      expect(luminance(tokens.colorBgLayout)).toBeLessThan(luminance(tokens.colorBgContainer));
      expect(luminance(tokens.colorBgContainer)).toBeLessThan(luminance(tokens.colorBgElevated));
    }
  });
});

describe('palette decisions', () => {
  test('both themes share one violet primary: the seed is rendered, not shifted by the algorithm', () => {
    expect(lariDarkSeedOverrides.colorPrimary).toBe('#6957ef');
    expect(resolved.dark.colorPrimary).toBe('#6957ef');
    expect(resolved.dark.colorPrimary).toBe(resolved.light.colorPrimary);
    expect(resolved.dark.colorPrimaryHover).toBe('#6c5af0');
  });

  test('links are violet in both themes (a lighter violet in dark), not the cyan info colour', () => {
    expect(resolved.light.colorLink).toBe('#5846db');
    expect(resolved.dark.colorLink).toBe('#b9b0ff');
  });

  test('violet text and the primary fill keep their contrast in dark', () => {
    expect(contrast('#ffffff', resolved.dark.colorPrimary)).toBeGreaterThanOrEqual(4.5);
    expect(contrast(resolved.dark.colorPrimaryText, resolved.dark.colorBgContainer)).toBeGreaterThanOrEqual(7);
    expect(contrast(resolved.dark.colorPrimaryText, resolved.dark.colorPrimaryBg)).toBeGreaterThanOrEqual(7);
  });

  test('computed values from the refinement card', () => {
    expect(resolved.light.colorTextTertiary).toBe('#646c86');
    expect(resolved.light.colorErrorText).toBe('#c93a50');
    expect(resolved.light.colorWarningText).toBe('#9a6410');
    expect(resolved.light.colorSuccessText).toBe('#187a58');
  });

  test('the dark set redefines every colour the light set defines', () => {
    const missing = Object.keys(lariColorTokens).filter((key) => !(key in lariDarkColorTokens));
    expect(missing).toEqual([]);
    expect(lariDarkTokens.colorPrimary).toBe(lariBaseTokens.colorPrimary); // one violet brand primary in both themes
  });

  test('the ghost default button takes the theme text colour instead of the surface colour', () => {
    for (const mode of ['light', 'dark'] as const) {
      const config = createLariThemeConfig(mode).components as ComponentTokens;
      expect(config.Button.defaultGhostColor).toBe(resolved[mode].colorText);
      expect(contrast(config.Button.defaultGhostColor, resolved[mode].colorBgLayout)).toBeGreaterThanOrEqual(4.5);
    }
  });

  test('chart series colours are at least 3:1 on both light and dark surfaces', () => {
    expect(lariChartPalette).toHaveLength(8);
    for (const colour of lariChartPalette) {
      for (const background of ['#ffffff', '#f6f7fb', '#151a21', '#1d232c']) {
        expect(contrast(colour, background), `${colour} on ${background}`).toBeGreaterThanOrEqual(3);
      }
    }
  });

  test('App.css applies the preset tag label colours from the token table', () => {
    const css = readAppStyles('src').replace(/\r\n/g, '\n');
    for (const mode of ['light', 'dark'] as const) {
      for (const [preset, colour] of Object.entries(lariPresetTagText[mode])) {
        expect(css).toContain(`html[data-lari-theme='${mode}'] .ant-tag-${preset} { --ant-${preset}-7: ${colour}; }`);
      }
    }
  });
});
