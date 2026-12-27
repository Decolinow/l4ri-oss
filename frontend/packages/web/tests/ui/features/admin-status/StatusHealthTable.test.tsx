import React from 'react';
import { describe, expect, it } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { HealthTable } from '../../../../dist/features/admin-status/HealthTable.js';
import { severityTone, describeAge, describeSeconds } from '../../../../dist/features/admin-status/statusSeverity.js';
import { statusReport } from './statusReportFixture.js';

const health = statusReport.host!.health!;
const thresholds = statusReport.host!.thresholds!;

function rowOf(name: string) {
  return screen.getByText(name).closest('tr') as HTMLElement;
}

describe('HealthTable', () => {
  it('renders one row per probe with latency and last healthy', () => {
    render(<HealthTable health={health} thresholds={thresholds} />);

    expect(screen.getAllByRole('row')).toHaveLength(health.items.length + 1);
    const qdrant = rowOf('Qdrant');
    expect(within(qdrant).getByText('12 ms')).toBeInTheDocument();
    expect(within(qdrant).getByText('Healthy')).toBeInTheDocument();
    expect(within(qdrant).getByText('v1.20.2')).toBeInTheDocument();
    // A last healthy time is shown as a date; a probe that never saw the service healthy says so.
    expect(within(qdrant).getByText(/2026/)).toBeInTheDocument();
    expect(within(rowOf('Redis')).getByText('Not since start')).toBeInTheDocument();
    expect(within(rowOf('Loki')).getByText('Not probed yet')).toBeInTheDocument();
  });

  it('an unhealthy row is red and a slow row is amber', () => {
    render(<HealthTable health={health} thresholds={thresholds} />);

    expect(within(rowOf('Redis')).getByText('Not reachable').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'error');
    expect(within(rowOf('Neo4j')).getByText('Healthy').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'warning');
    expect(within(rowOf('Qdrant')).getByText('Healthy').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'success');
    expect(within(rowOf('Loki')).getByText('Not probed yet').closest('.lari-status-tag')).toHaveAttribute('data-tone', 'neutral');
    expect(screen.getByText(/Amber above 500 ms/)).toBeInTheDocument();
  });

  it('says the last healthy time restarts with the process', () => {
    render(<HealthTable health={health} thresholds={thresholds} />);

    expect(screen.getByText(/Probed every 15 seconds/)).toBeInTheDocument();
    expect(screen.getByText(/restarts with the process and is kept per replica/)).toBeInTheDocument();
  });

  it('says so when no dependency is probed', () => {
    render(<HealthTable health={{ ...health, items: [] }} thresholds={null} />);

    expect(screen.getByText('No dependency is probed on this server.')).toBeInTheDocument();
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
  });
});

describe('status severity helpers', () => {
  it('maps the server severity to a tone and nothing else', () => {
    expect(severityTone('ok')).toBe('success');
    expect(severityTone('amber')).toBe('warning');
    expect(severityTone('red')).toBe('error');
    expect(severityTone('unknown')).toBe('neutral');
  });

  it('describes durations and ages in the largest whole unit', () => {
    expect(describeSeconds(86400)).toBe('24 hours');
    expect(describeSeconds(2592000)).toBe('30 days');
    expect(describeSeconds(90)).toBe('90 seconds');
    expect(describeSeconds(600)).toBe('10 minutes');
    expect(describeSeconds(0)).toBe('No limit');
    expect(describeSeconds(null)).toBe('Off');
    const now = new Date('2026-11-26T10:00:00Z').getTime();
    expect(describeAge('2026-11-26T03:00:00Z', now)).toBe('7 hours ago');
    expect(describeAge('2026-11-26T09:59:30Z', now)).toBe('less than a minute ago');
  });
});
