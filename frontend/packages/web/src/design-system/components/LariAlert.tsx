import { ReactNode } from 'react';
import { Alert, Button, Space } from 'antd';
import { CloseOutlined } from '@ant-design/icons';
import { t } from '../../i18n';

/**
 * The four semantic callouts (error, warning, success, info) and one quiet `note`: an explanation with no status
 * colour, for text that helps but does not report anything. Screens use these five and never draw their own block.
 */
export type LariAlertTone = 'error' | 'warning' | 'success' | 'info' | 'note';

export interface LariAlertAction {
  label: string;
  onClick: () => void;
  disabled?: boolean;
}

export interface LariAlertProps {
  children: ReactNode;
  tone?: LariAlertTone;
  /** A short bold first line above the text, for a callout that has a subject (for example "Execution policy"). */
  heading?: ReactNode;
  onDismiss?: () => void;
  action?: LariAlertAction;
  className?: string;
}

/**
 * Wraps antd Alert. The dismiss/action buttons are rendered
 * explicitly (rather than via antd's `closable`) so the accessible name
 * ("Close alert") stays exactly what AlertBanner's consumers/tests expect.
 * antd's Alert spreads `role`/`aria-*` props onto its root element, so the
 * success/error live-region distinction from AlertBanner carries over as-is.
 */
export function LariAlert({ children, tone = 'error', heading, onDismiss, action, className }: LariAlertProps) {
  const live = tone === 'success' || tone === 'note';
  const hasActions = Boolean(action || onDismiss);
  const actionNode = hasActions ? (
    <Space size={4}>
      {action && (
        <Button size="small" onClick={action.onClick} disabled={action.disabled}>
          {action.label}
        </Button>
      )}
      {onDismiss && (
        <Button
          type="text"
          size="small"
          aria-label={t('Close alert')}
          onClick={onDismiss}
          icon={<CloseOutlined aria-hidden="true" />}
        />
      )}
    </Space>
  ) : undefined;

  return (
    <Alert
      className={['lari-alert', `lari-alert--${tone}`, className].filter(Boolean).join(' ')}
      type={tone === 'note' ? 'info' : tone}
      showIcon
      title={heading ? <><span className="lari-alert__heading">{heading}</span>{' '}{children}</> : children}
      action={actionNode}
      role={live ? 'status' : 'alert'}
      aria-live={live ? 'polite' : 'assertive'}
    />
  );
}
