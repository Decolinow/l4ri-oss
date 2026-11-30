import { useEffect, useRef } from 'react';

/**
 * Keyboard focus of the shared dialogs (LariModal, LariDrawer and the confirm dialogs of `useLariConfirm`).
 *
 * antd's dialog keeps focus inside with a `focusin` listener, which never fires when Tab leaves the last control for the page body or
 * the browser, so one Tab after the last button left the dialog for a step before the focus came back. `useDialogTabWrap` adds the
 * missing half: Tab on the last control goes to the first and Shift+Tab on the first goes to the last, so the focus never leaves.
 *
 * A dialog that the parent closes by unmounting it (every LariModal) never goes through antd's "focus the opener after close" step,
 * so Escape left the focus on the page body. `useRestoreFocus` remembers the control that had the focus when the dialog opened and
 * gives the focus back to it when the dialog goes away.
 */

const TABBABLE = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled]):not([type="hidden"])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])',
  '[contenteditable="true"]',
].join(',');

const isShown = (element: HTMLElement) => {
  if (element.hidden || element.getAttribute('aria-hidden') === 'true' || element.closest('[hidden], [inert]')) return false;
  const style = window.getComputedStyle(element);
  return style.display !== 'none' && style.visibility !== 'hidden';
};

/** The controls of a dialog the Tab key visits, in order. */
export function tabbableIn(root: HTMLElement): HTMLElement[] {
  return Array.from(root.querySelectorAll<HTMLElement>(TABBABLE)).filter(isShown);
}

/** The topmost open dialog: the last `role="dialog"` in the document that is shown. */
function topmostDialog(): HTMLElement | null {
  const dialogs = Array.from(document.querySelectorAll<HTMLElement>('[role="dialog"], [role="alertdialog"]')).filter(isShown);
  return dialogs[dialogs.length - 1] ?? null;
}

/** Keeps Tab and Shift+Tab inside the topmost dialog. Exported for the unit test. */
export function wrapTabInDialog(event: KeyboardEvent): void {
  if (event.key !== 'Tab' || event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey) return;
  const dialog = topmostDialog();
  const active = document.activeElement as HTMLElement | null;
  if (!dialog || !active || !dialog.contains(active)) return;
  const controls = tabbableIn(dialog);
  if (controls.length === 0) {
    event.preventDefault();
    return;
  }
  const first = controls[0];
  const last = controls[controls.length - 1];
  // The dialog panel itself (focused when it opens) is not in the list: from there the next stop is the first or the last control.
  const outside = !controls.includes(active);
  if (event.shiftKey && (active === first || outside)) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && (active === last || outside)) {
    event.preventDefault();
    first.focus();
  }
}

let wrapUsers = 0;

/** Installs the Tab wrap while at least one shared dialog component is mounted (one window listener for all of them). */
export function useDialogTabWrap(): void {
  useEffect(() => {
    if (wrapUsers === 0) window.addEventListener('keydown', wrapTabInDialog, true);
    wrapUsers += 1;
    return () => {
      wrapUsers -= 1;
      if (wrapUsers === 0) window.removeEventListener('keydown', wrapTabInDialog, true);
    };
  }, []);
}

/**
 * Gives the focus back to the control that had it when the component first rendered (the opener) when the component unmounts.
 * It does nothing when the opener is gone or the person has already moved the focus to something else on the page.
 */
export function useRestoreFocus(): void {
  // Read during the first render, before the dialog moves the focus into itself.
  const opener = useRef<HTMLElement | null>(typeof document === 'undefined' ? null : document.activeElement as HTMLElement | null);
  useEffect(() => () => {
    const target = opener.current;
    if (!target || target === document.body || !target.isConnected) return;
    const active = document.activeElement;
    if (active && active !== document.body && !active.closest('[role="dialog"], .ant-modal-root, .ant-drawer-root')) return;
    try {
      target.focus({ preventScroll: true });
    } catch {
      // A control that cannot take the focus anymore is not an error.
    }
  }, []);
}
