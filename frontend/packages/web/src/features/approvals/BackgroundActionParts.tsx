import React, { useEffect, useState } from 'react';
import { Alert, Button, Descriptions, Flex, Tag, Timeline, Typography } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { CheckOutlined, CloseOutlined, CopyOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { toolRiskLabel } from '../../utils/labels';
import { useFormatters } from '../../hooks/useFormatters';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { toolDisplay, toolLabel } from './toolDisplay';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import {
  BACKGROUND_STATUS_LABELS,
  BACKGROUND_STATUS_TONES,
  type BackgroundAction,
  type BackgroundActionDetail,
  type BackgroundActionStatus,
} from './backgroundActionsApi';

/** The kind badge that tells a background action from an inline approval. */
export function BackgroundKindBadge() {
  return <LariStatusTag status="Background" tone="info" className="approvals-kind-badge" />;
}

export function BackgroundStatusTag({ status }: { status: BackgroundActionStatus }) {
  return <LariStatusTag status={status} labels={BACKGROUND_STATUS_LABELS} toneMap={BACKGROUND_STATUS_TONES} />;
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
        icon={<CopyOutlined />}
        aria-label={`Copy action id ${id}`}
        onClick={() => void copy()}
      />
      <span role="status" aria-live="polite" className="sr-only">{copied ? 'Action id copied' : ''}</span>
    </span>
  );
}

const InspectIcon = lariIcons.inspect;

const TIMELINE_LABELS: Readonly<Record<string, string>> = {
  requested: 'Requested',
  approved: 'Approved',
  cleared: 'Queued without approval',
  denied: 'Denied',
  cancelled: 'Cancelled',
  started: 'Started',
  succeeded: 'Succeeded',
  failed: 'Failed',
  expired: 'Expired',
};

export function timelineLabel(event: string): string {
  return TIMELINE_LABELS[event] ?? event;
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
  const { formatDate } = useFormatters();
  const current = detail?.action ?? action;
  const pending = current.status === 'PendingApproval';
  return (
    <LariDrawer
      title={`Background action: ${toolLabel(current.toolName)}`}
      onClose={onClose}
      width={560}
      footer={current.canCancel || pending ? (
        // Destructive decisions on the left, the one primary decision on the right.
        <Flex justify="space-between" gap="small" wrap className="approvals-drawer-footer">
          <Flex gap="small" wrap>
            {pending && (
              <Button danger icon={<CloseOutlined />} disabled={busy} onClick={() => onDeny(current)}>Deny</Button>
            )}
            {current.canCancel && (
              <Button danger disabled={busy} onClick={() => onCancel(current)}>Cancel action</Button>
            )}
          </Flex>
          {pending && (
            <Button
              type="primary"
              icon={<CheckOutlined />}
              disabled={!current.canApprove || busy}
              title={current.canApprove ? undefined : 'Approving this privileged tool needs the privileged-approval permission.'}
              onClick={() => onApprove(current)}
            >
              Approve
            </Button>
          )}
        </Flex>
      ) : undefined}
    >
      <Flex vertical gap="middle" aria-label="Background action detail" role="region">
        <Flex gap="small" wrap align="center">
          <BackgroundKindBadge />
          <BackgroundStatusTag status={current.status} />
          {current.requiresPrivilege && <LariStatusTag status="Privileged" tone="warning" />}
          <Button type="link" size="small" icon={<InspectIcon />} onClick={() => onOpenRun(current.runId)}>View trace</Button>
        </Flex>
        <CopyActionId id={current.id} />
        {loadError && <Alert type="warning" showIcon title={loadError} />}
        <Descriptions column={1} size="small" bordered>
          <Descriptions.Item label="Tool">
            <Flex vertical gap={4} align="flex-start">
              <span>{toolDisplay(current.toolName).label}</span>
              {toolDisplay(current.toolName).isFriendly && <LariCopyChip value={current.toolName} label="tool id" />}
            </Flex>
          </Descriptions.Item>
          <Descriptions.Item label="Risk">{current.risk ? toolRiskLabel(current.risk) : '—'}</Descriptions.Item>
          <Descriptions.Item label="Arguments">
            <span className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere">{current.argumentsSummary || '—'}</span>
          </Descriptions.Item>
          <Descriptions.Item label="Agent">{current.agentName || '—'}</Descriptions.Item>
          <Descriptions.Item label="Requested by">{userName(current.requestedBy)}</Descriptions.Item>
          <Descriptions.Item label="Requested">{formatDate(current.requestedAt)}</Descriptions.Item>
          {pending && current.expiresAt && (
            <Descriptions.Item label="Expires">{formatDate(current.expiresAt)}</Descriptions.Item>
          )}
          <Descriptions.Item label="Decided by">{current.decidedBy ? userName(current.decidedBy) : '—'}</Descriptions.Item>
          <Descriptions.Item label="Decision reason">{current.decisionReason || '—'}</Descriptions.Item>
          <Descriptions.Item label="Attempts">{current.attempts}</Descriptions.Item>
        </Descriptions>

        <div>
          <Typography.Title level={5}>Timeline</Typography.Title>
          {detail ? (
            <Timeline
              items={detail.timeline.map((entry) => ({
                content: (
                  <Flex vertical>
                    <Typography.Text strong>{timelineLabel(entry.event)}</Typography.Text>
                    <Typography.Text type="secondary">
                      {formatDate(entry.at)}{entry.by ? ` · ${userName(entry.by)}` : ''}
                    </Typography.Text>
                    {entry.detail && <Typography.Text className="lari-u-overflow-wrap-anywhere">{entry.detail}</Typography.Text>}
                  </Flex>
                ),
              }))}
            />
          ) : loadError ? null : <LariLoader variant="inline" hiddenLabel="Loading timeline" />}
        </div>

        {current.result && (
          <div>
            <LariCodeBlock label="Result" code={current.result} className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere" />
            {(current.resultTruncated || current.resultReference) && (
              <Typography.Text type="secondary">
                The result is shortened and masked for display.
                {current.resultReference ? ` The full output is kept at ${current.resultReference}.` : ''}
              </Typography.Text>
            )}
          </div>
        )}
        {current.error && (
          <Alert
            type="error"
            showIcon
            title={current.errorCode ? `Error (${current.errorCode})` : 'Error'}
            description={<span className="lari-u-white-space-pre-wrap lari-u-overflow-wrap-anywhere">{current.error}</span>}
          />
        )}
      </Flex>
    </LariDrawer>
  );
}
