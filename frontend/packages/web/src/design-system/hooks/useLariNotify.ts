import { App } from 'antd';

/**
 * Thin wrapper over antd's `App.useApp()` message/notification
 * instances, scoped to LariThemeProvider's `<App>` context (see
 * design-system/theme/LariThemeProvider.tsx) so callers don't import antd's
 * static `message`/`notification` singletons directly (those don't pick up
 * ConfigProvider theming). Consolidates the ad hoc inline error banners in
 * LariChat.tsx/LoginPage.tsx/RunTraceView.tsx (see ARCHITECTURE.md §2.6).
 */
export function useLariNotify() {
  const { message, notification, modal } = App.useApp();
  return { message, notification, modal };
}
