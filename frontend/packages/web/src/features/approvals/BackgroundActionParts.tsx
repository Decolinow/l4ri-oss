import React, { useEffect, useState } from 'react';
import { Alert, Button, Descriptions, Flex, Tag, Timeline, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { CheckOutlined, CloseOutlined, CopyOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { toolRiskLabel } from '../../utils/labels';
import { useShortDateTime } from '../../design-system/components/LariDateTimeCell';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { plainToolLabel, toolDisplay } from './toolDisplay';
import { approveBlockedText } from './approvalsApi';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import {
  BACKGROUND_STATUS_LABELS,
  BACKGROUND_STATUS_TONES,
  type BackgroundAction,
  type BackgroundActionDetail,
  type BackgroundActionStatus,
} from './backgroundActionsApi';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';
import { ApprovalSummary } from './ApprovalSummary';
import { t, msg } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';

/** The kind badge that tells a background action from an inline approval. */
export function BackgroundKindBadge() {
  return <LariStatusTag status="Background" labels={{ Background: t('Background') }} tone="info" className="approvals-kind-badge" />;
}

export function BackgroundStatusTag({ status }: { status: BackgroundActionStatus }) {
  return <LariStatusTag status={status} labels={{ [status]: t(BACKGROUND_STATUS_LABELS[status]) }} toneMap={BACKGROUND_STATUS_TONES} />;
}

/**
 * The action id with a copy button. The id is the handle an agent and a person share ("what became of bga_…?"), so it is shown in
 * full and copying is announced to assistive technology through a polite live region.
 */
export function CopyActionId({ id }: { id: string }) {
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    if (!copied) return undefined;
    const timer = window.setTimeout(() => setCopied(false), 2000);
    return () => window.clearTimeout(timer);
  }, [copied]);
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(id);
      setCopied(true);
    } catch {
      // The clipboard can be unavailable in an embedded browser: the id stays selectable text.
    }
  };
  return (
    <span className="approvals-action-id">
      <Typography.Text code copyable={false}>{id}</Typography.Text>
      <Button
        type="text"
        size="small"
        icon={<CopyOutlined aria-hidden />}
        aria-label={t('Copy action id {id}', { id })}
        onClick={() => void copy()}
      />
      <span role="status" aria-live="polite" className="sr-only">{copied ? t('Action id copied') : ''}</span>
    </span>
  );
}

const InspectIcon = lariIcons.inspect;

const TIMELINE_LABELS: Readonly<Record<string, string>> = {
  requested: msg('Requested'),
  approved: msg('Approved'),
  cleared: msg('Queued without approval'),
  denied: msg('Denied'),
  cancelled: msg('Cancelled'),
  started: msg('Started'),
  succeeded: msg('Succeeded'),
  failed: msg('Failed'),
  expired: msg('Expired'),
};

export function timelineLabel(event: string): string {
  return t(TIMELINE_LABELS[event] ?? event);
}

/**
 * The detail drawer of one background action: what was asked, who decided, how it went (timeline), and the result or error. The
 * result is already redacted and capped by the server; a cut result says so and names where the full output is kept.
 */
