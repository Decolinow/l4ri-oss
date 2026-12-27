import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { HubConnection } from '@microsoft/signalr';
import { t } from '../../../../i18n';
import { API_URL } from '../../../../services/http/api';
import { fetchHubTicket } from '../../../../services/realtime/hubTicket';
import { loadSignalR } from '../../../../services/realtime/signalr';
import { dropAudio, segmentAudio } from '../segmentAudio';
import { describeRefusal } from '../voiceClient';
import { openMicrophone, type Microphone } from './microphone';
import { toBase64, toPcm16 } from './pcm';
import { recordTiming } from './timings';
import { createVad, rms } from './vad';

export type ConversationPhase = 'off' | 'starting' | 'listening' | 'hearing' | 'transcribing' | 'thinking' | 'speaking';

/** Whether the chat can take a new message now. */
export type ChatReadiness = 'ready' | 'busy' | 'approval';

// Kept from before the voice was recognized, so that the first syllable is not lost.
const PRE_ROLL_MS = 300;
// About 100 ms of 16 kHz audio per call.
const CHUNK_BYTES = 3200;
// Raises the bar while the assistant speaks, so that what is left of its own voice does not interrupt it.
const ECHO_BOOST = 2;
const INTERRUPT_KEY = 'lari.voice.interruptBySpeaking';

interface Info {
  sampleRate: number;
  maxChunkBytes: number;
  endOfSpeechSilenceMilliseconds: number;
  maxUtteranceSeconds: number;
}

interface Final { turnId: string; text: string; origin?: unknown; engine?: string }
interface Segment { runId: string; audio: string; contentType: string; engine?: string }

interface Live {
  connection: HubConnection | null;
  microphone: Microphone | null;
  info: Info | null;
  vad: ReturnType<typeof createVad> | null;
  preRoll: { bytes: Uint8Array; ms: number }[];
  chunk: Uint8Array[];
  chunkBytes: number;
  utteranceMs: number;
  /** Utterances sent whose transcript has not arrived. */
  outstanding: number;
  /** What was said and not yet sent to the assistant. */
  said: string[];
  origin: number;
  /** Raised by each interruption, so that the answer of a run it replaced is not read. */
  epoch: number;
  runId: string | null;
  queue: Segment[];
  audio: HTMLAudioElement | null;
  endedAt: number;
  turnId: string | null;
  awaitingSound: boolean;
  sttEngine: string;
  ttsEngine: string;
}

const freshLive = (): Live => ({
  connection: null, microphone: null, info: null, vad: null, preRoll: [], chunk: [], chunkBytes: 0, utteranceMs: 0,
  outstanding: 0, said: [], origin: 1, epoch: 0, runId: null, queue: [], audio: null, endedAt: 0, turnId: null,
  awaitingSound: false, sttEngine: '', ttsEngine: '',
});

function explain(error: unknown): string {
  const name = (error as { name?: string })?.name;
  if (name === 'NotAllowedError' || name === 'SecurityError') return t('The microphone is blocked. Allow it in the browser settings for this page and try again.');
  if (name === 'NotFoundError') return t('No microphone was found on this device.');
  const code = /voice_[a-z_]+/.exec((error as Error)?.message ?? '')?.[0];
  if (code === 'voice_consent_required') return t('Accept the voice notice before starting a conversation.');
  if (code === 'voice_not_configured') return t('Conversation mode is not set up on this server.');
  if (code) return describeRefusal({ code });
  return t('The conversation could not start. Check the connection and try again.');
}

