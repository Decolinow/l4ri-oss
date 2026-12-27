import { useSyncExternalStore } from 'react';

/**
 * Per-browser user preferences.
 *
 * The store is a tiny external store, readable from anywhere without a provider, so the application shell can apply the
 * density and the locale above the authentication context. Nothing sensitive is kept here: never a password, a token or any
 * secret. The theme has its own provider and legacy key (`lari.theme-mode`); the chat display mode keeps its legacy key
 * (`lari.chat.display-mode`) so an existing choice survives.
 */

export type DensityPreference = 'compact' | 'default' | 'comfortable';
export type ChatDisplayMode = 'default' | 'debug';
export type MessageTextSize = 'small' | 'default' | 'large';
export type SendMode = 'enter' | 'modifier';
export type MotionPreference = 'system' | 'on' | 'off';
export type TimeZonePreference = 'tenant' | 'browser';
export type LariLanguage = 'pt-BR' | 'en-US';

/** The interface languages, each named in itself. */
export const LANGUAGES: readonly { value: LariLanguage; label: string }[] = [
  { value: 'pt-BR', label: 'Português (Brasil)' },
  { value: 'en-US', label: 'English' },
];

let defaultLanguage: LariLanguage = 'pt-BR';

/** The language of a user who never picked one; `pt-BR` unless the host (or a test) says otherwise. */
export function setDefaultLanguage(language: LariLanguage) {
  defaultLanguage = language;
  current = null;
}

export interface UserPreferences {
  /** The language of the interface texts. */
  language: LariLanguage;
  density: DensityPreference;
  chatDisplayMode: ChatDisplayMode;
  messageTextSize: MessageTextSize;
  sendMode: SendMode;
  /** `on` reduces motion, `off` keeps it even when the operating system asks to reduce it. */
  motion: MotionPreference;
  /** `tenant` or a BCP 47 locale from {@link REGIONAL_LOCALES}. */
  locale: string;
  timeZone: TimeZonePreference;
  /** Whether the console counts the approvals waiting beside its menu entry. */
  consoleNoticeApprovals: 'on' | 'off';
  /** Whether the console counts the failed publications beside its menu entry. */
  consoleNoticeFailures: 'on' | 'off';
  consoleNoticeVideoReady: 'on' | 'off';
}

export const DEFAULT_PREFERENCES: Readonly<UserPreferences> = {
  get language() {
    return defaultLanguage;
  },
  density: 'default',
  chatDisplayMode: 'default',
  messageTextSize: 'default',
  sendMode: 'enter',
  motion: 'system',
  locale: 'tenant',
  timeZone: 'tenant',
  consoleNoticeApprovals: 'on',
  consoleNoticeFailures: 'on',
  consoleNoticeVideoReady: 'on',
};

export const PREFERENCES_STORAGE_KEY = 'lari.preferences-v1';
export const CHAT_DISPLAY_MODE_STORAGE_KEY = 'lari.chat.display-mode';

export const REGIONAL_LOCALES: readonly { value: string; label: string }[] = [
  { value: 'en-US', label: 'English (United States)' },
  { value: 'en-GB', label: 'English (United Kingdom)' },
  { value: 'pt-BR', label: 'Português (Brasil)' },
  { value: 'pt-PT', label: 'Português (Portugal)' },
  { value: 'es-ES', label: 'Español (España)' },
  { value: 'fr-FR', label: 'Français (France)' },
  { value: 'de-DE', label: 'Deutsch (Deutschland)' },
  { value: 'it-IT', label: 'Italiano (Italia)' },
  { value: 'ja-JP', label: '日本語 (日本)' },
];

const oneOf = <T extends string>(value: unknown, allowed: readonly T[], fallback: T): T =>
  typeof value === 'string' && (allowed as readonly string[]).includes(value) ? (value as T) : fallback;

