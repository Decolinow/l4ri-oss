import React from 'react';
import { ClockCircleOutlined, SaveOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { useAdminFormatters } from '../../hooks/useFormatters';
import type {
  SystemStatusApprovals,
  SystemStatusBackup,
  SystemStatusLimits,
  SystemStatusRetentionRow,
  SystemStatusScheduledTrigger,
  SystemStatusThresholds,
} from '../../types';
import { StatusCard } from './StatusCard';
import { describeAge, describeSeconds, severityTone } from './statusSeverity';
import { msg, t, tn } from '../../i18n';

const OUTCOME_LABELS: Record<string, string> = {
  Succeeded: msg('Succeeded'),
  Failed: msg('Failed'),
  Running: msg('Running'),
  Skipped: msg('Skipped'),
  Cancelled: msg('Cancelled'),
};

/** Work that waits for a human in the tenant of the caller: tool-call approvals of paused runs and background actions. */
export function ApprovalsCard({ approvals }: { approvals: SystemStatusApprovals }) {
  const waiting = approvals.pendingApprovals + approvals.backgroundPending;
  return (
    <StatusCard
      id="approvals"
      title={t('Waiting for a decision')}
      icon={<lariIcons.policy aria-hidden />}
      tone={waiting > 0 ? 'info' : 'success'}
      state={waiting > 0 ? t('Waiting') : t('Nothing waiting')}
      value={tn(approvals.pendingApprovals, '{count} approval', '{count} approvals', { count: approvals.pendingApprovals })}
      lines={[
        tn(approvals.backgroundPending, '{count} background action waiting for approval', '{count} background actions waiting for approval', { count: approvals.backgroundPending }),
        t('{queued} queued, {running} running', { queued: approvals.backgroundApproved, running: approvals.backgroundRunning }),
      ]}
    />
  );
}

/** The last run of each scheduled job of the tenant: how it ended, when it started and how long it took. */
export function ScheduledTriggersCard({ triggers }: { triggers: SystemStatusScheduledTrigger[] }) {
  const { formatDate } = useAdminFormatters();
  const failed = triggers.filter((trigger) => trigger.outcome !== 'Succeeded' && trigger.outcome !== 'Running').length;
  return (
    <StatusCard
      id="scheduled-jobs"
      title={t('Scheduled jobs')}
      icon={<ClockCircleOutlined aria-hidden />}
      tone={failed > 0 ? 'error' : 'success'}
      state={failed > 0 ? t('Failing') : t('Healthy')}
      value={tn(triggers.length, '{count} job', '{count} jobs', { count: triggers.length })}
      lines={triggers.map((trigger) => {
        const started = formatDate(trigger.lastStartedAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'short' });
        const took = trigger.lastDurationSeconds === null ? '' : `, ${tn(Math.round(trigger.lastDurationSeconds), '{count} second', '{count} seconds', { count: Math.round(trigger.lastDurationSeconds) })}`;
        const error = trigger.error ? `: ${trigger.error}` : '';
        return `${trigger.name}: ${t(OUTCOME_LABELS[trigger.outcome] ?? trigger.outcome)}, ${started}${took}${error}`;
      })}
    />
  );
}

/** How long the host keeps what it stores, from the options in force. A setting that is off says so. */
export function RetentionCard({ rows }: { rows: SystemStatusRetentionRow[] }) {
  return (
    <StatusCard
      id="retention"
      title={t('Retention')}
      icon={<ClockCircleOutlined aria-hidden />}
      tone="neutral"
      state={t('In force')}
      value={tn(rows.length, '{count} setting', '{count} settings', { count: rows.length })}
      lines={rows.map((row) => `${row.label}: ${describeSeconds(row.seconds)}`)}
    />
  );
}

/** The run and rate limits in force. A duration of zero is no limit. */
export function LimitsCard({ limits }: { limits: SystemStatusLimits }) {
  return (
    <StatusCard
      id="limits"
      title={t('Limits')}
      icon={<lariIcons.parameters aria-hidden />}
      tone="neutral"
      state={t('In force')}
      value={tn(limits.maxIterations, '{count} iteration per run', '{count} iterations per run', { count: limits.maxIterations })}
      lines={[
        t('{calls} tool calls, {parallel} in parallel, delegation depth {depth}', { calls: limits.maxToolCalls, parallel: limits.maxParallelToolCalls, depth: limits.maxDelegationDepth }),
        t('Run: {run}; tool call: {tool}', { run: describeSeconds(limits.maxExecutionDurationSeconds), tool: describeSeconds(limits.maxIndividualToolDurationSeconds) }),
        t('Model stream idle: {duration}', { duration: describeSeconds(limits.modelStreamIdleTimeoutSeconds) }),
        limits.rateLimitingEnabled
          ? t('Rate limit: {runs} run starts and {signIns} sign-in requests per minute', { runs: limits.runsPermitPerMinute, signIns: limits.authPermitPerMinute })
          : t('Rate limiting is off'),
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
  const { formatDate } = useAdminFormatters();
  if (!backup.monitored) {
    return (
      <StatusCard
        id="backup"
        title={t('Last backup')}
        icon={<SaveOutlined aria-hidden />}
        tone="neutral"
        state={t('Not monitored')}
        value={t('Not monitored')}
        lines={[t('No backup directory is mounted into the API. See the operations guide to monitor backups.')]}
      />
    );
  }

  if (!backup.lastBackupAt) {
    return (
      <StatusCard
        id="backup"
        title={t('Last backup')}
        icon={<SaveOutlined aria-hidden />}
        tone="neutral"
        state={t('No backup yet')}
        value={t('None found')}
        lines={[t('The backup directory holds no dump.')]}
      />
    );
  }

  const stateBySeverity = { ok: msg('Recent'), amber: msg('Old'), red: msg('Very old'), unknown: msg('Unknown') } as const;
  return (
    <StatusCard
      id="backup"
      title={t('Last backup')}
      icon={<SaveOutlined aria-hidden />}
      tone={severityTone(backup.severity)}
      state={t(stateBySeverity[backup.severity])}
      value={describeAge(backup.lastBackupAt)}
      lines={[
        formatDate(backup.lastBackupAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'short' }),
        tn(backup.fileCount, '{count} dump', '{count} dumps', { count: backup.fileCount }),
        ...(thresholds ? [t('Amber above {amber} hours, red above {red} hours', { amber: thresholds.backupAmberHours, red: thresholds.backupRedHours })] : []),
      ]}
    />
  );
}
