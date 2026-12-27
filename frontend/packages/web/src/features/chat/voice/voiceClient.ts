import { t } from '../../../i18n';

export type ApiFetch = (path: string, init?: RequestInit) => Promise<Response>;

export interface VoicePreferences {
  language: string | null;
  voiceId: string;
  speed: number;
  readRepliesAloud: boolean;
  sendWithoutReview: boolean;
  replyWithAudioOnChannels: boolean;
}

export const DEFAULT_VOICE_PREFERENCES: VoicePreferences = {
  language: 'pt-BR',
  voiceId: 'pf_dora',
  speed: 1,
  readRepliesAloud: false,
  sendWithoutReview: false,
  replyWithAudioOnChannels: false,
};

export interface VoiceLimits {
  maxMessageSeconds: number;
  maxMessageBytes: number;
}

export const DEFAULT_VOICE_LIMITS: VoiceLimits = { maxMessageSeconds: 120, maxMessageBytes: 10 * 1024 * 1024 };

export interface VoiceSetup {
  consentVersion: string;
  consentAccepted: boolean;
  preferences: VoicePreferences;
  limits: VoiceLimits;
}

/** The audio behind a message: kept on the server (`audioMediaId`) and, in this session, in the browser (`localUrl`). */
export interface VoiceNote {
  audioMediaId?: string;
  localUrl?: string;
  /** How the server says the text arrived: 1 recorded here, 2 a channel voice note. Absent on a new recording. */
  origin?: number;
}

export interface VoiceTranscript {
  text: string;
  audioMediaId?: string;
}

/** A voice request the server refused, already worded for the person. */
export class VoiceError extends Error {
  constructor(message: string, readonly code?: string) {
    super(message);
    this.name = 'VoiceError';
  }
}

export const clock = (seconds: number) => `${Math.floor(seconds / 60)}:${String(Math.floor(seconds % 60)).padStart(2, '0')}`;

const megabytes = (bytes: number) => Math.round((bytes / (1024 * 1024)) * 10) / 10;

interface Problem {
  code?: string;
  limit?: number;
  actual?: number;
}

export function describeRefusal({ code, limit }: Problem, status?: number): string {
  switch (code) {
    case 'voice_audio_too_large':
      return t('The audio is larger than the limit of {limit} MB. Record a shorter message.', { limit: megabytes(limit ?? DEFAULT_VOICE_LIMITS.maxMessageBytes) });
    case 'voice_audio_too_long':
      return t('The audio is longer than the limit of {limit}. Record a shorter message.', { limit: clock(limit ?? DEFAULT_VOICE_LIMITS.maxMessageSeconds) });
    case 'voice_daily_minutes_exhausted':
    case 'DailyMinutesExhausted':
      return t('You reached the limit of {limit} voice minutes for today. Type the message or try again tomorrow.', { limit: limit ?? 0 });
    case 'voice_unsupported_format':
      return t('This browser records in a format the server does not accept. Type the message.');
    case 'voice_unreadable_audio':
      return t('The audio could not be read. Record it again.');
    case 'voice_engine_unavailable':
    case 'EngineUnavailable':
      return t('Voice is not available right now. Try again in a moment, or type the message.');
    default:
      if (status === 429) return t('Too many requests. Wait a moment and try again.');
      return t('The voice request failed. Try again.');
  }
}

async function problemOf(response: Response): Promise<VoiceError> {
  const problem = await response.json().catch(() => ({})) as Problem;
  return new VoiceError(describeRefusal(problem, response.status), problem.code);
}

async function readJson<T>(apiFetch: ApiFetch, path: string): Promise<T | null> {
  try {
    const response = await apiFetch(path);
    return response?.ok && response.status !== 204 ? await response.json() as T : null;
  } catch {
    return null;
  }
}

/** What this person may do with voice here; null when the server offers none. */
export async function loadVoiceSetup(apiFetch: ApiFetch): Promise<VoiceSetup | null> {
  const consent = await readJson<{ version?: string; accepted?: boolean }>(apiFetch, '/api/lari/voice/consent');
  if (typeof consent?.version !== 'string') return null;
  const [preferences, limits] = await Promise.all([
    readJson<Partial<VoicePreferences>>(apiFetch, '/api/lari/voice/preferences'),
    readJson<Partial<VoiceLimits>>(apiFetch, '/api/lari/voice/limits'),
  ]);
  return {
    consentVersion: consent.version,
    consentAccepted: consent.accepted === true,
    preferences: { ...DEFAULT_VOICE_PREFERENCES, ...preferences },
    limits: { ...DEFAULT_VOICE_LIMITS, ...limits },
  };
}

export async function acceptVoiceConsent(apiFetch: ApiFetch, version: string): Promise<void> {
  const response = await apiFetch('/api/lari/voice/consent', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ version }),
  });
  if (!response.ok) throw await problemOf(response);
}

export async function transcribe(apiFetch: ApiFetch, audio: Blob, sessionId: string | null): Promise<VoiceTranscript> {
  const form = new FormData();
  const extension = audio.type.includes('mp4') ? 'm4a' : audio.type.includes('ogg') ? 'ogg' : 'webm';
  form.append('file', audio, `voice.${extension}`);
  if (sessionId) form.append('sessionId', sessionId);
  const response = await apiFetch('/api/lari/voice/transcriptions', { method: 'POST', body: form });
  if (!response.ok) throw await problemOf(response);
  const body = await response.json() as { text?: string; audioMediaId?: string | null };
  return { text: (body.text ?? '').trim(), audioMediaId: body.audioMediaId ?? undefined };
}

export interface SpokenSegment {
  audio: string;
  contentType: string;
  restNotRead?: boolean;
}

/** Asks for the reply as audio and hands over each sentence as it arrives. Returns false when there was nothing to say. */
export async function speak(
  apiFetch: ApiFetch,
  text: string,
  signal: AbortSignal,
  onSegment: (segment: SpokenSegment) => void,
): Promise<boolean> {
  const response = await apiFetch('/api/lari/voice/speech', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ text }),
    signal,
  });
  if (response.status === 204) return false;
  if (!response.ok) throw await problemOf(response);
  let any = false;
  const read = (line: string) => {
    if (!line.trim()) return;
    const value = JSON.parse(line) as SpokenSegment & Problem;
    if (typeof value.audio !== 'string') throw new VoiceError(describeRefusal(value), value.code);
    any = true;
    onSegment(value);
  };
  const reader = response.body?.getReader();
  if (!reader) {
    (await response.text()).split('\n').forEach(read);
    return any;
  }
  const decoder = new TextDecoder();
  let pending = '';
  for (;;) {
    const { done, value } = await reader.read();
    pending += done ? decoder.decode() : decoder.decode(value, { stream: true });
    const lines = pending.split('\n');
    pending = done ? '' : lines.pop() ?? '';
    lines.forEach(read);
    if (done) return any;
  }
}
