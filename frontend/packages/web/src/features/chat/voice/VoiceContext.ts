import { createContext } from 'react';
import type { ApiFetch } from './voiceClient';
import type { useSpeechPlayer } from './useSpeechPlayer';

/** Present in a chat whose server offers voice; a message drawn without it has no voice controls. */
export const VoiceContext = createContext<{ apiFetch: ApiFetch; speech: ReturnType<typeof useSpeechPlayer> } | null>(null);
