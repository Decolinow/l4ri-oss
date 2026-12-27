import { ReactNode } from 'react';
import { Button, Result } from 'antd';
import {
  DisconnectOutlined,
  ExclamationCircleOutlined,
  FileSearchOutlined,
  LockOutlined,
  PoweroffOutlined,
} from '@ant-design/icons';
import { useAccessHelp } from '../../app/NoAccessReason';
import { LariAlert } from './LariAlert';
import { ApiRequestError, errorCause, type ApiErrorCause } from '../../services/http/apiError';
import { msg, t } from '../../i18n';

export type LariErrorCause = ApiErrorCause;

export interface LariErrorStateProps {
  /** Text shown as the main copy when no `cause` is given. With a cause it is the
   * server's own wording: shown as the main copy for 'unknown', and in the
   * technical details for the other causes. */
  message?: string;
  retry?: () => void;
  retryLabel?: string;
  /** 'compact' (default without a cause) is an inline banner; 'page' is the large
   * full-page variant; 'panel' (default with a cause) is a centred block sized for
   * a panel or tab body. */
  variant?: 'compact' | 'page' | 'panel';
  /** Overrides the title that the cause selects. */
  title?: string;
  /** Why the request failed. Selects the title, the copy with a next step and the
   * icon; Retry is offered only for 'unavailable' and 'unknown'. */
  cause?: LariErrorCause;
  /** A failed request's error. Supplies the cause, the module name, the detail and
   * the trace id, so a caller can pass `error={error}` and nothing else. */
  error?: unknown;
  /** Name of the module, section or resource the copy refers to. */
  subject?: string;
  /** Technical detail shown in a collapsed "Technical details" block. */
  detail?: string;
  /** Correlation id shown in the technical details as "Reference". */
  traceId?: string;
  /**
   * Compact banner without a cause only. `warning` is for a refusal the person can do nothing about by retrying; the default
   * is `error`. A failure with nothing to retry leaves `retry` out.
   */
  severity?: 'error' | 'warning';
  /** Compact banner without a cause only: a second line under the message. */
  description?: ReactNode;
}

interface CauseContent {
  title: string;
  copy: (subject?: string) => string;
  icon: ReactNode;
  canRetry: boolean;
}

const CAUSES: Record<LariErrorCause, CauseContent> = {
  'authentication-required': {
    title: msg('Sign in to continue'),
    copy: () => t('Your session may have expired. Sign in again to continue.'),
    icon: <LockOutlined aria-hidden="true" />,
    canRetry: false,
  },
  'module-disabled': {
    title: msg('This module is turned off'),
    copy: (subject) => (subject
      ? t('The {subject} module is not enabled for this workspace. Ask an administrator to enable it, then reload this page.', { subject })
      : t('This module is not enabled for this workspace. Ask an administrator to enable it, then reload this page.')),
    icon: <PoweroffOutlined aria-hidden="true" />,
    canRetry: false,
  },
  'permission-denied': {
    title: msg('You do not have access'),
    copy: (subject) => t('Ask an administrator for access to {subject}, or sign in with an account that has it.', { subject: subject ?? t('this section') }),
    icon: <LockOutlined aria-hidden="true" />,
    canRetry: false,
  },
  'not-found': {
    title: msg('Not found'),
    copy: (subject) => t('{subject} may have been moved or deleted. Go back and choose another one.', { subject: subject ?? t('This item') }),
    icon: <FileSearchOutlined aria-hidden="true" />,
    canRetry: false,
  },
  conflict: {
    title: msg('Someone else changed this'),
    copy: () => t('Reload to see the current version, then make your change again.'),
    icon: <ExclamationCircleOutlined aria-hidden="true" />,
    canRetry: true,
  },
  unavailable: {
    title: msg('Service unavailable'),
    copy: () => t('Check that the service is running and try again. If it keeps failing, contact an administrator.'),
    icon: <DisconnectOutlined aria-hidden="true" />,
    canRetry: true,
  },
  unknown: {
    title: msg('Something went wrong'),
    copy: () => t('Try again. If the problem continues, contact an administrator and share the reference below.'),
    icon: <ExclamationCircleOutlined aria-hidden="true" />,
    canRetry: true,
  },
};

