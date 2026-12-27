import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { t } from '../../../i18n';
import { dropAudio, segmentAudio } from './segmentAudio';
import { speak, VoiceError, type ApiFetch, type SpokenSegment } from './voiceClient';

export interface SpeechState {
  /** The message being read, or the one the notice is about. */
  messageId: string | null;
  status: 'idle' | 'loading' | 'playing';
  notice?: string;
}

const IDLE: SpeechState = { messageId: null, status: 'idle' };

/** Reads one reply at a time, sentence by sentence. Starting another, or stopping, cancels the request and the sound. */
export function useSpeechPlayer(apiFetch: ApiFetch) {
  const [state, setState] = useState<SpeechState>(IDLE);
  const activeRef = useRef<{ controller: AbortController; audio: HTMLAudioElement | null } | null>(null);

  const silence = useCallback(() => {
    const active = activeRef.current;
    activeRef.current = null;
    active?.controller.abort();
    dropAudio(active?.audio);
  }, []);

  const stop = useCallback(() => {
    silence();
    setState(IDLE);
  }, [silence]);

  useEffect(() => silence, [silence]);

  const play = useCallback(async (messageId: string, text: string) => {
    silence();
    const active = { controller: new AbortController(), audio: null as HTMLAudioElement | null };
    activeRef.current = active;
    const current = () => activeRef.current === active;
    const queue: SpokenSegment[] = [];
    let received = false;
    let failure: string | undefined;
    let restNotRead = false;

    const finish = () => {
      if (!current()) return;
      activeRef.current = null;
      dropAudio(active.audio);
      const notice = failure ?? (restNotRead ? t('Part of this answer was not read because it passed the limit. The full text is above.') : undefined);
      setState(notice ? { messageId, status: 'idle', notice } : IDLE);
    };

    const next = () => {
      if (!current() || active.audio) return;
      const segment = queue.shift();
      if (!segment) {
        if (received) finish();
        return;
      }
      const audio = segmentAudio(segment);
      active.audio = audio;
      audio.onended = () => { active.audio = null; dropAudio(audio); next(); };
      audio.onerror = () => {
        failure = t('This browser could not play the audio.');
        active.controller.abort();
        finish();
      };
      setState({ messageId, status: 'playing' });
      void Promise.resolve(audio.play()).catch(() => {
        if (!current()) return;
        failure = t('The browser blocked the sound. Press Listen to hear the answer.');
        active.controller.abort();
        finish();
      });
    };

    setState({ messageId, status: 'loading' });
    try {
      const any = await speak(apiFetch, text, active.controller.signal, (segment) => {
        restNotRead ||= segment.restNotRead === true;
        queue.push(segment);
        next();
      });
      if (!any) failure = t('There is nothing to read aloud in this answer.');
    } catch (error) {
      if (active.controller.signal.aborted) return;
      failure = error instanceof VoiceError ? error.message : t('The voice request failed. Try again.');
    }
    received = true;
    next();
  }, [apiFetch, silence]);

  return useMemo(() => ({ state, play, stop }), [state, play, stop]);
}
