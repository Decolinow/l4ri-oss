import type { AliasToken } from 'antd/es/theme/interface';

/**
 * Light palette. Ported from `src/app/App.css`'s `:root` ramp (the project's pre-existing
 * design tokens), then adjusted so every text role reaches WCAG AA (4.5:1) on the surfaces
 * it is used on. The measured pairs are asserted in
 * `tests/ui/design-system/theme/tokenContrast.test.ts`; keep them green when editing.
 *
 * Decision D2: links are violet (`#5846db`, the brand-700 step) and each theme has a single
 * primary seed.
 */
export const lariColorTokens: Partial<AliasToken> = {
  // --brand-600 (white label on the fill: 4.99:1)
  colorPrimary: '#6957ef',
  colorPrimaryHover: '#6c5af0',
  colorSuccess: '#27a67a',
  colorWarning: '#d8902f',
  colorError: '#c93a50', // 4.99:1 on white, and as a fill under a white label
  colorInfo: '#27bed0', // --cyan-500: fills and icons only, text uses colorInfoText

  // Text on tinted surfaces. antd reads these for Typography, menus and status labels.
  colorPrimaryText: '#5846db', // 6.34:1 on white, 5.66:1 on the selected-item tint
  colorPrimaryTextHover: '#6957ef',
  colorPrimaryTextActive: '#4a3ec9',
  colorSuccessText: '#187a58',
  colorSuccessBg: '#eaf7f1', // antd derived a grey-green (#d8e6de) that left status tags at 4.1:1
  colorSuccessBgHover: '#d5efe3',
  colorWarningText: '#9a6410',
  colorErrorText: '#c93a50',
  colorErrorHover: '#b3324a', // hover darkens: the lighter antd default is 3.6:1 as text
  colorErrorTextHover: '#b3324a',
  colorInfoText: '#0b7e8e',

  // Links were cyan (2.24:1) because antd derives colorLink from colorInfo.
  colorLink: '#5846db',
  colorLinkHover: '#6957ef',
  colorLinkActive: '#4a3ec9',

  // ink ramp -> text tokens
  colorText: '#171c33', // --ink-900
  colorTextSecondary: '#59627f', // --ink-600
  colorTextTertiary: '#646c86', // --ink-500: 5.21:1 on white, 4.87:1 on the layout background
  colorTextDescription: '#646c86',
  colorTextPlaceholder: '#646c86',
  // Decorative and disabled only: disabled controls are exempt from WCAG 1.4.3.
  colorTextQuaternary: '#9aa1b8', // --ink-400
  colorTextDisabled: '#9aa1b8',

  colorBorder: '#dcdfeb', // --line / --ink-200
  colorBorderSecondary: '#ebedf4', // --ink-100

  colorBgLayout: '#f6f7fb', // --ink-50
  colorBgContainer: '#ffffff', // --white
  colorBgElevated: '#ffffff',
};

/**
 * Label colour of the antd preset tags (`ant-tag-green`, ...) where antd's own step 7 is below
 * 4.5:1 on the tag tint. antd's CSS variable output ignores token overrides for the preset
 * palettes, so these are applied by the "theme contrast layer" in `App.css` as
 * `--ant-<preset>-7` on the tag element; a test keeps the two in step. The class names are
 * unchanged, only the label colour is.
 */
export const lariPresetTagText = {
  light: {
    cyan: '#06797d',
    green: '#2d7e0a',
    orange: '#aa5606',
    yellow: '#887104',
    volcano: '#cc360c',
    gold: '#996204',
    lime: '#547a03',
  },
  dark: {
    purple: '#9d71d5',
    red: '#e94e50',
    geekblue: '#607ee2',
  },
} as const;

export const lariShadowTokens: Partial<AliasToken> = {
  // --shadow-sm
  boxShadowSecondary:
    '0 1px 2px rgba(25, 30, 55, 0.04), 0 8px 24px rgba(25, 30, 55, 0.05)',
  // --shadow-md
  boxShadow: '0 20px 50px rgba(31, 35, 62, 0.1)',
};

export const lariMotionTokens: Partial<AliasToken> = {
  // --ease
  motionEaseOut: 'cubic-bezier(0.22, 1, 0.36, 1)',
  motionEaseInOut: 'cubic-bezier(0.22, 1, 0.36, 1)',
};

/**
 * `App.css` has no single canonical type scale (it's ~550 hand-written
 * classes); these values are read off the most frequently repeated font-size
 * declarations across headers/section titles, sampled via grep. Depends on
 * the Inter Variable font actually loading, so the family below isn't a
 * silent fallback.
 */
