import {
  createContext,
  ReactNode,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import { Alert, Modal as AntModal, Space, Typography } from 'antd';
import { useLariConfirm } from '../hooks/useLariConfirm';
import { useDialogTabWrap, useRestoreFocus } from '../hooks/useDialogFocus';
import { t } from '../../i18n';

interface AdminModalErrorContextValue {
  error: string | null;
  clearError: () => void;
  isModalOpen: boolean;
  registerModal: () => () => void;
}

const AdminModalErrorContext = createContext<AdminModalErrorContextValue | null>(null);

/** Shares the page-level error with whichever admin form modal is open. */
export function AdminModalErrorProvider({
  error,
  onClear,
  children,
}: {
  error: string | null;
  onClear: () => void;
  children: ReactNode;
}) {
  const [modalCount, setModalCount] = useState(0);
  const registerModal = useCallback(() => {
    setModalCount((current) => current + 1);
    return () => setModalCount((current) => Math.max(0, current - 1));
  }, []);
  const value = useMemo<AdminModalErrorContextValue>(() => ({
    error,
    clearError: onClear,
    isModalOpen: modalCount > 0,
    registerModal,
  }), [error, modalCount, onClear, registerModal]);

  return (
    <AdminModalErrorContext.Provider value={value}>
      {children}
    </AdminModalErrorContext.Provider>
  );
}

export function useAdminModalError() {
  return useContext(AdminModalErrorContext);
}

export interface LariModalProps {
  title: string;
  icon?: ReactNode;
  subtitle?: ReactNode;
  onClose: () => void;
  children: ReactNode;
  footer?: ReactNode;
  wide?: boolean;
  /** Adds a class to the dialog, for a screen that needs its own rule (a full-screen editor on a phone). */
  className?: string;
  /** Form-local error, used by frontends that do not use AdminPage's context. */
  error?: ReactNode;
}

/**
 * Wraps antd Modal, preserving the original Modal's prop shape
 * exactly so every existing call site keeps working unmodified. `subtitle`
 * is deliberately rendered in the body (not in the `title` prop) so antd's
 * aria-labelledby-derived accessible name stays just the title text, same
 * as the original `<h3 id={titleId}>`/`<p>` split.
 */
export function LariModal({ title, icon, subtitle, onClose, children, footer, wide, className, error }: LariModalProps) {
  const modalError = useAdminModalError();
  const registerModal = modalError?.registerModal;

  useEffect(() => registerModal?.(), [registerModal]);
  useDialogTabWrap();
  useRestoreFocus();

  // Escape, the close icon and a click on the backdrop must not silently throw away what was typed.
  // The footer's own Cancel button is an explicit choice and is not guarded.
  const { confirm } = useLariConfirm();
  const isDirty = useRef(false);
  const markDirty = useCallback(() => { isDirty.current = true; }, []);
  const requestClose = useCallback(async () => {
    if (isDirty.current && !(await confirm(t('Your changes have not been saved.'), {
      title: t('Discard changes?'),
      confirmLabel: t('Discard changes'),
      cancelLabel: t('Keep editing'),
    }))) return;
    onClose();
  }, [confirm, onClose]);

  const displayError = error || modalError?.error;

  return (
    <AntModal
      open
      className={className}
      onCancel={() => void requestClose()}
      width={wide ? 880 : 560}
      footer={footer ?? null}
      destroyOnHidden
      title={(
        <Space>
          {icon}
          {title}
        </Space>
      )}
    >
      {subtitle && <Typography.Paragraph type="secondary">{subtitle}</Typography.Paragraph>}
      {displayError && (
        <Alert
          type="error"
          showIcon
          closable={!error && Boolean(modalError?.clearError)}
          onClose={error ? undefined : modalError?.clearError}
          title={displayError}
        />
      )}
      <div onInputCapture={markDirty} onChangeCapture={markDirty}>{children}</div>
    </AntModal>
  );
}
