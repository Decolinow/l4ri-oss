import { useEffect, useRef } from 'react';
import { Alert, Button } from 'antd';
import { t } from '../../i18n';

export interface LariNotFoundStateProps {
  /** What was looked for, in lower case ("content piece"): "This content piece does not exist or is no longer available." */
  what: string;
  backLabel: string;
  onBack: () => void;
  /** Replaces the default sentence. */
  message?: string;
}

/**
 * The state of a screen whose record does not exist (or is no longer available): one plain sentence and a way back to the list.
 * It is a stable answer, so it offers no Retry. It takes focus when it appears, so a screen reader reads it at once.
 */
export function LariNotFoundState({ what, backLabel, onBack, message }: LariNotFoundStateProps) {
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => { ref.current?.focus(); }, []);
  return (
    <div ref={ref} tabIndex={-1} data-testid="not-found-state" className="lari-not-found-state">
      <Alert
        type="info"
        showIcon
        title={message ?? t('This {what} does not exist or is no longer available.', { what })}
        action={<Button size="small" onClick={onBack}>{backLabel}</Button>}
      />
    </div>
  );
}
