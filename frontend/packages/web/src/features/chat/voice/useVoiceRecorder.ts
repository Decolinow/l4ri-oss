import { useCallback, useEffect, useRef, useState } from 'react';
import { t } from '../../../i18n';
import { clock, type VoiceLimits } from './voiceClient';

const TYPES = ['audio/webm;codecs=opus', 'audio/mp4', 'audio/ogg;codecs=opus'];
// The next one-second chunk must still fit, so the recording stops this far below the size limit.
const SIZE_MARGIN_BYTES = 64 * 1024;

function explain(error: unknown): string {
  const name = (error as { name?: string })?.name;
  if (name === 'NotAllowedError' || name === 'SecurityError') {
    return t('The microphone is blocked. Allow it in the browser settings for this page and try again.');
  }
  if (name === 'NotFoundError') return t('No microphone was found on this device.');
  return t('The microphone could not be started. Close other programs that are using it and try again.');
}

function unsupported(): string | null {
  if (window.isSecureContext === false) return t('The microphone only works on a secure page (HTTPS). Ask an administrator to open the console over HTTPS.');
  if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined') return t('This browser cannot record audio.');
  return null;
}

/** Records one message and stops by itself at the limit, saying so. */
export function useVoiceRecorder(limits: VoiceLimits, onRecorded: (audio: Blob) => void) {
  const [isRecording, setIsRecording] = useState(false);
  const [seconds, setSeconds] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [stopNotice, setStopNotice] = useState<string | null>(null);
  const sessionRef = useRef<{ recorder: MediaRecorder; keep: boolean; timer: number } | null>(null);
  const startingRef = useRef(false);
  const onRecordedRef = useRef(onRecorded);
  onRecordedRef.current = onRecorded;

  const finish = useCallback((keep: boolean) => {
    const session = sessionRef.current;
    if (!session) return;
    sessionRef.current = null;
    session.keep = keep;
    window.clearInterval(session.timer);
    setIsRecording(false);
    if (session.recorder.state !== 'inactive') session.recorder.stop();
  }, []);

  useEffect(() => () => finish(false), [finish]);

  const start = useCallback(async () => {
    if (sessionRef.current || startingRef.current) return;
    setError(null);
    setStopNotice(null);
    const reason = unsupported();
    if (reason) {
      setError(reason);
      return;
    }
    startingRef.current = true;
    try {
      const stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
      const type = TYPES.find((candidate) => MediaRecorder.isTypeSupported?.(candidate));
      const recorder = new MediaRecorder(stream, type ? { mimeType: type } : undefined);
      const chunks: Blob[] = [];
      let bytes = 0;
      const startedAt = Date.now();
      const session = { recorder, keep: false, timer: 0 };
      recorder.ondataavailable = (event) => {
        if (!event.data.size) return;
        chunks.push(event.data);
        bytes += event.data.size;
        if (sessionRef.current === session && bytes >= limits.maxMessageBytes - SIZE_MARGIN_BYTES) {
          setStopNotice(t('The recording stopped at the size limit. What you said until then was kept.'));
          finish(true);
        }
      };
      recorder.onstop = () => {
        stream.getTracks().forEach((track) => track.stop());
        if (session.keep) onRecordedRef.current(new Blob(chunks, { type: recorder.mimeType || type || 'audio/webm' }));
      };
      sessionRef.current = session;
      recorder.start(1000);
      setSeconds(0);
      setIsRecording(true);
      session.timer = window.setInterval(() => {
        const elapsed = (Date.now() - startedAt) / 1000;
        setSeconds(Math.min(Math.floor(elapsed), limits.maxMessageSeconds));
        // A moment early, so that the file is never longer than the server accepts.
        if (elapsed >= limits.maxMessageSeconds - 0.3) {
          setStopNotice(t('The recording stopped at the limit of {limit}. What you said until then was kept.', { limit: clock(limits.maxMessageSeconds) }));
          finish(true);
        }
      }, 200);
    } catch (failure) {
      setError(explain(failure));
    } finally {
      startingRef.current = false;
    }
  }, [finish, limits.maxMessageBytes, limits.maxMessageSeconds]);

  const stop = useCallback(() => finish(true), [finish]);
  const cancel = useCallback(() => finish(false), [finish]);

  return { isRecording, seconds, error, stopNotice, start, stop, cancel };
}
