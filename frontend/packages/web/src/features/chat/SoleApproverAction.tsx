import { useContext, useEffect, useState } from 'react';
import { authContextObject } from '../../app/authContextObject';
import { t } from '../../i18n';
import { SoleApproverModal } from '../approvals/SoleApproverModal';
import type { PendingApproval } from '../approvals/approvalsApi';

type ApiFetch = (input: string, init?: RequestInit) => Promise<Response>;

/**
 * The requester's way out on the chat card: shown only when the server says nobody else could approve. The dialog takes a fresh
 * authenticator code and a reason; saying or typing "yes" in the conversation never reaches it.
 */
export function SoleApproverAction({ approval, disabled, onApprove }: {
  approval: Pick<PendingApproval, 'toolName' | 'arguments' | 'argumentsSummary' | 'argumentsTruncated' | 'argumentsTruncatedFields'>;
  disabled: boolean;
  onApprove: (code: string, reason: string) => Promise<void>;
}) {
  const apiFetch = (useContext(authContextObject) as { apiFetch?: ApiFetch } | null)?.apiFetch;
  const [eligible, setEligible] = useState(false);
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const available = !!apiFetch;
  useEffect(() => {
    if (!apiFetch) return;
    let current = true;
    void (async () => {
      try {
        const response = await apiFetch('/api/lari/approvals/sole-approver');
        const payload = response.ok ? await response.json() as { canSelfApproveWithCode?: boolean } : null;
        if (current) setEligible(payload?.canSelfApproveWithCode === true);
      } catch {
        if (current) setEligible(false);
      }
    })();
    return () => { current = false; };
    // The fetch function changes identity with every token refresh.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [available]);
  if (!eligible) return null;
  return (
    <>
      <button type="button" className="button button--primary" disabled={disabled} onClick={() => { setError(null); setOpen(true); }}>
        {t('Approve with code')}
      </button>
      {open && (
        <SoleApproverModal
          approval={approval}
          busy={busy}
          error={error}
          onClose={() => setOpen(false)}
          onApprove={(code, reason) => {
            setBusy(true);
            setError(null);
            void onApprove(code, reason).then(
              () => setOpen(false),
              (failure) => setError(failure instanceof Error ? failure.message : t('Could not record the decision.')),
            ).finally(() => setBusy(false));
          }}
        />
      )}
    </>
  );
}
