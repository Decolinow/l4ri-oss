import { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { LariAlert } from '../../design-system/components/LariAlert';
import { t } from '../../i18n';

/** What `GET /api/lari/budgets/status` answers that the chat reads; amounts are left out for a shared limit. */
interface SpendStatus {
  budget?: { userId?: string | null; agentId?: string | null; isUnlimited?: boolean };
  /** Null when the person may not know the share. */
  usagePercentage?: number | null;
  isAlert?: boolean;
  isExceeded?: boolean;
}

/** The share of a limit from which the chat warns, unless the limit warns earlier. */
const WARN_FROM = 0.8;
const AGENT_ID = /^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$/i;

function noticeText(status: SpendStatus): string {
  const own = Boolean(status.budget?.userId);
  const agent = Boolean(status.budget?.agentId);
  if (status.isExceeded) {
    if (own) return t('Your spending limit was reached. New messages may be refused until it is renewed or raised.');
    if (agent) return t('The spending limit of this assistant was reached. New messages may be refused until it is renewed or raised.');
    return t('The spending limit of the organization was reached. New messages may be refused until it is renewed or raised.');
  }
  if (status.usagePercentage === null) {
    if (agent) return t('The spending limit of this assistant is close.');
    return t('The spending limit of the organization is close.');
  }
  // Rounded down: a limit that is not reached never reads 100%.
  const percent = Math.min(99, Math.floor((status.usagePercentage ?? 0) * 100));
  if (own) return t('{percent}% of your spending limit is used.', { percent });
  if (agent) return t('{percent}% of the spending limit of this assistant is used.', { percent });
  return t('{percent}% of the spending limit of the organization is used.', { percent });
}

/**
 * Warns before a message is sent that a spending limit is close or reached. It shows nothing without a limit, under the
 * warning share, or when the server cannot tell: the server enforces the limit whatever this says.
 */
export function SpendNotice({ agentId, isRunning }: { agentId?: string; isRunning: boolean }) {
  const requestJson = useApiRequest();
  const [status, setStatus] = useState<SpendStatus | null>(null);

  useEffect(() => {
    // Read again when a run ends: that is when the spend changes.
    if (isRunning) return;
    let active = true;
    const query = agentId && AGENT_ID.test(agentId) ? `?agentId=${encodeURIComponent(agentId)}` : '';
    requestJson(`/api/lari/budgets/status${query}`)
      .then((answer) => { if (active) setStatus(answer as SpendStatus); })
      .catch(() => { if (active) setStatus(null); });
    return () => { active = false; };
  }, [agentId, isRunning, requestJson]);

  if (!status || status.budget?.isUnlimited) return null;
  if (!status.isExceeded && !status.isAlert && !((status.usagePercentage ?? 0) >= WARN_FROM)) return null;
  return (
    <LariAlert className="error-banner composer-alert" tone={status.isExceeded ? 'error' : 'warning'}>
      {noticeText(status)}
    </LariAlert>
  );
}
