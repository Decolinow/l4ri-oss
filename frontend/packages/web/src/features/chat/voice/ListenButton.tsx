import React, { useContext } from 'react';
import { Loader2, Square, Volume2 } from 'lucide-react';
import { t } from '../../../i18n';
import { VoiceContext } from './VoiceContext';
import './voice.css';

export function ListenButton({ messageId, text }: { messageId: string; text: string }) {
  const voice = useContext(VoiceContext);
  if (!voice) return null;
  const { state, play, stop } = voice.speech;
  const mine = state.messageId === messageId;
  const active = mine && state.status !== 'idle';
  return (
    <div className="voice-listen">
      <button
        type="button"
        className="voice-button"
        aria-pressed={active}
        onClick={() => (active ? stop() : void play(messageId, text))}
      >
        {!active && <Volume2 size={14} aria-hidden />}
        {active && state.status === 'loading' && <Loader2 size={14} className="spin" aria-hidden />}
        {active && state.status === 'playing' && <Square size={12} fill="currentColor" aria-hidden />}
        <span>{active ? t('Stop') : t('Listen')}</span>
      </button>
      <span className="voice-listen__status" role="status">
        {active && state.status === 'loading' ? t('Preparing the audio…') : mine ? state.notice : ''}
      </span>
    </div>
  );
}
