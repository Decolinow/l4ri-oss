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
export { useAdminFormatters, useFormatters } from './hooks/useFormatters';
export type { LariFormatters } from './hooks/useFormatters';
export { DISPLAY_LOCALE, formatDisplayCost, formatDisplayCostExact, formatDisplayCurrency, formatDisplayDate, formatDisplayMoney, formatDisplayPreciseMoney } from './utils/formatting';
export { humanize, statusTone } from './utils/labels';
export { safeLinkHref } from './utils/safeLink';
export { ApprovalChanges, ApprovalRequest } from './features/approvals/ApprovalChanges';
export type { ApprovalChange } from './types/chat';
export type { LariStatusTone } from './utils/labels';
export * from './features/graph-explorer';
export { MediaViewer, MediaViewerProvider, defaultMediaViewerLabels, createMediaAccessClient, resolveMediaUrl, MediaAccessError } from './features/chat/media';
export { MediaJobProgressCard, defaultMediaJobLabels } from './features/chat/media';
export { StoryScriptApproval, parseStoryScript } from './features/chat/media';
export type { StoryScriptApprovalProps, StoryScene, StoryScript } from './features/chat/media';
export type { MediaJobProgressCardProps, MediaJobLabels, MediaJobProgress, MediaJobState } from './features/chat/media';
export type {
  MediaViewerProps,
  MediaViewerLabels,
  MediaViewerProviderProps,
  MediaAccess,
  MediaAccessClient,
  MediaDisposition,
} from './features/chat/media';
export type { MediaPart, MediaKind, MediaState } from './types';
export { ArgumentValue, ToolArgumentsView, describeCutPath, humanizeLabel, readToolArguments, HIDDEN_TEXT, HIDDEN_VALUE, TRUNCATION_MARK } from './features/tool-arguments';
export type { ToolArgumentsViewProps, ReadToolArguments, ToolArguments } from './features/tool-arguments';
export { t, tn, msg, registerMessages, registerLanguageLoader, ensureLanguage, isLanguageReady, getLanguage, setDefaultLanguage, LANGUAGES } from './i18n';
export type { LariLanguage, LariMessage, LariMessages, LariMessageValues } from './i18n';
