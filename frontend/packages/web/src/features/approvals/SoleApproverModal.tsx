import { useState } from 'react';
import { Button, Flex, Form, Input } from 'antd';
import { LariModal } from '../../design-system/components/LariModal';
import { t } from '../../i18n';
import { ApprovalSummary } from './ApprovalSummary';
import { ApprovalTarget } from './ApprovalTarget';
import type { PendingApproval } from './approvalsApi';
import { MAX_DENY_REASON_LENGTH, MIN_DENY_REASON_LENGTH } from './approvalsApi';
import { plainToolLabel } from './toolDisplay';

/** Approves the person's own request when nobody else could: they read it, type a fresh code and say why. */
export function SoleApproverModal({ approval, busy, error, onApprove, onClose, subtitle, reasonLabel }: {
  approval: Pick<PendingApproval, 'toolName' | 'arguments' | 'argumentsSummary' | 'argumentsTruncated' | 'argumentsTruncatedFields' | 'preview'>;
  busy: boolean;
  error: string | null;
  onApprove: (code: string, reason: string) => void;
  onClose: () => void;
  /** For a backup approver, whose own request this is not. */
  subtitle?: string;
  reasonLabel?: string;
}) {
  const why = reasonLabel ?? t('Why are you approving your own request?');
  const [code, setCode] = useState('');
  const [reason, setReason] = useState('');
  const ready = /^\d{6}$/.test(code) && reason.trim().length >= MIN_DENY_REASON_LENGTH;
  return (
    <LariModal
      title={t('Approve {tool}', { tool: plainToolLabel(approval.toolName) })}
      subtitle={subtitle ?? t('You asked for this and nobody else can approve it. Confirm it is you.')}
      onClose={onClose}
      error={error}
      footer={(
        <Flex justify="end" gap="small">
          <Button onClick={onClose}>{t('Cancel')}</Button>
          <Button type="primary" danger disabled={!ready} loading={busy} onClick={() => onApprove(code, reason.trim())}>
            {t('Approve tool call')}
          </Button>
        </Flex>
      )}
    >
      {approval.preview !== undefined && <ApprovalTarget toolName={approval.toolName} preview={approval.preview} />}
      <ApprovalSummary
        arguments={approval.arguments}
        summary={approval.argumentsSummary}
        truncated={approval.argumentsTruncated}
        truncatedFields={approval.argumentsTruncatedFields}
      />
      <Form layout="vertical">
        <Form.Item label={t('Code from your authenticator app')}>
          <Input
            aria-label={t('Code from your authenticator app')}
            inputMode="numeric"
            autoComplete="one-time-code"
            maxLength={6}
            value={code}
            onChange={(event) => setCode(event.target.value.replace(/\D/g, ''))}
          />
        </Form.Item>
        <Form.Item label={why}>
          <Input.TextArea
            aria-label={why}
            maxLength={MAX_DENY_REASON_LENGTH}
            value={reason}
            onChange={(event) => setReason(event.target.value)}
          />
        </Form.Item>
      </Form>
    </LariModal>
  );
}
