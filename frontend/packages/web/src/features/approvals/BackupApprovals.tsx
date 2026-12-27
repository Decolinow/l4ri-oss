import { useCallback, useEffect, useState } from 'react';
import { Button, Card, Flex, Input, Typography } from 'antd';
import { LariModal } from '../../design-system/components/LariModal';
import { t } from '../../i18n';
import { SoleApproverModal } from './SoleApproverModal';
import type { PendingApproval } from './approvalsApi';
import { MAX_DENY_REASON_LENGTH, MIN_DENY_REASON_LENGTH } from './approvalsApi';
import { plainToolLabel } from './toolDisplay';

type ApiFetch = (input: string, init?: RequestInit) => Promise<Response>;

type BackupRequest = Pick<PendingApproval, 'runId' | 'toolCallId' | 'toolName' | 'arguments' | 'argumentsTruncated' | 'argumentsTruncatedFields' | 'preview'> & {
  requestedByName?: string | null;
  /** Set for a background action, which is decided by its own id. */
  kind?: 'background';
  actionId?: string;
};

const keyOf = (item: BackupRequest) => item.actionId ?? item.toolCallId;

const pathOf = (item: BackupRequest, verb: 'approve' | 'reject') => item.kind === 'background' && item.actionId
  ? `/api/lari/approvals/backup/background/${encodeURIComponent(item.actionId)}/${verb}`
  : `/api/lari/approvals/backup/${item.runId}/${encodeURIComponent(item.toolCallId)}/${verb}`;

/** What waits for the person as the backup approver. Renders nothing for anyone else. */
export function BackupApprovals({ apiFetch }: { apiFetch: ApiFetch }) {
  const [items, setItems] = useState<BackupRequest[]>([]);
  const [open, setOpen] = useState<BackupRequest | null>(null);
  // Denying a background action takes a reason.
  const [denying, setDenying] = useState<BackupRequest | null>(null);
  const [denyReason, setDenyReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const load = useCallback(async () => {
    try {
      const response = await apiFetch('/api/lari/approvals/backup');
      const payload = response.ok ? await response.json() as { items?: BackupRequest[] } : null;
      setItems(payload?.items ?? []);
    } catch {
      setItems([]);
    }
  }, [apiFetch]);
  // The fetch function changes identity with every token refresh, so it is read once.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { void load(); }, []);

  const decide = async (item: BackupRequest, verb: 'approve' | 'reject', body?: { code?: string; reason: string }) => {
    setBusy(true);
    setError(null);
    try {
      const response = await apiFetch(
        pathOf(item, verb),
        { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: body ? JSON.stringify(body) : undefined },
      );
      if (!response.ok) {
        const payload = await response.json().catch(() => null) as { message?: string } | null;
        setError(payload?.message ?? t('Could not record the decision.'));
        return;
      }
      setOpen(null);
      setDenying(null);
      await load();
    } catch {
      setError(t('Could not record the decision.'));
    } finally {
      setBusy(false);
    }
  };

  if (items.length === 0) return null;
  return (
    <Card role="region" aria-label={t('You are the backup approver')} title={t('You are the backup approver')} size="small">
      {!open && !denying && error && <Typography.Paragraph type="danger">{error}</Typography.Paragraph>}
      <Flex vertical gap="small">
        {items.map((item) => (
          <Flex key={keyOf(item)} justify="space-between" align="center" gap="small" wrap>
            <Typography.Text>
              <strong>{plainToolLabel(item.toolName)}</strong>{' · '}
              {item.requestedByName ? t('{name} asked for this', { name: item.requestedByName }) : t('Someone asked for this')}
              {item.kind === 'background' && <>{' · '}{t('Runs in the background')}</>}
            </Typography.Text>
            <Flex gap="small">
              <Button
                size="small"
                disabled={busy}
                onClick={() => {
                  if (item.kind !== 'background') { void decide(item, 'reject'); return; }
                  setError(null);
                  setDenyReason('');
                  setDenying(item);
                }}
              >
                {t('Deny')}
              </Button>
              <Button size="small" type="primary" disabled={busy} onClick={() => { setError(null); setOpen(item); }}>
                {t('Approve with code')}
              </Button>
            </Flex>
          </Flex>
        ))}
      </Flex>
      {open && (
        <SoleApproverModal
          approval={open}
          busy={busy}
          error={error}
          subtitle={t('You are the backup approver. Confirm it is you.')}
          reasonLabel={t('Why are you approving this request?')}
          onClose={() => setOpen(null)}
          onApprove={(code, reason) => void decide(open, 'approve', { code, reason })}
        />
      )}
      {denying && (
        <LariModal
          title={t('Deny')}
          onClose={() => setDenying(null)}
          error={error}
          footer={(
            <Flex justify="end" gap="small">
              <Button onClick={() => setDenying(null)}>{t('Cancel')}</Button>
              <Button
                type="primary"
                danger
                loading={busy}
                disabled={denyReason.trim().length < MIN_DENY_REASON_LENGTH}
                onClick={() => void decide(denying, 'reject', { reason: denyReason.trim() })}
              >
                {t('Deny request')}
              </Button>
            </Flex>
          )}
        >
          <Input.TextArea
            aria-label={t('Why are you denying? (at least {min} characters)', { min: MIN_DENY_REASON_LENGTH })}
            placeholder={t('Why are you denying? (at least {min} characters)', { min: MIN_DENY_REASON_LENGTH })}
            maxLength={MAX_DENY_REASON_LENGTH}
            value={denyReason}
            onChange={(event) => setDenyReason(event.target.value)}
          />
        </LariModal>
      )}
    </Card>
  );
}
