import React from 'react';
import { AudioLines, Brain, Ear, Loader2, Mic, Volume2 } from 'lucide-react';
import { LariAlert } from '../../../../design-system/components';
import { msg, t } from '../../../../i18n';
import type { ConversationPhase, useVoiceConversation } from './useVoiceConversation';
import './conversation.css';

const PHASES: Record<Exclude<ConversationPhase, 'off'>, { label: string; Icon: typeof Mic }> = {
  starting: { label: msg('Turning the microphone on…'), Icon: Loader2 },
  listening: { label: msg('Listening: you can speak'), Icon: Ear },
  hearing: { label: msg('Hearing you'), Icon: AudioLines },
  transcribing: { label: msg('Understanding what you said'), Icon: Loader2 },
  thinking: { label: msg('The assistant is thinking'), Icon: Brain },
  speaking: { label: msg('The assistant is speaking'), Icon: Volume2 },
};

/** The state of the conversation, above the message box. While the microphone is on, it says so. */
export function ConversationStrip({ conversation, decisionOpen = false }: {
  conversation: ReturnType<typeof useVoiceConversation>;
  /** A decision waits on screen: on a phone the panel shrinks so it does not cover the buttons of the card. */
  decisionOpen?: boolean;
}) {
  const { phase, partial, notice } = conversation;
  if (phase === 'off') return notice ? <LariAlert className="error-banner composer-alert" tone="note">{notice}</LariAlert> : null;
  const { label, Icon } = PHASES[phase];
  return (
    <section className={decisionOpen ? 'voice-conversation voice-conversation--compact' : 'voice-conversation'} aria-label={t('Voice conversation')}>
      <div className="voice-conversation__row">
        {phase !== 'starting' && (
          <strong className="voice-conversation__mic">
            <span className="voice-conversation__dot" aria-hidden />
            <Mic size={14} aria-hidden />
            {t('Microphone on')}
          </strong>
        )}
        <span className="voice-conversation__state" role="status">
          <Icon size={15} aria-hidden className={Icon === Loader2 ? 'spin' : undefined} />
          {t(label)}
        </span>
      </div>
      {partial && <p className="voice-conversation__partial">{partial}</p>}
      {notice && <p className="voice-note" role="alert">{notice}</p>}
      <div className="voice-conversation__row">
        {(phase === 'speaking' || phase === 'thinking') && (
          <button type="button" className="voice-button" onClick={conversation.interrupt}>{t('Stop speaking')}</button>
        )}
        <button type="button" className="voice-button" onClick={() => conversation.stop()} title="Esc">{t('End conversation')}</button>
        <label className="voice-conversation__option">
          <input
            type="checkbox"
            checked={conversation.interruptBySpeaking}
            onChange={(event) => conversation.setInterruptBySpeaking(event.target.checked)}
          />
          {t('Interrupt by speaking (turn off if the assistant hears itself; headphones help)')}
        </label>
      </div>
    </section>
  );
}