export function useVoiceConversation({ accessToken, baseUrl = API_URL, sessionId, chat, sendTurn }: {
  accessToken: string | null;
  baseUrl?: string;
  sessionId: string | null;
  chat: ChatReadiness;
  /** Sends what was said as a chat message and returns the run that answers it, or null when it could not be sent. */
  sendTurn: (text: string, origin: number) => Promise<string | null>;
}) {
  const [phase, setPhase] = useState<ConversationPhase>('off');
  const [partial, setPartial] = useState('');
  const [notice, setNotice] = useState<string | null>(null);
  const [interruptBySpeaking, setInterruptState] = useState(() => window.localStorage.getItem(INTERRUPT_KEY) !== 'false');
  const liveRef = useRef<Live | null>(null);
  const interruptRef = useRef(interruptBySpeaking);
  interruptRef.current = interruptBySpeaking;
  const chatRef = useRef(chat);
  chatRef.current = chat;
  const sendTurnRef = useRef(sendTurn);
  sendTurnRef.current = sendTurn;
  const sendingRef = useRef(false);

  const setInterruptBySpeaking = useCallback((value: boolean) => {
    window.localStorage.setItem(INTERRUPT_KEY, String(value));
    setInterruptState(value);
  }, []);

  /** Shows the phase that follows from what is going on. */
  const rest = useCallback((live: Live, waiting: ConversationPhase = 'listening') => {
    if (liveRef.current !== live) return;
    setPhase(live.vad?.speaking ? 'hearing' : live.audio ? 'speaking' : live.outstanding > 0 ? 'transcribing' : waiting);
  }, []);

  const release = useCallback(() => {
    const live = liveRef.current;
    liveRef.current = null;
    if (!live) return;
    live.microphone?.close();
    dropAudio(live.audio);
    const connection = live.connection;
    if (connection) void Promise.resolve(connection.invoke('StopSession')).catch(() => undefined).then(() => connection.stop()).catch(() => undefined);
  }, []);

  const stop = useCallback((reason?: string) => {
    release();
    setPhase('off');
    setPartial('');
    setNotice(reason ?? null);
  }, [release]);

  const silence = useCallback((live: Live) => {
    live.epoch += 1;
    live.runId = null;
    live.queue = [];
    live.awaitingSound = false;
    dropAudio(live.audio);
    live.audio = null;
  }, []);

  /** Stops what the assistant is saying; the text of the answer goes on. */
  const interrupt = useCallback(() => {
    const live = liveRef.current;
    if (!live) return;
    silence(live);
    void live.connection?.invoke('Interrupt').catch(() => undefined);
    rest(live);
  }, [silence, rest]);

  const playNext = useCallback((live: Live) => {
    if (liveRef.current !== live || live.audio) return;
    const segment = live.queue.shift();
    if (!segment) {
      rest(live);
      return;
    }
    const audio = segmentAudio(segment);
    live.audio = audio;
    const next = () => {
      if (live.audio !== audio) return;
      live.audio = null;
      dropAudio(audio);
      playNext(live);
    };
    audio.onended = next;
    audio.onerror = () => {
      setNotice(t('This browser could not play the audio.'));
      next();
    };
    setPhase('speaking');
    void Promise.resolve(audio.play()).then(() => {
      if (!live.awaitingSound || live.audio !== audio) return;
      live.awaitingSound = false;
      void live.connection?.invoke('ReportTiming', live.turnId, 'voice.playback_start', Date.now() - live.endedAt).catch(() => undefined);
    }).catch(() => {
      if (live.audio !== audio) return;
      setNotice(t('The browser blocked the sound. The answer is written in the conversation.'));
      next();
    });
  }, [rest]);

  const flush = useCallback(async (live: Live) => {
    if (liveRef.current !== live || sendingRef.current || !live.said.length || live.outstanding > 0 || live.vad?.speaking) return;
    if (chatRef.current === 'approval') {
      live.said = [];
      setNotice(t('Approve or refuse the request on the screen before going on. Voice never approves an action.'));
      rest(live);
      return;
    }
    if (chatRef.current === 'busy') {
      setNotice(t('Waiting for the previous answer to finish before sending what you said.'));
      rest(live, 'thinking');
      return;
    }
    const text = live.said.join(' ');
    live.said = [];
    const epoch = live.epoch;
    sendingRef.current = true;
    setNotice(null);
    setPhase('thinking');
    const runId = await sendTurnRef.current(text, live.origin).catch(() => null);
    if (liveRef.current !== live) return;
    sendingRef.current = false;
    if (!runId) {
      setNotice(t('What you said could not be sent: "{text}". Say it again.', { text }));
      rest(live);
      return;
    }
    if (live.epoch !== epoch) {
      void flush(live);
      return;
    }
    live.runId = runId;
    live.awaitingSound = true;
    void live.connection?.invoke('SpeakRun', runId, live.turnId).catch(() => {
      setNotice(t('The answer could not be read aloud. It is written in the conversation.'));
      rest(live);
    });
  }, [rest]);

  // A turn that waited for the chat goes as soon as it can.
  useEffect(() => {
    const live = liveRef.current;
    if (live) void flush(live);
  }, [chat, flush]);

  const sendChunk = useCallback((live: Live) => {
    if (!live.chunkBytes) return;
    const audio = toBase64(live.chunk);
    live.chunk = [];
    live.chunkBytes = 0;
    void live.connection?.send('SendAudio', audio).catch(() => undefined);
  }, []);

  const append = useCallback((live: Live, bytes: Uint8Array, ms: number) => {
    live.chunk.push(bytes);
    live.chunkBytes += bytes.length;
    live.utteranceMs += ms;
    // Sent before one more frame could pass what one call may carry.
    if (live.chunkBytes >= Math.min(CHUNK_BYTES, live.info!.maxChunkBytes - bytes.length)) sendChunk(live);
  }, [sendChunk]);

  const endUtterance = useCallback((live: Live, silenceMs: number) => {
    sendChunk(live);
    live.endedAt = Date.now() - silenceMs;
    live.utteranceMs = 0;
    live.outstanding += 1;
    setPhase('transcribing');
    const lost = () => {
      live.outstanding = Math.max(0, live.outstanding - 1);
      rest(live);
      void flush(live);
    };
    void live.connection?.invoke('EndUtterance').then((turnId: string | null) => {
      if (!turnId) {
        lost();
        return;
      }
      live.turnId = turnId;
      void live.connection?.invoke('ReportTiming', turnId, 'voice.vad_end', silenceMs).catch(() => undefined);
    }).catch(lost);
  }, [sendChunk, rest, flush]);

  const onFrame = useCallback((live: Live, samples: Float32Array) => {
    if (liveRef.current !== live || !live.info || !live.vad || !live.microphone) return;
    const rate = live.microphone.sampleRate;
    const ms = (samples.length / rate) * 1000;
    const playing = live.audio !== null;
    if (playing && !interruptRef.current && !live.vad.speaking) {
      live.vad.reset();
      live.preRoll = [];
      return;
    }
    const event = live.vad.push(rms(samples), ms, playing ? ECHO_BOOST : 1);
    const bytes = toPcm16(samples, rate, live.info.sampleRate);

    if (event?.type === 'start') {
      // Speaking over the answer, or over one on its way, replaces it.
      if (live.audio || live.runId || sendingRef.current) {
        const wasPlaying = live.audio !== null;
        const detectedAt = Date.now();
        interrupt();
        // From the first sound of the voice to the silence: the detection takes the first 150 ms of it.
        if (wasPlaying) {
          void live.connection?.invoke('ReportTiming', live.turnId, 'voice.barge_in', Date.now() - detectedAt + 150).catch(() => undefined);
        }
      }
      setNotice(null);
      setPartial('');
      setPhase('hearing');
      live.preRoll.forEach((frame) => append(live, frame.bytes, frame.ms));
      live.preRoll = [];
    }

    if (live.vad.speaking || event?.type === 'end') {
      append(live, bytes, ms);
    } else {
      live.preRoll.push({ bytes, ms });
      let kept = live.preRoll.reduce((sum, frame) => sum + frame.ms, 0);
      while (kept > PRE_ROLL_MS && live.preRoll.length > 1) kept -= live.preRoll.shift()!.ms;
    }

    if (event?.type === 'end') {
      endUtterance(live, event.silenceMs);
    } else if (live.vad.speaking && live.utteranceMs >= (live.info.maxUtteranceSeconds - 0.5) * 1000) {
      // Ended here, because the server refuses a longer one whole.
      live.vad.reset();
      endUtterance(live, 0);
      setNotice(t('You reached the longest single sentence; what you said until now was sent.'));
    }
  }, [append, endUtterance, interrupt]);

  const listen = useCallback((live: Live, connection: HubConnection) => {
    const current = () => liveRef.current === live;
    connection.on('OnPartial', (event: { text: string }) => { if (current()) setPartial(event.text); });
    connection.on('OnFinal', (event: Final) => {
      if (!current()) return;
      live.outstanding = Math.max(0, live.outstanding - 1);
      live.sttEngine = event.engine ?? '';
      if (typeof event.origin === 'number') live.origin = event.origin;
      setPartial('');
      if (event.text.trim()) live.said.push(event.text.trim());
      else if (!live.said.length) setNotice(t('No speech was heard. Say it again, closer to the microphone.'));
      rest(live);
      void flush(live);
    });
    connection.on('OnSegment', (segment: Segment) => {
      if (!current() || segment.runId !== live.runId) return;
      live.ttsEngine = segment.engine ?? '';
      live.queue.push(segment);
      playNext(live);
    });
    connection.on('OnReplyFinished', (event: { runId: string; restNotRead?: boolean }) => {
      if (!current() || event.runId !== live.runId) return;
      live.runId = null;
      if (event.restNotRead) setNotice(t('Part of this answer was not read because it passed the limit. The full text is above.'));
      rest(live);
    });
    connection.on('OnState', (event: { state: string }) => {
      if (current() && event.state === 'thinking' && !live.audio && !live.vad?.speaking) setPhase('thinking');
    });
    connection.on('OnApprovalRequired', () => {
      if (current()) setNotice(t('I need your approval on the screen. Voice never approves an action.'));
    });
    connection.on('OnTiming', (event: { stage: string; milliseconds: number }) => {
      const speech = event.stage === 'voice.tts_first_audio' || event.stage === 'voice.playback_start' || event.stage === 'voice.barge_in';
      recordTiming({ stage: event.stage, engine: (speech ? live.ttsEngine : live.sttEngine) || '-', ms: event.milliseconds });
    });
    connection.on('OnError', (event: { code: string; turnId?: string; limit?: number }) => {
      if (!current()) return;
      // A refused utterance has no transcript to wait for.
      if (event.turnId && event.turnId === live.turnId && !live.runId) live.outstanding = Math.max(0, live.outstanding - 1);
      setNotice(event.code === 'voice_run_failed' ? t('The assistant could not finish the answer.') : describeRefusal(event));
      rest(live);
      void flush(live);
    });
    connection.on('OnSessionEnded', (event: { reason: string }) => {
      if (!current()) return;
      stop(event.reason === 'idle'
        ? t('The conversation ended after a while without speech. The microphone is off.')
        : event.reason === 'max_duration'
          ? t('The conversation reached its longest duration. The microphone is off.')
          : t('The conversation ended. The microphone is off.'));
    });
    connection.onclose(() => {
      if (current()) stop(t('The connection was lost. The microphone is off.'));
    });
  }, [rest, flush, playNext, stop]);

  const start = useCallback(async () => {
    if (liveRef.current || !accessToken) return;
    if (window.isSecureContext === false) {
      setNotice(t('The microphone only works on a secure page (HTTPS). Ask an administrator to open the console over HTTPS.'));
      return;
    }
    if (!navigator.mediaDevices?.getUserMedia || typeof AudioContext === 'undefined') {
      setNotice(t('This browser cannot record audio.'));
      return;
    }
    const live = freshLive();
    liveRef.current = live;
    sendingRef.current = false;
    setNotice(null);
    setPartial('');
    setPhase('starting');
    try {
      const signalR = await loadSignalR();
      if (liveRef.current !== live) return;
      const connection = new signalR.HubConnectionBuilder()
        .withUrl(`${baseUrl}/hubs/lari/voice`, {
          accessTokenFactory: () => fetchHubTicket(baseUrl, accessToken),
          withCredentials: false,
          skipNegotiation: true,
          transport: signalR.HttpTransportType.WebSockets,
        })
        .configureLogging(signalR.LogLevel.Warning)
        .build();
      live.connection = connection;
      listen(live, connection);
      await connection.start();
      const info = await connection.invoke<Info>('StartSession', { sessionId, partialResults: true });
      if (liveRef.current !== live) {
        void connection.stop().catch(() => undefined);
        return;
      }
      live.info = info;
      live.vad = createVad({ silenceMs: info.endOfSpeechSilenceMilliseconds });
      const microphone = await openMicrophone((samples) => onFrame(live, samples));
      // Left while the browser was still asking: the microphone must not stay on.
      if (liveRef.current !== live) {
        microphone.close();
        void connection.stop().catch(() => undefined);
        return;
      }
      live.microphone = microphone;
      setPhase('listening');
    } catch (error) {
      if (liveRef.current === live) stop(explain(error));
    }
  }, [accessToken, baseUrl, sessionId, listen, onFrame, stop]);

  const active = phase !== 'off';
  useEffect(() => {
    if (!active) return undefined;
    const onKeyDown = (event: KeyboardEvent) => { if (event.key === 'Escape' && !event.defaultPrevented) stop(); };
    const onHidden = () => {
      if (document.visibilityState === 'hidden') stop(t('The conversation ended because you left the screen. The microphone is off.'));
    };
    document.addEventListener('keydown', onKeyDown);
    document.addEventListener('visibilitychange', onHidden);
    return () => {
      document.removeEventListener('keydown', onKeyDown);
      document.removeEventListener('visibilitychange', onHidden);
    };
  }, [active, stop]);

  useEffect(() => release, [release]);

  return useMemo(
    () => ({ phase, active, partial, notice, start, stop, interrupt, interruptBySpeaking, setInterruptBySpeaking }),
    [phase, active, partial, notice, start, stop, interrupt, interruptBySpeaking, setInterruptBySpeaking],
  );
}