function TechnicalDetails({ lines, traceId }: { lines: string[]; traceId?: string }) {
  if (lines.length === 0 && !traceId) return null;
  return (
    <details className="lari-u-margin-top-8px lari-u-text-align-start">
      <summary className="lari-u-cursor-pointer">{t('Technical details')}</summary>
      <pre className="lari-u-margin-8px-0-0 lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere lari-u-font-family-inherit lari-u-font-size-inherit">
        {[...lines, ...(traceId ? [t('Reference: {id}', { id: traceId })] : [])].join('\n')}
      </pre>
    </details>
  );
}

/** Without a cause: compact variant wraps LariAlert (replaces ErrorAlert.tsx),
 * page variant wraps antd Result status="error". With a cause (or an error object): a
 * titled state with a concrete next step, an icon and optional technical details. */
export function LariErrorState({
  message,
  retry,
  retryLabel: givenRetryLabel,
  variant,
  title,
  cause,
  error,
  subject,
  detail,
  traceId,
  severity = 'error',
  description,
}: LariErrorStateProps) {
  const resolvedCause = cause ?? (error !== undefined ? errorCause(error) : undefined);
  const retryLabel = givenRetryLabel ?? (resolvedCause === 'conflict' ? t('Reload') : t('Retry'));
  const { administrators } = useAccessHelp();
  const apiError = error instanceof ApiRequestError ? error : undefined;
  const text = message ?? (error instanceof Error ? error.message : undefined);
  const resolvedDetail = detail ?? apiError?.detail;
  const resolvedTraceId = traceId ?? apiError?.traceId;
  // A named module from the server is more precise than the caller's label.
  const resolvedSubject = resolvedCause === 'module-disabled'
    ? apiError?.moduleName ?? subject
    : subject ?? apiError?.moduleName;

  if (!resolvedCause) {
    const lines = resolvedDetail ? [resolvedDetail] : [];
    const details = <TechnicalDetails lines={lines} traceId={resolvedTraceId} />;
    const hasDetails = lines.length > 0 || Boolean(resolvedTraceId);
    if (variant === 'page' || variant === 'panel') {
      return (
        <div role="alert">
          <Result
            status="error"
            title={title ?? t('Something went wrong')}
            subTitle={text}
            className={variant === 'panel' ? 'lari-error-state__result lari-error-state__result--panel' : 'lari-error-state__result'}
            extra={retry ? (
              <Button type="primary" onClick={retry}>
                {retryLabel}
              </Button>
            ) : undefined}
          >
            {hasDetails ? details : null}
          </Result>
        </div>
      );
    }
    return (
      <LariAlert tone={severity} action={retry ? { label: retryLabel, onClick: retry } : undefined}>
        {description || hasDetails ? <>{text}{description ? <div>{description}</div> : null}{details}</> : text}
      </LariAlert>
    );
  }

  const content = CAUSES[resolvedCause];
  const primary = resolvedCause === 'unknown' ? text : undefined;
  const lines = [
    ...(resolvedCause !== 'unknown' && text ? [text] : []),
    ...(resolvedDetail && resolvedDetail !== text ? [resolvedDetail] : []),
  ];
  const showRetry = Boolean(retry) && content.canRetry;
  const heading = title ?? t(content.title);
  const copy = content.copy(resolvedSubject);
  const details = <TechnicalDetails lines={lines} traceId={resolvedTraceId} />;
  const hasDetails = lines.length > 0 || Boolean(resolvedTraceId);
  const body = (
    <>
      {primary ? <div>{primary}</div> : null}
      <div>{copy}</div>
      {resolvedCause === 'permission-denied' && administrators.length > 0
        ? <div>{t('Ask one of the workspace administrators: {names}.', { names: administrators.join(', ') })}</div>
        : null}
    </>
  );

  if (variant === 'compact') {
    return (
      <LariAlert action={showRetry ? { label: retryLabel, onClick: retry! } : undefined}>
        <strong>{heading}</strong>
        {body}
        {details}
      </LariAlert>
    );
  }

  return (
    <div role="alert">
      <Result
        status={resolvedCause === 'permission-denied' ? '403' : undefined}
        icon={resolvedCause === 'permission-denied' ? undefined : content.icon}
        title={heading}
        subTitle={body}
        className={variant === 'page' ? 'lari-error-state__result' : 'lari-error-state__result lari-error-state__result--panel'}
        extra={showRetry ? (
          <Button type="primary" onClick={retry}>
            {retryLabel}
          </Button>
        ) : undefined}
      >
        {hasDetails ? details : null}
      </Result>
    </div>
  );
}