export function BackgroundActionDrawer({
  action,
  detail,
  loadError,
  userName,
  busy,
  onClose,
  onApprove,
  onDeny,
  onCancel,
  onOpenRun,
}: {
  /** The row the drawer was opened from; shown while the detail loads. */
  action: BackgroundAction;
  detail: BackgroundActionDetail | null;
  loadError?: string | null;
  userName: (id?: string | null) => string;
  busy: boolean;
  onClose: () => void;
  onApprove: (action: BackgroundAction) => void;
  onDeny: (action: BackgroundAction) => void;
  onCancel: (action: BackgroundAction) => void;
  onOpenRun: (runId: string) => void;
}) {
  const shortDate = useShortDateTime();
  const nameArgument = useFrontendHost().chat?.nameApprovalArgument;
  const current = detail?.action ?? action;
  const pending = current.status === 'PendingApproval';
  return (
    <LariDrawer
      title={t('Background action: {tool}', { tool: plainToolLabel(current.toolName) })}
      onClose={onClose}
      width={560}
      footer={current.canCancel || pending ? (
        // Destructive decisions on the left, the one primary decision on the right.
        <Flex justify="space-between" gap="small" wrap className="approvals-drawer-footer">
          <Flex gap="small" wrap>
            {pending && (
              <Button danger icon={<CloseOutlined aria-hidden />} disabled={busy} onClick={() => onDeny(current)}>{t('Deny')}</Button>
            )}
            {current.canCancel && (
              <Button danger disabled={busy} onClick={() => onCancel(current)}>{t('Cancel action')}</Button>
            )}
          </Flex>
          {pending && (
            <Button
              type="primary"
              icon={<CheckOutlined aria-hidden />}
              disabled={!(current.canApprove || current.canSelfApproveWithCode) || busy}
              title={current.canApprove || current.canSelfApproveWithCode ? undefined : approveBlockedText(current)}
              onClick={() => onApprove(current)}
            >
              {t('Approve')}
            </Button>
          )}
        </Flex>
      ) : undefined}
    >
      <Flex vertical gap="middle" aria-label={t('Background action detail')} role="region">
        <Flex gap="small" wrap align="center">
          <BackgroundKindBadge />
          <BackgroundStatusTag status={current.status} />
          {current.requiresPrivilege && <LariStatusTag status="Privileged" labels={{ Privileged: t('Privileged') }} tone="warning" />}
          <Button type="link" size="small" icon={<InspectIcon aria-hidden />} onClick={() => onOpenRun(current.runId)}>{t('View trace')}</Button>
        </Flex>
        <CopyActionId id={current.id} />
        {loadError && <Alert type="warning" showIcon title={loadError} />}
        <Descriptions column={1} size="small" bordered>
          <Descriptions.Item label={t('Tool')}>
            <Flex vertical gap={4} align="flex-start">
              <span>{plainToolLabel(current.toolName)}</span>
              {toolDisplay(current.toolName).isFriendly && <LariCopyChip value={current.toolName} label={t('tool id')} />}
            </Flex>
          </Descriptions.Item>
          <Descriptions.Item label={t('Risk')}>{current.risk ? t(toolRiskLabel(current.risk)) : '—'}</Descriptions.Item>
          <Descriptions.Item label={t('Arguments')}>
            <ApprovalSummary
              arguments={current.arguments}
              summary={current.argumentsSummary}
              truncated={current.argumentsTruncated}
              truncatedFields={current.argumentsTruncatedFields}
              nameValue={nameArgument ? (key, value) => nameArgument({ toolName: current.toolName, key, value }) : undefined}
            />
          </Descriptions.Item>
          <Descriptions.Item label={t('Agent')}>{agentDisplayName(current.agentName) || '—'}</Descriptions.Item>
          <Descriptions.Item label={t('Requested by')}>{current.requestedByName || userName(current.requestedBy)}</Descriptions.Item>
          <Descriptions.Item label={t('Requested')}>{shortDate(current.requestedAt)}</Descriptions.Item>
          {pending && current.expiresAt && (
            <Descriptions.Item label={t('Expires')}>{shortDate(current.expiresAt)}</Descriptions.Item>
          )}
          <Descriptions.Item label={t('Decided by')}>{current.decidedBy ? current.decidedByName || userName(current.decidedBy) : '—'}</Descriptions.Item>
          <Descriptions.Item label={t('Decision reason')}>{current.decisionReason || '—'}</Descriptions.Item>
          <Descriptions.Item label={t('Attempts')}>{current.attempts}</Descriptions.Item>
        </Descriptions>

        <div>
          <LariSectionTitle>{t('Timeline')}</LariSectionTitle>
          {detail ? (
            <Timeline
              items={detail.timeline.map((entry) => ({
                content: (
                  <Flex vertical>
                    <Typography.Text strong>{timelineLabel(entry.event)}</Typography.Text>
                    <Typography.Text type="secondary">
                      {shortDate(entry.at)}{entry.by ? ` · ${userName(entry.by)}` : ''}
                    </Typography.Text>
                    {entry.detail && <Typography.Text className="lari-u-overflow-wrap-anywhere">{entry.detail}</Typography.Text>}
                  </Flex>
                ),
              }))}
            />
          ) : loadError ? null : <LariLoader variant="inline" hiddenLabel={t('Loading timeline')} />}
        </div>

        {current.result && (
          <div>
            <LariCodeBlock label={t('Result')} code={current.result} className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere" />
            {(current.resultTruncated || current.resultReference) && (
              <Typography.Text type="secondary">
                {t('The result is shortened and masked for display.')}
                {current.resultReference ? ` ${t('The full output is kept at {reference}.', { reference: current.resultReference })}` : ''}
              </Typography.Text>
            )}
          </div>
        )}
        {current.error && (
          <Alert
            type="error"
            showIcon
            title={current.errorCode ? t('Error ({code})', { code: current.errorCode }) : t('Error')}
            description={<span className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere">{current.error}</span>}
          />
        )}
      </Flex>
    </LariDrawer>
  );
}
