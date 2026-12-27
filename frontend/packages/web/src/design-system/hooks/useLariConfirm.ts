import { useCallback } from 'react';
import { App, Modal as StaticModal } from 'antd';
import { useDialogTabWrap } from './useDialogFocus';
import { t } from '../../i18n';

export interface LariConfirmOptions {
  confirmLabel?: string;
  cancelLabel?: string;
  title?: string;
  /** Defaults to true: matches the old ConfirmDialog's danger-styled confirm button. */
  danger?: boolean;
}

/**
 * Promise-based confirm, same call-site shape as the old
 * `useConfirm` ("if (!(await confirm(message))) return;") but resolved via
 * antd's `Modal.confirm` (through `App.useApp()` so it inherits
 * LariThemeProvider's theme). No dialog component needs to be rendered by
 * the caller anymore — the confirm dialog is imperative.
 */
export function useLariConfirm() {
  const { modal } = App.useApp();
  useDialogTabWrap();
  // Falls back to antd's static Modal.confirm when there's no <App> ancestor
  // providing a real modal instance (App.useApp()'s default context value is
  // `{ modal: {} }`, not a working API) - e.g. a component under test
  // rendered in isolation, without LariThemeProvider. Functions identically,
  // just without ConfigProvider's theme tokens applied.
  const confirmApi = typeof modal?.confirm === 'function' ? modal : StaticModal;

  const confirm = useCallback((message: string, options?: LariConfirmOptions) => {
    return new Promise<boolean>((resolve) => {
      let settled = false;
      const settle = (value: boolean) => {
        if (settled) return;
        settled = true;
        resolve(value);
      };

      confirmApi.confirm({
        title: options?.title ?? t('Please confirm'),
        content: message,
        okText: options?.confirmLabel ?? t('Delete'),
        cancelText: options?.cancelLabel ?? t('Cancel'),
        centered: true,
        // A destructive action never has the focus when the dialog opens: Enter keeps what is there.
        autoFocusButton: (options?.danger ?? true) ? 'cancel' : 'ok',
        okButtonProps: { danger: options?.danger ?? true },
        onOk: () => settle(true),
        onCancel: () => settle(false),
      });
    });
  }, [confirmApi]);

  return { confirm };
}