/** Validates a stored or received document: every invalid or unknown value falls back to its default. */
export function sanitizePreferences(input: unknown): UserPreferences {
  const source = input && typeof input === 'object' ? (input as Record<string, unknown>) : {};
  const defaults = DEFAULT_PREFERENCES;
  return {
    language: oneOf(source.language, ['pt-BR', 'en-US'], defaults.language),
    density: oneOf(source.density, ['compact', 'default', 'comfortable'], defaults.density),
    chatDisplayMode: oneOf(source.chatDisplayMode, ['default', 'debug'], defaults.chatDisplayMode),
    messageTextSize: oneOf(source.messageTextSize, ['small', 'default', 'large'], defaults.messageTextSize),
    sendMode: oneOf(source.sendMode, ['enter', 'modifier'], defaults.sendMode),
    motion: oneOf(source.motion, ['system', 'on', 'off'], defaults.motion),
    locale: oneOf(source.locale, ['tenant', ...REGIONAL_LOCALES.map((entry) => entry.value)], defaults.locale),
    timeZone: oneOf(source.timeZone, ['tenant', 'browser'], defaults.timeZone),
    consoleNoticeApprovals: oneOf(source.consoleNoticeApprovals, ['on', 'off'], defaults.consoleNoticeApprovals),
    consoleNoticeFailures: oneOf(source.consoleNoticeFailures, ['on', 'off'], defaults.consoleNoticeFailures),
    consoleNoticeVideoReady: oneOf(source.consoleNoticeVideoReady, ['on', 'off'], defaults.consoleNoticeVideoReady),
  };
}

function readStorage(): UserPreferences {
  let document: unknown = {};
  let legacyChatMode: string | null = null;
  try {
    const raw = window.localStorage.getItem(PREFERENCES_STORAGE_KEY);
    if (raw) document = JSON.parse(raw);
    legacyChatMode = window.localStorage.getItem(CHAT_DISPLAY_MODE_STORAGE_KEY);
  } catch {
    // Unavailable storage or a damaged document: the defaults apply.
  }
  const preferences = sanitizePreferences(document);
  // The legacy key is the source of truth for the chat display mode, as before.
  if (legacyChatMode === 'debug' || legacyChatMode === 'default') preferences.chatDisplayMode = legacyChatMode;
  return preferences;
}

let current: UserPreferences | null = null;
const listeners = new Set<() => void>();

function snapshot(): UserPreferences {
  if (current === null) current = readStorage();
  return current;
}

/** The language in effect. Outside a browser (server rendering, plain Node) the texts stay English. */
export function getLanguage(): LariLanguage {
  return typeof window === 'undefined' ? 'en-US' : snapshot().language;
}

function persist(next: UserPreferences) {
  try {
    const { chatDisplayMode, ...rest } = next;
    window.localStorage.setItem(PREFERENCES_STORAGE_KEY, JSON.stringify(rest));
    window.localStorage.setItem(CHAT_DISPLAY_MODE_STORAGE_KEY, chatDisplayMode);
  } catch {
    // Without browser storage the choice still applies for this visit.
  }
}

/** Changes one or more preferences, applies them to every subscriber and stores them. */
export function updatePreferences(change: Partial<UserPreferences>) {
  const next = sanitizePreferences({ ...snapshot(), ...change });
  current = next;
  persist(next);
  listeners.forEach((listener) => listener());
}

/** Clears every stored preference except the theme (which has its own control). */
export function resetPreferences() {
  current = { ...DEFAULT_PREFERENCES };
  try {
    window.localStorage.removeItem(PREFERENCES_STORAGE_KEY);
    window.localStorage.removeItem(CHAT_DISPLAY_MODE_STORAGE_KEY);
  } catch {
    // Nothing stored that could be removed.
  }
  listeners.forEach((listener) => listener());
}

/** Test helper: forgets the in-memory copy so the next read goes to storage again. */
export function reloadPreferencesFromStorage() {
  current = null;
  listeners.forEach((listener) => listener());
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  const onStorage = (event: StorageEvent) => {
    // Another tab changed a preference: follow it.
    if (event.key === PREFERENCES_STORAGE_KEY || event.key === CHAT_DISPLAY_MODE_STORAGE_KEY || event.key === null) {
      current = null;
      listener();
    }
  };
  window.addEventListener('storage', onStorage);
  return () => {
    listeners.delete(listener);
    window.removeEventListener('storage', onStorage);
  };
}

/** The current preferences, outside a component. */
export const getUserPreferences = (): UserPreferences => snapshot();

/** The current preferences and the function that changes them. Re-renders when any preference changes. */
export function useUserPreferences(): readonly [UserPreferences, typeof updatePreferences] {
  const preferences = useSyncExternalStore(subscribe, snapshot, () => DEFAULT_PREFERENCES);
  return [preferences, updatePreferences] as const;
}

/** The control density in effect: the host's own density unless the user picked another one. */
export function resolveDensity(
  preference: DensityPreference,
  hostDensity: 'comfortable' | 'compact' | 'spacious',
): 'comfortable' | 'compact' | 'spacious' {
  if (preference === 'compact') return 'compact';
  if (preference === 'comfortable') return 'spacious';
  return hostDensity;
}
