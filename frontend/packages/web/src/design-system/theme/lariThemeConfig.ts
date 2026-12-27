import { theme as antdTheme } from 'antd';
import type { ThemeConfig } from 'antd';
import type { AliasToken, MapToken, SeedToken } from 'antd/es/theme/interface';
import { lariBaseTokens, lariControlTokens, lariDarkSeedOverrides, lariDarkTokens, lariTouchControlTokens } from '../tokens/tokens';
import type { LariDensityName } from '../tokens/tokens';

export type LariThemeMode = 'light' | 'dark';
export type LariDensity = LariDensityName;

/**
 * antd's dark algorithm re-derives `colorPrimary` (and the semantic seeds) from the seed it is
 * given, so `token.colorPrimary` never reaches the rendered primary button: `#3e63dd` came out as
 * `#3857bf`. An algorithm that runs after it can pin the mapped values. It is the only antd
 * supported place to do so; everything else is an ordinary alias-token override.
 */
const pinDarkSeeds = (_seed: SeedToken, mapToken?: MapToken): MapToken =>
  ({ ...mapToken, ...lariDarkSeedOverrides }) as MapToken;

/**
 * Component-level overrides for roles antd resolves from the primary or the surface colour in
 * a way that fails contrast:
 *  - Menu: the selected item text was the primary fill colour (2.1:1 on the dark selection tint);
 *    the item geometry and transparent backgrounds make the sidebar navigation one consistent list.
 *  - Button ghost: the default ghost button is white-on-transparent in light mode and
 *    surface-on-surface in dark mode (1.07:1); it is meant for dark hero surfaces, which the
 *    product does not have, so it takes the text and border colours of the theme.
 *  - Tag (light): status tags label with the status fill colour, which is below 4.5:1 on the tint.
 *  - Dark: solid danger buttons put a dark label on the light-red fill; count badges and avatars
 *    keep a white label on a darker fill; spinner text and the selected tab use the primary text colour.
 *  - Form (light): validation text uses the status seed colours, which are below 4.5:1.
 */
function componentTokens(mode: LariThemeMode): ThemeConfig['components'] {
  const tokens = (mode === 'dark' ? lariDarkTokens : lariBaseTokens) as Partial<AliasToken>;
  const selected = tokens.colorPrimaryText as string;
  const common = {
    // The empty-table placeholder is information, not an inactive control, but antd paints it
    // with the disabled text colour.
    Table: { colorTextDisabled: tokens.colorTextTertiary as string },
    Tabs: {
      itemSelectedColor: selected,
      itemHoverColor: tokens.colorPrimaryTextHover as string,
      itemActiveColor: tokens.colorPrimaryTextActive as string,
    },
    Segmented: {
      itemSelectedBg: (tokens.colorPrimaryBg ?? '#eae7fd') as string,
      itemSelectedColor: selected,
    },
    Menu: {
      itemSelectedColor: selected,
      subMenuItemSelectedColor: selected,
      horizontalItemSelectedColor: selected,
      // Navigation geometry: one item height, one radius, a 16px icon with a 10px gap, and no
      // transparent-vs-surface mismatch between the menu, its submenus and the sidebar behind them.
      itemBg: 'transparent',
      subMenuItemBg: 'transparent',
      itemHeight: 38,
      itemMarginBlock: 2,
      itemMarginInline: 0,
      itemPaddingInline: 12,
      itemBorderRadius: 8,
      iconSize: 16,
      collapsedIconSize: 16,
      iconMarginInlineEnd: 10,
      groupTitleFontSize: 12,
      activeBarBorderWidth: 0,
    },
    Button: {
      defaultGhostColor: tokens.colorText as string,
      defaultGhostBorderColor: tokens.colorBorder as string,
    },
  };
  if (mode === 'dark') {
    return {
      ...common,
      // Solid danger buttons keep the text-safe light red and take a dark label.
      Button: { ...common.Button, dangerColor: tokens.colorBgLayout as string },
      // White labels on a fill: the count badge needs the darker red, the avatar a darker grey.
      Badge: { colorError: '#c64044' },
      Avatar: { colorTextPlaceholder: '#6b717b' },
      Spin: { colorPrimary: selected },
    };
  }
  return {
    ...common,
    Tag: {
      colorSuccess: tokens.colorSuccessText as string,
      colorWarning: tokens.colorWarningText as string,
      colorInfo: tokens.colorInfoText as string,
    },
    Form: {
      colorSuccess: tokens.colorSuccessText as string,
      colorWarning: tokens.colorWarningText as string,
    },
  };
}

/**
 * Component tokens that do not follow the control heights on touch. The date picker derives its cells from the small
 * height (seven 66 px columns would not fit 375 px), and the menu item height is fixed above.
 */
const touchComponentTokens = {
  DatePicker: { cellWidth: lariTouchControlTokens.controlHeight, cellHeight: lariTouchControlTokens.controlHeight },
  Menu: { itemHeight: lariTouchControlTokens.controlHeight },
};

/** The antd `theme` prop for a mode. Pure, so tests can resolve it with `theme.getDesignToken`. */
export function createLariThemeConfig(mode: LariThemeMode, density: LariDensity = 'comfortable', touch = false): ThemeConfig {
  const base = mode === 'dark' ? lariDarkTokens : lariBaseTokens;
  const components = componentTokens(mode);
  return {
    algorithm: mode === 'dark'
      ? [antdTheme.darkAlgorithm, pinDarkSeeds]
      : antdTheme.defaultAlgorithm,
    cssVar: { key: `lari-${mode}` },
    token: { ...base, ...lariControlTokens[density], ...(touch ? lariTouchControlTokens : {}) },
    components: touch
      ? { ...components, DatePicker: touchComponentTokens.DatePicker, Menu: { ...components?.Menu, ...touchComponentTokens.Menu } }
      : components,
  };
}