export const lariTypographyTokens: Partial<AliasToken> = {
  fontFamily:
    '"Inter Variable", ui-sans-serif, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif',
  fontSize: 14,
  fontSizeSM: 12,
  fontSizeLG: 16,
  fontSizeHeading1: 28,
  fontSizeHeading2: 22,
  fontSizeHeading3: 18,
  fontSizeHeading4: 16,
  fontSizeHeading5: 14,
};

/**
 * `border-radius` in App.css clusters around three sizes: 10px is
 * the single most common value (cards, panels, inputs), 8px the next most
 * common (compact controls), 14px for larger surfaces (modals, hero cards).
 */
export const lariRadiusTokens: Partial<AliasToken> = {
  borderRadius: 10,
  borderRadiusSM: 8,
  borderRadiusLG: 14,
};

/**
 * Non-antd-token constants kept alongside the theme tokens for reuse by
 * hand-written CSS/components that don't go through ConfigProvider (e.g. the
 * navigation sidebar). Not part of antd's AliasToken shape.
 */
export const lariRawTokens = {
  sidebarWidth: '292px', // --sidebar-width
  brand: {
    50: '#f5f3ff',
    100: '#eae7ff',
    300: '#b9b0ff',
    500: '#7b6af5',
    600: '#6957ef',
    700: '#5846db',
  },
  ink: {
    50: '#f6f7fb',
    100: '#ebedf4',
    200: '#dcdfeb',
    300: '#c7cbda',
    400: '#9aa1b8',
    500: '#646c86',
    600: '#59627f',
    700: '#3b4463',
    800: '#232a45',
    900: '#171c33',
    950: '#101426',
  },
} as const;

/**
 * The spacing scale, in pixels: 4, 8, 12, 16, 24, 32. Layout gaps, paddings and margins use these steps; the same values are
 * the CSS variables `--lari-space-1` to `--lari-space-6` in the shared stylesheet. Between two fields is 16, between a
 * label and its control 6 to 8, between a hint and the next field 16.
 */
export const lariSpacing = { 1: 4, 2: 8, 3: 12, 4: 16, 5: 24, 6: 32 } as const;

/** The seven text sizes, in pixels: `--lari-font-1` to `--lari-font-7` in the shared stylesheet. */
export const lariFontSizes = { 1: 12, 2: 13, 3: 14, 4: 16, 5: 18, 6: 22, 7: 28 } as const;

/** The corner radii, in pixels: `--lari-radius-sm`, `-md`, `-lg` and `-pill`. */
export const lariRadii = { sm: 6, md: 10, lg: 14, pill: 999 } as const;

/** The three widths a layout changes at. A media query cannot read a CSS variable, so the stylesheet writes these numbers. */
export const lariBreakpoints = { phone: 480, tablet: 768, desktop: 1100 } as const;

/**
 * Control heights. Comfortable is the default for forms and pages; compact is opted into by
 * dense screens (tables, filter bars) through `LariDensity` or the provider `density` prop.
 */
export const lariControlTokens = {
  comfortable: { controlHeight: 40, controlHeightLG: 44, controlHeightSM: 32 },
  compact: { controlHeight: 32, controlHeightLG: 40, controlHeightSM: 24 },
  /** The roomiest step, chosen by a user in Preferences (Comfortable); the host default stays `comfortable`. */
  spacious: { controlHeight: 44, controlHeightLG: 48, controlHeightSM: 36 },
} as const;

export type LariDensityName = keyof typeof lariControlTokens;

/** A touch screen or a phone or tablet window: the same condition as the 44 px rules of `App.css`. */
export const lariTouchMediaQuery = '(pointer: coarse), (max-width: 768px)';

/** Control heights on touch, whatever the density: no control is a smaller target than 44 px. */
export const lariTouchControlTokens = { controlHeight: 44, controlHeightLG: 44, controlHeightSM: 44 } as const;

/** Tokens shared by both themes (shape, type, motion, elevation of the light theme). */
const lariSharedTokens: Partial<AliasToken> = {
  ...lariShadowTokens,
  ...lariMotionTokens,
  ...lariTypographyTokens,
  ...lariRadiusTokens,
  ...lariControlTokens.comfortable,
};

/** Merged light token set consumed by LariThemeProvider. */
export const lariBaseTokens: Partial<AliasToken> = {
  ...lariColorTokens,
  ...lariSharedTokens,
};

