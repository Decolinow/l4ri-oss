import React from 'react';
import { ClockCircleOutlined, SaveOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { useFormatters } from '../../hooks/useFormatters';
import type {
  SystemStatusApprovals,
  SystemStatusBackup,
  SystemStatusLimits,
  SystemStatusRetentionRow,
  SystemStatusThresholds,
} from '../../types';
import { StatusCard, plural } from './StatusCard';
import { describeAge, describeSeconds, severityTone } from './statusSeverity';

/** Work that waits for a human in the tenant of the caller: tool-call approvals of paused runs and background actions. */
export function ApprovalsCard({ approvals }: { approvals: SystemStatusApprovals }) {
  const waiting = approvals.pendingApprovals + approvals.backgroundPending;
  return (
    <StatusCard
      id="approvals"
      title="Waiting for a decision"
      icon={<lariIcons.policy />}
      tone={waiting > 0 ? 'info' : 'success'}
      state={waiting > 0 ? 'Waiting' : 'Nothing waiting'}
      value={plural(approvals.pendingApprovals, 'approval')}
      lines={[
        `${plural(approvals.backgroundPending, 'background action')} waiting for approval`,
        `${approvals.backgroundApproved} queued, ${approvals.backgroundRunning} running`,
      ]}
    />
  );
}

/** How long the host keeps what it stores, from the options in force. A setting that is off says so. */
export function RetentionCard({ rows }: { rows: SystemStatusRetentionRow[] }) {
  return (
    <StatusCard
      id="retention"
      title="Retention"
      icon={<ClockCircleOutlined />}
      tone="neutral"
      state="In force"
      value={plural(rows.length, 'setting')}
      lines={rows.map((row) => `${row.label}: ${describeSeconds(row.seconds)}`)}
    />
  );
}

/** The run and rate limits in force. A duration of zero is no limit. */
export function LimitsCard({ limits }: { limits: SystemStatusLimits }) {
  return (
    <StatusCard
      id="limits"
      title="Limits"
      icon={<lariIcons.parameters />}
      tone="neutral"
      state="In force"
      value={`${limits.maxIterations} iterations per run`}
      lines={[
        `${limits.maxToolCalls} tool calls, ${limits.maxParallelToolCalls} in parallel, delegation depth ${limits.maxDelegationDepth}`,
        `Run: ${describeSeconds(limits.maxExecutionDurationSeconds)}; tool call: ${describeSeconds(limits.maxIndividualToolDurationSeconds)}`,
        `Model stream idle: ${describeSeconds(limits.modelStreamIdleTimeoutSeconds)}`,
        limits.rateLimitingEnabled
          ? `Rate limit: ${limits.runsPermitPerMinute} run starts and ${limits.authPermitPerMinute} sign-in requests per minute`
          : 'Rate limiting is off',
      ]}
    />
  );
}

/** The last backup this install can see: only a mounted backup directory is monitored. */
export function BackupCard({
  backup,
  thresholds,
}: {
  backup: SystemStatusBackup;
  thresholds: SystemStatusThresholds | null;
}) {
  const { formatDate } = useFormatters();
  if (!backup.monitored) {
    return (
      <StatusCard
        id="backup"
        title="Last backup"
        icon={<SaveOutlined />}
        tone="neutral"
        state="Not monitored"
        value="Not monitored"
        lines={['No backup directory is mounted into the API. See the operations guide to monitor backups.']}
      />
    );
  }

  if (!backup.lastBackupAt) {
    return (
      <StatusCard
        id="backup"
        title="Last backup"
        icon={<SaveOutlined />}
        tone="neutral"
        state="No backup yet"
        value="None found"
        lines={['The backup directory holds no dump.']}
      />
    );
  }

  const stateBySeverity = { ok: 'Recent', amber: 'Old', red: 'Very old', unknown: 'Unknown' } as const;
  return (
    <StatusCard
      id="backup"
      title="Last backup"
      icon={<SaveOutlined />}
      tone={severityTone(backup.severity)}
      state={stateBySeverity[backup.severity]}
      value={describeAge(backup.lastBackupAt)}
      lines={[
        formatDate(backup.lastBackupAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'short' }),
        plural(backup.fileCount, 'dump'),
        ...(thresholds ? [`Amber above ${thresholds.backupAmberHours} hours, red above ${thresholds.backupRedHours} hours`] : []),
      ]}
    />
  );
}
