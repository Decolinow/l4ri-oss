import React from 'react';
import { AlertCircle, Loader2, X } from 'lucide-react';
import { Button } from 'antd';
import { MediaJobProgress } from './jobProgress';
import { MediaJobLabels, resolveJobLabels } from './jobLabels';
import { fillLabel, useMediaViewerContext } from './mediaLabels';
import './mediaJobProgress.css';
import { t } from '../../../i18n';

export interface MediaJobProgressCardProps {
  job: MediaJobProgress;
  /** Replaces library strings for this card, on top of the ones from `MediaViewerProvider`. */
  labels?: Partial<MediaJobLabels>;
  /** Called when the person dismisses a failed, canceled or stalled job. Without it the card has no dismiss button. */
  onDismiss?: (jobId: string) => void;
  /** Called to request cancellation of a running job, when the host supports it. */
  onCancel?: (jobId: string) => void;
  className?: string;
}

/**
 * A small card in the conversation for a long job: the phase it is in, a progress bar (indeterminate when the percent is not known), the
 * host's short note, and the failed and canceled states. The text is announced politely as it changes.
 */
export function MediaJobProgressCard({ job, labels, onDismiss, onCancel, className }: MediaJobProgressCardProps) {
  const context = useMediaViewerContext();
  const text = resolveJobLabels(context.jobLabels, labels);
  const stage = text.stages[job.stage] ?? job.stage;
  const stalled = job.state === 'running' && job.stalled === true;
  const ended = job.state === 'failed' || job.state === 'canceled' || stalled;
  const heading = job.state === 'failed'
    ? text.failed
    : job.state === 'canceled'
      ? text.canceled
      : stalled
        ? text.stalled
        : fillLabel(text.running, { stage });
  const known = job.percent !== undefined;
  const barLabel = known ? fillLabel(text.progressValue, { percent: Math.round(job.percent as number) }) : text.progressUnknown;

  return (
    <section
      className={['lari-job', ended ? 'lari-job--ended' : '', className ?? ''].filter(Boolean).join(' ')}
      aria-label={text.region}
      data-job-id={job.jobId}
      data-state={stalled ? 'stalled' : job.state}
    >
      <div className="lari-job__row" role="status" aria-live="polite">
        {ended ? <AlertCircle className="lari-job__icon" size={16} aria-hidden="true" /> : <Loader2 className="lari-job__icon lari-job__spin" size={16} aria-hidden="true" />}
        <span className="lari-job__heading">{heading}</span>
        {job.state === 'running' && !stalled && onCancel && (
          <Button type="text" size="small" onClick={() => onCancel(job.jobId)}>{text.cancel ?? t('Cancel')}</Button>
        )}
        {ended && onDismiss && (
          <Button type="text" size="small" className="lari-job__dismiss" icon={<X size={14} aria-hidden="true" />} onClick={() => onDismiss(job.jobId)}>
            {text.dismiss}
          </Button>
        )}
      </div>
      {!ended && (
        known
          ? <progress className="lari-job__bar" max={100} value={job.percent} aria-label={barLabel} />
          : <progress className="lari-job__bar" aria-label={barLabel} />
      )}
      {job.message && <p className="lari-job__message">{job.message}</p>}
    </section>
  );
}