/**
 * Dark mode keeps neutral Slate surfaces for hierarchy and uses the same violet brand colour as the light theme
 * (`#6957ef`, the brand-600 step: a white label on the fill is 4.99:1). Violet used as text or as a focus ring on
 * the dark surfaces is lighter (`#b9b0ff`, 8.1:1 to 9.7:1), because the fill itself is only 3.2:1 to 3.8:1 there.
 * The tint and border steps are a dark violet ramp.
 *
 * antd's dark algorithm shifts a seed colour (the former dark primary came out as a different blue), and a
 * seed cannot be overridden through the `token` prop. `lariDarkSeedOverrides` are therefore
 * applied after the algorithm (see `createLariThemeConfig`), everything else is a plain
 * alias token.
 */
export const lariDarkSeedOverrides: Partial<AliasToken> = {
  colorPrimary: '#6957ef', // brand-600, as in the light theme; white label on the fill: 4.99:1
  colorSuccess: '#3dbd97',
  colorError: '#f2595f', // text-safe on the dark surfaces; solid danger buttons use a dark label
  colorWarning: '#ffc53d',
  colorInfo: '#5eb1ef',
  colorLink: '#b9b0ff', // brand-300; antd would otherwise derive a dimmer link colour
};

export const lariDarkColorTokens: Partial<AliasToken> = {
  ...lariDarkSeedOverrides,
  colorPrimaryHover: '#6c5af0',
  colorPrimaryActive: '#5846db',
  colorPrimaryBg: '#221e4f', // the selected-item tint (text on it: 7.8:1 for the link colour, 12.9:1 for body text)
  colorPrimaryBgHover: '#2a2461',
  // antd draws every focus ring in this colour: 4.4:1 on the card and 4.7:1 on the page (it was #4a3fb0, 2.2:1).
  colorPrimaryBorder: '#7b6af5', // brand-500
  colorPrimaryBorderHover: '#9a8ef9',

  // Primary-coloured text: 8.5:1 on the card surface (the fill itself is only 3.6:1 as text).
  colorPrimaryText: '#b9b0ff', // brand-300
  colorPrimaryTextHover: '#c4bcff',
  colorPrimaryTextActive: '#d9d4ff',
  colorSuccessBg: '#112822',
  colorSuccessBgHover: '#143329',
  colorSuccessText: '#3dbd97',
  colorSuccessTextHover: '#52cba8',
  colorErrorText: '#f2595f',
  colorErrorHover: '#ff7a80',
  colorErrorActive: '#d9484d',
  colorErrorTextHover: '#ff7a80',
  colorErrorTextActive: '#d9484d',
  colorWarningText: '#ffc53d',
  colorInfoText: '#5eb1ef',

  colorLinkHover: '#c4bcff',
  colorLinkActive: '#d9d4ff',

  colorText: '#e8ebf0',
  colorTextSecondary: '#b4bbc7',
  colorTextTertiary: '#8f98a8', // 6.0:1 on the card surface, 5.4:1 on the elevated one
  colorTextDescription: '#8f98a8',
  colorTextPlaceholder: '#8f98a8',
  colorTextQuaternary: '#5f6877', // decorative and disabled only
  colorTextDisabled: '#5f6877',

  colorBorder: '#323a47',
  colorBorderSecondary: '#252c37',
  colorBgLayout: '#0e1116', // page
  colorBgContainer: '#151a21', // sidebar, header, cards, tables
  colorBgElevated: '#1d232c', // modals, drawers, dropdowns, popovers
};

export const lariDarkTokens: Partial<AliasToken> = {
  ...lariSharedTokens,
  ...lariDarkColorTokens,
  boxShadowSecondary: '0 1px 2px rgba(0, 0, 0, 0.28), 0 12px 28px rgba(0, 0, 0, 0.24)',
  boxShadow: '0 22px 52px rgba(0, 0, 0, 0.36)',
};

/**
 * Categorical chart series colours. Each is at least 3:1 (WCAG 1.4.11, graphical objects)
 * against the light card (#ffffff), the light layout (#f6f7fb) and the dark cards
 * (#151a21, #1d232c), so one palette serves both themes.
 */
export const lariChartPalette = [
  '#7b6af5', // violet (brand)
  '#3d8bdc', // blue
  '#16998c', // teal
  '#2f9a52', // green
  '#b8860b', // amber
  '#d5681f', // orange
  '#e0526d', // rose
  '#c75bb5', // magenta
] as const;
