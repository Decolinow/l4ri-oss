import { DEFAULT_PREFERENCES, getUserPreferences, useUserPreferences, type UserPreferences } from './userPreferences';

/** What the console itself can point out: approvals waiting, publications that failed and finished videos. */
export type ConsoleNotice = 'approvals' | 'failures' | 'videoReady';

export const CONSOLE_NOTICE_KEYS = { approvals: 'consoleNoticeApprovals', failures: 'consoleNoticeFailures', videoReady: 'consoleNoticeVideoReady' } as const;

const registered = new Set<ConsoleNotice>();

/** A host says which notices its console shows, so Preferences offers only choices that change something. */
export function registerConsoleNotices(...kinds: ConsoleNotice[]) {
  kinds.forEach((kind) => registered.add(kind));
}

export function registeredConsoleNotices(): ConsoleNotice[] {
  return (Object.keys(CONSOLE_NOTICE_KEYS) as ConsoleNotice[]).filter((kind) => registered.has(kind));
}

export const consoleNoticeOn = (preferences: Partial<UserPreferences>, kind: ConsoleNotice): boolean =>
  (preferences[CONSOLE_NOTICE_KEYS[kind]] ?? DEFAULT_PREFERENCES[CONSOLE_NOTICE_KEYS[kind]]) === 'on';

/** For what reads a choice while drawing, such as a menu badge. */
export const isConsoleNoticeOn = (kind: ConsoleNotice): boolean => consoleNoticeOn(getUserPreferences(), kind);

/** The choices in effect; the caller draws again when one changes. */
export function useConsoleNotices(): Record<ConsoleNotice, boolean> {
  const [preferences] = useUserPreferences();
  return { approvals: consoleNoticeOn(preferences, 'approvals'), failures: consoleNoticeOn(preferences, 'failures'), videoReady: consoleNoticeOn(preferences, 'videoReady') };
}
