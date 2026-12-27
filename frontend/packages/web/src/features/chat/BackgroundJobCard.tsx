import React from 'react';
import { AlertCircle, Ban, CheckCircle2, Clock, Loader2, ShieldCheck } from 'lucide-react';
import { Progress } from 'antd';
import { BackgroundJobState, ChatTimelineItem } from '../../types';
import { toolLabel } from '../../utils/toolName';
import { t, msg } from '../../i18n';

const humanizeToolName = (name: string | undefined): string => toolLabel(name)
  .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
  .replace(/[._-]+/g, ' ')
  .trim();

const stateLabels: Record<BackgroundJobState, string> = {
  waiting_approval: msg('Waiting for approval'),
  queued: msg('Queued'),
  running: msg('Running'),
  succeeded: msg('Finished'),
  failed: msg('Failed'),
  rejected: msg('Not approved'),
  cancelled: msg('Cancelled'),
  expired: msg('Expired without a decision'),
};

const stateIcon = (state: BackgroundJobState): React.ReactNode => {
  switch (state) {
    case 'running': return <Loader2 size={16} className="spin" />;
    case 'succeeded': return <CheckCircle2 size={16} />;
    case 'failed': return <AlertCircle size={16} />;
    case 'waiting_approval': return <ShieldCheck size={16} />;
    case 'queued': return <Clock size={16} />;
    default: return <Ban size={16} />;
  }
};

/**
 * The card of a long-running background job in the chat: what it is, where it is (waiting, queued, running, finished or ended
 * without running), how far it says it is when the tool reported it, and why it did not finish. It follows one background action,
 * so the chat shows the job moving on its own instead of the person asking the agent again. Provider neutral: the card knows the
 * tool name and the figures the tool reported, nothing about what the tool makes.
 */
export const BackgroundJobCard = ({ item }: { item: ChatTimelineItem }) => {
  const job = item.job;
  if (!job) return null;

  const title = humanizeToolName(job.toolName) || t('Background job');
  const active = job.state === 'running';
  const showBar = active || (job.state === 'succeeded' && job.percent !== undefined);
  const detail = job.state === 'failed' || job.state === 'rejected' || job.state === 'cancelled'
    ? job.reason
    : job.message;

  return (
    <div
      className={`background-job background-job--${job.state}`}
      role="status"
      aria-live={active ? 'polite' : undefined}
      data-state={job.state}
    >
      <span className="background-job__icon" aria-hidden="true">{stateIcon(job.state)}</span>
      <span className="background-job__copy">
        <strong>{title}</strong>
        <span className="background-job__state">{stateLabels[job.state]}</span>
        {detail && <span className="background-job__detail">{detail}</span>}
        {showBar && (
          job.percent === undefined
            ? <Progress percent={100} status="active" showInfo={false} size="small" aria-label={t('{title} in progress', { title })} />
            : <Progress percent={job.percent} size="small" aria-label={`${title} progress`} />
        )}
      </span>
    </div>
  );
};
