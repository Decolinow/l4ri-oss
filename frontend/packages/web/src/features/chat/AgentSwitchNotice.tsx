import React from 'react';
import { t } from '../../i18n';

/**
 * The notice above the composer when the chosen agent is not the one the conversation has been with. The conversation keeps its history
 * for the new agent; what it cannot do is carry an execution of the previous agent over, so while that one is running the notice offers
 * to cancel it.
 */
export function AgentSwitchNotice({
  fromName,
  toName,
  isRunning,
  isCancelling,
  onCancelRun,
  onKeepCurrent,
}: {
  /** The agent the conversation has been with. */
  fromName: string;
  /** The agent the next message goes to. */
  toName: string;
  /** An execution of the conversation is still running. */
  isRunning: boolean;
  isCancelling: boolean;
  onCancelRun: () => void;
  /** Goes back to the agent the conversation has been with. */
  onKeepCurrent: () => void;
}) {
  return (
    <div className="agent-switch-notice" role="status" aria-live="polite" data-testid="agent-switch-notice">
      <p className="agent-switch-notice__text">
        <strong>{t('Switching agent.')}</strong> {t('This conversation has been with {from}. Your next message goes to {to}, which reads the earlier messages as history but does not share {from}\'s instructions or tools. A long history is compacted (summarised) to fit the context window of the new agent.', { from: fromName, to: toName })}
      </p>
      {isRunning && (
        <p className="agent-switch-notice__text">
          {t('{from} is still working on the previous message. Cancel it before you send to {to}.', { from: fromName, to: toName })}
        </p>
      )}
      <div className="agent-switch-notice__actions">
        {isRunning && (
          <button type="button" className="agent-switch-notice__button" onClick={onCancelRun} disabled={isCancelling}>
            {isCancelling ? t('Cancelling…') : t('Cancel the running execution')}
          </button>
        )}
        <button type="button" className="agent-switch-notice__button" onClick={onKeepCurrent}>
          {t('Keep {name}', { name: fromName })}
        </button>
      </div>
    </div>
  );
}

export default AgentSwitchNotice;
