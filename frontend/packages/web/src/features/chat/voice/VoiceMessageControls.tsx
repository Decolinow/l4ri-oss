import React, { useCallback, useEffect, useState } from 'react';
import { Loader2, Mic, Square, Trash2 } from 'lucide-react';
import { Button } from 'antd';
import { LariAlert, LariModal } from '../../../design-system/components';
import { t } from '../../../i18n';
import { useVoiceRecorder } from './useVoiceRecorder';
import { VoiceMessagePlayer } from './VoiceMessagePlayer';
import { clock, transcribe, VoiceError, type ApiFetch, type VoiceNote, type VoiceSetup } from './voiceClient';
import './voice.css';

/** The microphone of the composer and what goes above the message box: recording, transcribing, consent and errors. */
export function useVoiceMessage({ apiFetch, setup, accept, sessionId, disabled, disabledReason, onStart, onTranscript }: {
  apiFetch: ApiFetch;
  setup: VoiceSetup | null;
  accept: () => Promise<void>;
  sessionId: string | null;
  disabled: boolean;
  disabledReason?: string;
  /** Called as the recording starts, so that nothing is being read aloud into the microphone. */
  onStart: () => void;
  onTranscript: (text: string, note: VoiceNote) => void;
}) {
  const [transcribing, setTranscribing] = useState(false);
  const [failure, setFailure] = useState<{ message: string; audio?: Blob } | null>(null);
  const [asking, setAsking] = useState(false);
  const [accepting, setAccepting] = useState(false);

  const send = useCallback(async (audio: Blob) => {
    setFailure(null);
    setTranscribing(true);
    try {
      const transcript = await transcribe(apiFetch, audio, sessionId);
      if (!transcript.text) {
        setFailure({ message: t('No speech was heard in the recording. Record it again, closer to the microphone.') });
        return;
      }
      onTranscript(transcript.text, { audioMediaId: transcript.audioMediaId, localUrl: URL.createObjectURL?.(audio) });
    } catch (error) {
      if (error instanceof VoiceError && error.code === 'voice_consent_required') setAsking(true);
      // The recording is kept so that a passing failure does not make the person say it all again.
      setFailure({ message: error instanceof VoiceError ? error.message : t('Could not reach the server. Try again.'), audio });
    } finally {
      setTranscribing(false);
    }
  }, [apiFetch, sessionId, onTranscript]);

  const recorder = useVoiceRecorder(setup?.limits ?? { maxMessageSeconds: 0, maxMessageBytes: 0 }, (audio) => void send(audio));
  const { isRecording, start, stop } = recorder;

  const toggle = useCallback(() => {
    if (!setup || transcribing) return;
    if (isRecording) {
      stop();
    } else if (!disabled) {
      if (!setup.consentAccepted) {
        setAsking(true);
        return;
      }
      setFailure(null);
      onStart();
      void start();
    }
  }, [setup, transcribing, isRecording, stop, disabled, onStart, start]);

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (!(event.ctrlKey || event.metaKey) || !event.shiftKey || event.key.toLowerCase() !== 'm') return;
      event.preventDefault();
      toggle();
    };
    document.addEventListener('keydown', onKeyDown);
    return () => document.removeEventListener('keydown', onKeyDown);
  }, [toggle]);

  const agree = async () => {
    setAccepting(true);
    try {
      await accept();
      setAsking(false);
      if (!failure?.audio) {
        onStart();
        void start();
      }
    } catch (error) {
      setFailure({ message: error instanceof VoiceError ? error.message : t('Could not reach the server. Try again.') });
      setAsking(false);
    } finally {
      setAccepting(false);
    }
  };

  if (!setup) return { button: null, panel: null };

  const limit = setup.limits.maxMessageSeconds;
  const error = failure?.message ?? recorder.error;
  const label = isRecording ? t('Stop recording') : t('Dictate a voice message');

  return {
    button: (
      <button
        type="button"
        className="icon-button voice-mic"
        aria-pressed={isRecording}
        aria-label={label}
        title={disabled && disabledReason ? disabledReason : `${label} (Ctrl+Shift+M)`}
        onClick={toggle}
        disabled={transcribing || (disabled && !isRecording)}
      >
        {isRecording ? <Square size={17} fill="currentColor" aria-hidden /> : <Mic size={19} aria-hidden />}
        <span className="composer__label">{isRecording ? t('Stop') : t('Dictate')}</span>
      </button>
    ),
    panel: (
      <>
        {isRecording && (
          <div className="voice-recording">
            <span>{t('Recording {time} of {limit}', { time: clock(recorder.seconds), limit: clock(limit) })}</span>
            {recorder.seconds >= limit * 0.8 && <strong role="alert">{t('Close to the limit: finish your message.')}</strong>}
            <button type="button" className="voice-button" onClick={recorder.cancel}>
              <Trash2 size={14} aria-hidden />
              <span>{t('Discard recording')}</span>
            </button>
          </div>
        )}
        {/* Always mounted so that each change of state is announced. */}
        <p className="voice-status" role="status">
          {isRecording ? <span className="voice-sr-only">{t('Recording')}</span> : transcribing ? (
            <><Loader2 size={14} className="spin" aria-hidden /> {t('Turning your audio into text…')}</>
          ) : recorder.stopNotice}
        </p>
        {error && !isRecording && !transcribing && (
          <LariAlert
            className="error-banner composer-alert"
            action={failure?.audio ? { label: t('Try again'), onClick: () => void send(failure.audio!) } : undefined}
          >
            {error}
          </LariAlert>
        )}
        {asking && (
          <VoiceConsentModal accepting={accepting} onClose={() => setAsking(false)} onAccept={agree} />
        )}
      </>
    ),
  };
}

/** The notice accepted once before the microphone is first used. */
export function VoiceConsentModal({ accepting, onClose, onAccept }: { accepting?: boolean; onClose: () => void; onAccept: () => Promise<void> }) {
  return (
    <LariModal
      title={t('Before you use the microphone')}
      onClose={onClose}
      footer={(
        <>
          <Button onClick={onClose}>{t('Not now')}</Button>
          <Button type="primary" loading={accepting} onClick={() => void onAccept()}>{t('Accept and continue')}</Button>
        </>
      )}
    >
      <p>{t('What you record is sent to this system to be turned into text. It is processed by the voice engine your organization chose.')}</p>
      <p>{t('The audio is kept for a limited time, set by your organization, and then deleted. The text stays in the conversation.')}</p>
      <p>{t('You can delete an audio or a conversation at any time. A spoken answer never approves an action.')}</p>
    </LariModal>
  );
}

/** The recording behind the text now in the message box, to be heard before sending. */
export function VoiceDraftPanel({ note, apiFetch, onDiscard }: { note: VoiceNote; apiFetch: ApiFetch; onDiscard: () => void }) {
  return (
    <div className="voice-draft">
      <p className="voice-note">{t('Check the text before sending. You can correct it.')}</p>
      <div className="voice-draft__row">
        <VoiceMessagePlayer note={note} apiFetch={apiFetch} />
        <button type="button" className="voice-button" onClick={onDiscard}>
          <Trash2 size={14} aria-hidden />
          <span>{t('Discard audio and text')}</span>
        </button>
      </div>
    </div>
  );
}
