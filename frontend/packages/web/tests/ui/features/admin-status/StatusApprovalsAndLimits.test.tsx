import React from 'react';
import { describe, expect, it } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import {
  ApprovalsCard,
  BackupCard,
  LimitsCard,
  RetentionCard,
  ScheduledTriggersCard,
} from '../../../../dist/features/admin-status/ApprovalsAndLimitsCards.js';
import { statusReport } from './statusReportFixture.js';

const host = statusReport.host!;

describe('Approvals, retention, limits and backup cards', () => {
  it('shows the pending approvals and the background actions', () => {
    render(<ApprovalsCard approvals={statusReport.approvals!} />);

    const card = screen.getByTestId('status-card-approvals');
    expect(card).toHaveAttribute('data-tone', 'info');
    expect(within(card).getByText('2 approvals')).toBeInTheDocument();
    expect(within(card).getByText('1 background action waiting for approval')).toBeInTheDocument();
    expect(within(card).getByText('3 queued, 4 running')).toBeInTheDocument();
  });

  it('is calm when nothing waits', () => {
    render(<ApprovalsCard approvals={{ pendingApprovals: 0, backgroundPending: 0, backgroundApproved: 0, backgroundRunning: 0 }} />);

    const card = screen.getByTestId('status-card-approvals');
    expect(card).toHaveAttribute('data-tone', 'success');
    expect(within(card).getByText('Nothing waiting')).toBeInTheDocument();
  });

  it('shows the last run of each scheduled job and flags a failed one', () => {
    render(<ScheduledTriggersCard triggers={[
      { name: 'retention', lastStartedAt: '2026-11-20T12:00:00Z', lastDurationSeconds: 3, outcome: 'Failed', error: 'store down' },
      { name: 'sweep', lastStartedAt: '2026-11-20T12:00:00Z', lastDurationSeconds: null, outcome: 'Running', error: null },
    ]} />);

    const card = screen.getByTestId('status-card-scheduled-jobs');
    expect(card).toHaveAttribute('data-tone', 'error');
    expect(within(card).getByText('2 jobs')).toBeInTheDocument();
    expect(within(card).getByText(/^retention: Failed, .*3 seconds: store down$/)).toBeInTheDocument();
    expect(within(card).getByText(/^sweep: Running, /)).toBeInTheDocument();
  });

  it('lists each retention setting and says when one is off', () => {
    render(<RetentionCard rows={host.retention!} />);

    const card = screen.getByTestId('status-card-retention');
    expect(within(card).getByText('Uploaded agent files: 24 hours')).toBeInTheDocument();
    expect(within(card).getByText('Saved long chat messages: 30 days')).toBeInTheDocument();
    expect(within(card).getByText('Completed run-step records: Off')).toBeInTheDocument();
  });

  it('shows the limits in force and treats zero as no limit', () => {
    render(<LimitsCard limits={host.limits!} />);

    const card = screen.getByTestId('status-card-limits');
    expect(within(card).getByText('40 iterations per run')).toBeInTheDocument();
    expect(within(card).getByText('Run: 30 minutes; tool call: No limit')).toBeInTheDocument();
    expect(within(card).getByText('Rate limit: 30 run starts and 10 sign-in requests per minute')).toBeInTheDocument();
  });

  it('says when rate limiting is off', () => {
    render(<LimitsCard limits={{ ...host.limits!, rateLimitingEnabled: false }} />);

    expect(within(screen.getByTestId('status-card-limits')).getByText('Rate limiting is off')).toBeInTheDocument();
  });

  it('colours the backup from the server severity and prints the thresholds', () => {
    const { rerender } = render(<BackupCard backup={host.backup!} thresholds={host.thresholds} />);
    expect(screen.getByTestId('status-card-backup')).toHaveAttribute('data-tone', 'success');
    expect(screen.getByText('7 dumps')).toBeInTheDocument();
    expect(screen.getByText('Amber above 24 hours, red above 168 hours')).toBeInTheDocument();

    rerender(<BackupCard backup={{ ...host.backup!, severity: 'amber' }} thresholds={host.thresholds} />);
    expect(screen.getByTestId('status-card-backup')).toHaveAttribute('data-tone', 'warning');
    expect(screen.getByText('Old')).toBeInTheDocument();

    rerender(<BackupCard backup={{ ...host.backup!, severity: 'red' }} thresholds={host.thresholds} />);
    expect(screen.getByTestId('status-card-backup')).toHaveAttribute('data-tone', 'error');
    expect(screen.getByText('Very old')).toBeInTheDocument();
  });

  it('says a backup is not monitored, or that none was found', () => {
    const { rerender } = render(
      <BackupCard backup={{ monitored: false, lastBackupAt: null, ageHours: null, fileCount: 0, severity: 'unknown' }} thresholds={null} />,
    );
    expect(screen.getByTestId('status-card-backup')).toHaveAttribute('data-tone', 'neutral');
    expect(screen.getAllByText('Not monitored').length).toBeGreaterThanOrEqual(1);

    rerender(<BackupCard backup={{ monitored: true, lastBackupAt: null, ageHours: null, fileCount: 0, severity: 'unknown' }} thresholds={null} />);
    expect(screen.getByText('No backup yet')).toBeInTheDocument();
  });
});
