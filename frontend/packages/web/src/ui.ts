/** Public shared UI surface for community and extension modules. */
export * from './design-system/components';
export * from './design-system/hooks';
export * from './design-system/layouts';
export { LariDensity, useLariDensity } from './design-system/theme/LariDensity';
export type { LariDensityProps, LariDensityValue } from './design-system/theme/LariDensity';
export { LariLocaleProvider } from './design-system/theme/LariLocaleProvider';
export type { LariLocaleProviderProps } from './design-system/theme/LariLocaleProvider';
export { useLariLocale } from './design-system/theme/lariLocaleContext';
export type { LariLocaleSettings } from './design-system/theme/lariLocaleContext';
export { useFormatters } from './hooks/useFormatters';
export type { LariFormatters } from './hooks/useFormatters';
export { humanize, statusTone } from './utils/labels';
export { safeLinkHref } from './utils/safeLink';
export type { LariStatusTone } from './utils/labels';
export * from './features/graph-explorer';
