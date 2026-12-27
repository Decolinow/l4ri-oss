import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { BackgroundJobCard } from '../../../../dist/features/chat/BackgroundJobCard.js';
import { groupTimelineActions } from '../../../../dist/features/chat/AgentActionGroupView.js';

type State = 'waiting_approval' | 'queued' | 'running' | 'succeeded' | 'failed' | 'rejected' | 'cancelled' | 'expired';

const jobItem = (job: { state: State; percent?: number; message?: string; reason?: string; toolName?: string }) => ({
  id: 'job-bga_1',
  kind: 'job' as const,
  sequence: 5,
  job: { actionId: 'bga_1', toolName: 'render_video', ...job },
});

describe('the background job card', () => {
  it('shows a running job with its tool, the step and a progress bar at the reported percent', () => {
    render(<BackgroundJobCard item={jobItem({ state: 'running', percent: 40, message: 'Rendering frames' })} />);

    expect(screen.getByText('render video')).toBeInTheDocument();
    expect(screen.getByText('Running')).toBeInTheDocument();
    expect(screen.getByText('Rendering frames')).toBeInTheDocument();
    const bar = screen.getByRole('progressbar');
    expect(bar).toHaveAttribute('aria-valuenow', '40');
  });

  it('shows an indeterminate bar for a running job that reported no percent', () => {
    render(<BackgroundJobCard item={jobItem({ state: 'running' })} />);

    expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '100');
    expect(screen.getByRole('status')).toHaveAttribute('aria-live', 'polite');
  });

  it('shows no bar before the job runs and says what it waits for', () => {
    const { rerender } = render(<BackgroundJobCard item={jobItem({ state: 'waiting_approval' })} />);
    expect(screen.getByText('Waiting for approval')).toBeInTheDocument();
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();

    rerender(<BackgroundJobCard item={jobItem({ state: 'queued' })} />);
    expect(screen.getByText('Queued')).toBeInTheDocument();
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();
  });

  it('shows a finished job as finished with a full bar when it had reported progress', () => {
    const { container } = render(<BackgroundJobCard item={jobItem({ state: 'succeeded', percent: 100 })} />);

    expect(screen.getByText('Finished')).toBeInTheDocument();
    expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '100');
    expect(container.querySelector('.background-job--succeeded')).not.toBeNull();
    expect(screen.getByRole('status')).not.toHaveAttribute('aria-live');
  });

  it('shows why a failed job failed and never a bar', () => {
    const { container } = render(<BackgroundJobCard item={jobItem({ state: 'failed', reason: 'The render timed out.', message: 'old step' })} />);

    expect(screen.getByText('Failed')).toBeInTheDocument();
    expect(screen.getByText('The render timed out.')).toBeInTheDocument();
    expect(screen.queryByText('old step')).not.toBeInTheDocument();
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();
    expect(container.querySelector('.background-job--failed')).not.toBeNull();
  });

  it.each([
    ['rejected', 'Not approved'],
    ['cancelled', 'Cancelled'],
    ['expired', 'Expired without a decision'],
  ] as const)('shows a job that ended without running as %s', (state, label) => {
    render(<BackgroundJobCard item={jobItem({ state })} />);

    expect(screen.getByText(label)).toBeInTheDocument();
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();
  });

  it('falls back to a generic name when the tool name is unknown, and renders nothing for an item without a job', () => {
    const { container, rerender } = render(<BackgroundJobCard item={jobItem({ state: 'queued', toolName: undefined })} />);
    expect(screen.getByText('Background job')).toBeInTheDocument();

    rerender(<BackgroundJobCard item={{ id: 'x', kind: 'job', sequence: 1 }} />);
    expect(container.firstChild).toBeNull();
  });
});

describe('grouping the timeline around a background job', () => {
  it('keeps the job card out of the collapsed activity groups', () => {
    const activity = { id: 'a1', kind: 'activity' as const, sequence: 1, content: 'Working', status: 'running' as const };
    const tool = { id: 't1', kind: 'tool' as const, sequence: 3, toolCallId: 'c1' };
    const entries = groupTimelineActions([activity, jobItem({ state: 'running' }), tool]);

    expect(entries.map((entry) => entry.kind)).toEqual(['action-group', 'timeline-item', 'action-group']);
    expect(entries[1].kind === 'timeline-item' && entries[1].item.kind).toBe('job');
  });
});
