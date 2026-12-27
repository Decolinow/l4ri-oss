import { useSyncExternalStore } from 'react';
import { REGIONAL_LOCALES, type UserPreferences } from './userPreferences';

/**
 * Server side of the user preferences: the document the API stores per
 * user and tenant (`GET` and `PUT /api/auth/me/preferences`), the conversion from and to the local preferences, and the
 * synchronisation status the Preferences screen shows. Only display choices travel; never a secret.
 */

export const SERVER_PREFERENCES_PATH = '/api/auth/me/preferences';

/** The theme has its own provider; the server document carries it next to the other preferences. */
export type ThemePreference = 'system' | 'light' | 'dark';

export interface ServerPreferenceValues extends Partial<UserPreferences> {
  theme?: ThemePreference;
}

const oneOf = <T extends string>(value: unknown, allowed: readonly T[]): T | undefined =>
  typeof value === 'string' && (allowed as readonly string[]).includes(value) ? (value as T) : undefined;

/** The flat document the API accepts: every key of the whitelist, with the current value. */
export function toServerDocument(preferences: UserPreferences, theme: ThemePreference): Record<string, string> {
  return {
    theme,
    language: preferences.language,
    density: preferences.density,
    chatDisplayMode: preferences.chatDisplayMode,
    messageTextSize: preferences.messageTextSize,
    motion: preferences.motion,
    sendMode: preferences.sendMode,
    locale: preferences.locale,
    timeZone: preferences.timeZone,
    consoleNoticeApprovals: preferences.consoleNoticeApprovals,
    consoleNoticeFailures: preferences.consoleNoticeFailures,
    consoleNoticeVideoReady: preferences.consoleNoticeVideoReady,
  };
}

/**
 * Reads a document received from the server: a key that is missing, unknown or holds an invalid value is ignored (so the local
 * value stays), never trusted.
 */
export function fromServerDocument(input: unknown): ServerPreferenceValues {
  const source = input && typeof input === 'object' ? (input as Record<string, unknown>) : {};
  const values: ServerPreferenceValues = {
    theme: oneOf(source.theme, ['system', 'light', 'dark']),
    language: oneOf(source.language, ['pt-BR', 'en-US']),
    density: oneOf(source.density, ['compact', 'default', 'comfortable']),
    chatDisplayMode: oneOf(source.chatDisplayMode, ['default', 'debug']),
    messageTextSize: oneOf(source.messageTextSize, ['small', 'default', 'large']),
    motion: oneOf(source.motion, ['system', 'on', 'off']),
    sendMode: oneOf(source.sendMode, ['enter', 'modifier']),
    locale: oneOf(source.locale, ['tenant', ...REGIONAL_LOCALES.map((entry) => entry.value)]),
    timeZone: oneOf(source.timeZone, ['tenant', 'browser']),
    consoleNoticeApprovals: oneOf(source.consoleNoticeApprovals, ['on', 'off']),
    consoleNoticeFailures: oneOf(source.consoleNoticeFailures, ['on', 'off']),
    consoleNoticeVideoReady: oneOf(source.consoleNoticeVideoReady, ['on', 'off']),
  };
  return Object.fromEntries(Object.entries(values).filter(([, value]) => value !== undefined)) as ServerPreferenceValues;
}

/** A stable text of a document, to tell whether it changed since the last save. */
export const documentSignature = (document: Record<string, string>): string =>
  JSON.stringify(Object.keys(document).sort().map((key) => [key, document[key]]));

/** A host without the route answers 404, 405 or 501 (the route exists but no store is registered): preferences stay in the browser. */
export const isRouteUnavailable = (status: number): boolean => status === 404 || status === 405 || status === 501;

/**
 * - `local`: nobody is signed in (or the sync has not started); the choices live in this browser.
 * - `syncing`: the server document is being read or written.
 * - `synced`: the choices follow the account.
 * - `unavailable`: the host has no preferences route; the choices stay in this browser only.
 * - `error`: the server could not be reached or refused the document; the choices stay in this browser for now.
 */
export type PreferencesSyncStatus = 'local' | 'syncing' | 'synced' | 'unavailable' | 'error';

let status: PreferencesSyncStatus = 'local';
const listeners = new Set<() => void>();

export function getPreferencesSyncStatus(): PreferencesSyncStatus {
  return status;
}

export function setPreferencesSyncStatus(next: PreferencesSyncStatus) {
  if (status === next) return;
  status = next;
  listeners.forEach((listener) => listener());
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function usePreferencesSyncStatus(): PreferencesSyncStatus {
  return useSyncExternalStore(subscribe, getPreferencesSyncStatus, () => 'local' as PreferencesSyncStatus);
}
