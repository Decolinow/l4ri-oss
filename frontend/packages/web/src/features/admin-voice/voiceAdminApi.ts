export const VOICE_SETTINGS_PATH = '/api/lari/voice/settings';

/** The module of the engine that runs on the installation's own CPU. */
export const LOCAL_VOICE_MODULE = 'local-speech';

export type VoiceLimitKey =
  | 'maxMessageSeconds'
  | 'maxMessageBytes'
  | 'maxUtteranceSeconds'
  | 'endOfSpeechSilenceMilliseconds'
  | 'dailyMinutesPerUser'
  | 'maxSpokenCharacters'
  | 'audioRetentionDays'
  | 'conversationSessionMinutes'
  | 'conversationIdleSeconds'
  | 'maxChannelNoteSeconds';

export type VoiceLimits = Record<VoiceLimitKey, number> & { storeConversationAudio: boolean };

export interface VoiceEngines {
  transcriptionModule: string;
  speechModule: string;
}

export interface VoiceLimitRange {
  min: number;
  max: number;
  default: number;
}

export interface VoiceSettings {
  /** Voice used by everyone today (Brasília time); absent when the server does not count it. */
  usageToday?: { seconds: number; people: number; byPerson?: { userId: string; seconds: number }[] } | null;
  limits: VoiceLimits;
  engines: VoiceEngines;
  ranges: Record<VoiceLimitKey, VoiceLimitRange>;
}

/** The paid modules that can do each part of the voice work, with the company that receives the data. */
export const TRANSCRIPTION_MODULES: readonly { module: string; company: string }[] = [
  { module: 'openai-transcription', company: 'OpenAI' },
];

export const SPEECH_MODULES: readonly { module: string; company: string }[] = [
  { module: 'openai-speech', company: 'OpenAI' },
  { module: 'elevenlabs-media', company: 'ElevenLabs' },
];

/** Who receives the data sent to a module; a module this screen does not know is named as it is. */
export const engineCompany = (module: string): string =>
  [...TRANSCRIPTION_MODULES, ...SPEECH_MODULES].find((entry) => entry.module === module)?.company ?? module;
