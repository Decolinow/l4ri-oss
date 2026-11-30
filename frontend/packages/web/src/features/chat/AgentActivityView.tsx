import React from 'react';
import { AlertCircle, Ban, CheckCircle2, Loader2 } from 'lucide-react';
import { ChatTimelineItem } from '../../types';

/** Displays safe, user-facing lifecycle updates without exposing model reasoning. */
export const AgentActivityView = ({
  item,
  isStreaming,
}: {
  item: ChatTimelineItem;
  isStreaming: boolean;
}) => {
  const failed = item.status === 'failed';
  const cancelled = item.status === 'cancelled';
  const completed = item.status === 'completed';

  return (
    <div
      className={
        failed
          ? 'agent-activity agent-activity--failed'
          : cancelled
            ? 'agent-activity agent-activity--cancelled'
            : completed
              ? 'agent-activity agent-activity--completed'
              : 'agent-activity agent-activity--running'
      }
      role={isStreaming ? 'status' : undefined}
      aria-live={isStreaming ? 'polite' : undefined}
    >
      <span className="agent-activity__icon" aria-hidden="true">
        {failed ? <AlertCircle size={16} /> : cancelled ? <Ban size={16} /> : completed ? <CheckCircle2 size={16} /> : <Loader2 size={16} className="spin" />}
      </span>
      <span className="agent-activity__copy">
        <strong>{failed ? 'Agent stopped' : cancelled ? 'Run cancelled' : completed ? 'Agent finished' : 'Agent activity'}</strong>
        <span>{item.content || 'Preparing the response.'}</span>
      </span>
    </div>
  );
};
