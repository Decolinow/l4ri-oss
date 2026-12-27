import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import axe from 'axe-core';
import { describe, expect, it, vi } from 'vitest';
import { MediaJobProgressCard } from '../../../../../dist/features/chat/media/MediaJobProgressCard.js';
import { MediaViewerProvider } from '../../../../../dist/features/chat/media/mediaLabels.js';

const job = (overrides: Record<string, unknown> = {}) => ({ jobId: 'job-1', stage: 'lipsync', state: 'running', revision: 1, ...overrides }) as never;

async function violations(element: HTMLElement) {
  // jsdom has no canvas, so colour contrast stays in the browser check.
  return (await axe.run(element, { rules: { 'color-contrast': { enabled: false } } })).violations;
}

describe('MediaJobProgressCard', () => {
  it('shows the friendly stage and a determinate bar when the percent is known', () => {
    render(<MediaJobProgressCard job={job({ percent: 40, message: 'Frame 12 of 30' })} />);
    expect(screen.getByText('Working on it: Animating the video')).toBeInTheDocument();
    const bar = screen.getByLabelText('40 percent complete') as HTMLProgressElement;
    expect(bar.tagName).toBe('PROGRESS');
    expect(bar.value).toBe(40);
    expect(screen.getByText('Frame 12 of 30')).toBeInTheDocument();
    expect(screen.getByRole('status')).toBeInTheDocument();
  });

  it('shows an indeterminate bar without a percent and an unknown stage as sent', () => {
    render(<MediaJobProgressCard job={job({ stage: 'warming-up' })} />);
    expect(screen.getByText('Working on it: warming-up')).toBeInTheDocument();
    const bar = screen.getByLabelText('In progress') as HTMLProgressElement;
    expect(bar.hasAttribute('value')).toBe(false);
  });

  it('shows a failed job with a dismiss button and no bar', () => {
    const onDismiss = vi.fn();
    render(<MediaJobProgressCard job={job({ state: 'failed', message: 'No GPU available' })} onDismiss={onDismiss} />);
    expect(screen.getByText('This job did not finish.')).toBeInTheDocument();
    expect(screen.getByText('No GPU available')).toBeInTheDocument();
    expect(document.querySelector('progress')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /Dismiss/ }));
    expect(onDismiss).toHaveBeenCalledWith('job-1');
  });

  it('shows a canceled job and a running job never has a dismiss button', () => {
    const { rerender } = render(<MediaJobProgressCard job={job({ state: 'canceled' })} onDismiss={vi.fn()} />);
    expect(screen.getByText('This job was canceled.')).toBeInTheDocument();
    rerender(<MediaJobProgressCard job={job()} onDismiss={vi.fn()} />);
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('offers cancellation only for an active job when the host provides a callback', () => {
    const onCancel = vi.fn();
    const { rerender } = render(<MediaJobProgressCard job={job()} onCancel={onCancel} />);
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(onCancel).toHaveBeenCalledWith('job-1');
    rerender(<MediaJobProgressCard job={job({ state: 'failed' })} onCancel={onCancel} />);
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
  });
  it('shows a stalled running job as ended: no bar, no cancel, a dismiss button', () => {
    const onDismiss = vi.fn();
    const onCancel = vi.fn();
    render(<MediaJobProgressCard job={job({ stalled: true, percent: 40 })} onDismiss={onDismiss} onCancel={onCancel} />);
    expect(screen.getByText('This job has stopped reporting progress. It may have been interrupted.')).toBeInTheDocument();
    expect(document.querySelector('progress')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
    expect(document.querySelector('[data-state="stalled"]')).not.toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /Dismiss/ }));
    expect(onDismiss).toHaveBeenCalledWith('job-1');
  });

  it('takes its strings from the host provider and the prop, the prop winning', () => {
    render(
      <MediaViewerProvider jobLabels={{ running: 'Em andamento: {stage}', stages: { lipsync: 'Animando' }, progressValue: '{percent} por cento' }}>
        <MediaJobProgressCard job={job({ percent: 10 })} labels={{ running: 'Trabalhando: {stage}' }} />
      </MediaViewerProvider>,
    );
    expect(screen.getByText('Trabalhando: Animando')).toBeInTheDocument();
    expect(screen.getByLabelText('10 por cento')).toBeInTheDocument();
  });

  it('has no accessibility violations in the running and failed states', async () => {
    const { container, rerender } = render(<MediaJobProgressCard job={job({ percent: 20 })} />);
    expect(await violations(container)).toEqual([]);
    rerender(<MediaJobProgressCard job={job({ state: 'failed' })} onDismiss={vi.fn()} />);
    expect(await violations(container)).toEqual([]);
    rerender(<MediaJobProgressCard job={job({ stalled: true })} onDismiss={vi.fn()} />);
    expect(await violations(container)).toEqual([]);
  });
});
