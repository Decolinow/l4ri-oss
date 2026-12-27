import React from 'react';
import { AlertCircle, Ban, CheckCircle2, Loader2, MessageCircleQuestion, ShieldCheck } from 'lucide-react';
import { ChatTimelineItem } from '../../types';
import { RUN_WAIT_LABELS, type RunWait } from './runWaiting';
import { t, msg } from '../../i18n';
import { getLanguage } from '../../i18n';
import { guardrailChatText } from '../../utils/guardrailMessage';

const WAIT_NOTES: Readonly<Record<RunWait, string>> = {
  pending_approval: msg('The run is paused until you approve or deny.'),
  awaiting_input: msg('The run is paused until you answer or skip.'),
};

/** Displays safe, user-facing lifecycle updates without exposing model reasoning. */
export const AgentActivityView = ({
  item,
  isStreaming,
  runWait,
}: {
  item: ChatTimelineItem;
  isStreaming: boolean;
  /** What the run is stopped on, if anything; it only changes a card of a run that has not ended. */
  runWait?: RunWait;
}) => {
  const failed = item.status === 'failed';
  const cancelled = item.status === 'cancelled';
  const completed = item.status === 'completed';
  const refused = item.status === 'rejected';
  const waiting = failed || cancelled || completed || refused ? undefined : runWait;

  return (
    <div
      className={
        failed
          ? 'agent-activity agent-activity--failed'
          : cancelled || refused
            ? 'agent-activity agent-activity--cancelled'
            : completed
              ? 'agent-activity agent-activity--completed'
              : waiting
                ? 'agent-activity agent-activity--waiting'
                : 'agent-activity agent-activity--running'
      }
      role={isStreaming ? 'status' : undefined}
      aria-live={isStreaming ? 'polite' : undefined}
    >
      <span className="agent-activity__icon" aria-hidden="true">
        {failed ? <AlertCircle size={16} /> : cancelled || refused ? <Ban size={16} /> : completed ? <CheckCircle2 size={16} /> : waiting === 'pending_approval' ? <ShieldCheck size={16} /> : waiting ? <MessageCircleQuestion size={16} /> : <Loader2 size={16} className="spin" />}
      </span>
      <span className="agent-activity__copy">
        <strong>{failed ? t('Agent stopped') : cancelled ? t('Run cancelled') : refused ? t('Stopped by you') : completed ? t('Agent finished') : waiting ? t(RUN_WAIT_LABELS[waiting]) : t('Agent activity')}</strong>
        <span>{waiting ? t(WAIT_NOTES[waiting]) : guardrailChatText(item.content || t('Preparing the response.'), getLanguage())}</span>
      </span>
    </div>
  );
};
