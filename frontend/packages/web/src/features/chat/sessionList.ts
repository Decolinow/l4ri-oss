import type { ChatSession } from '../../types';
import { msg, getLanguage } from '../../i18n';

export interface SessionGroup {
  /** "Today", "Yesterday", "Earlier this week" or the month of older conversations. */
  label: string;
  sessions: ChatSession[];
}

const startOfDay = (date: Date): number => new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
const DAY_MS = 24 * 60 * 60 * 1000;

/** The conversations the search text matches: its title or its agent, ignoring case and surrounding blanks. */
export function filterSessions(sessions: ChatSession[], query: string): ChatSession[] {
  const needle = query.trim().toLowerCase();
  if (!needle) return sessions;
  return sessions.filter((session) => `${session.title ?? ''} ${session.agentName ?? ''}`.toLowerCase().includes(needle));
}

/**
 * Puts the pinned conversations in a "Pinned" group and the others under the day they were started, keeping the order of the list
 * inside a group. A conversation with no readable date goes to "Earlier".
 */
export function groupSessionsByDay(sessions: ChatSession[], now: Date = new Date()): SessionGroup[] {
  const today = startOfDay(now);
  const groups: SessionGroup[] = [];
  const add = (label: string, session: ChatSession) => {
    const last = groups[groups.length - 1];
    if (last && last.label === label) last.sessions.push(session);
    else groups.push({ label, sessions: [session] });
  };
  for (const session of sessions) {
    if (session.pinnedAt) { add(msg('Pinned'), session); continue; }
    const created = new Date(session.createdAt);
    if (Number.isNaN(created.getTime())) { add(msg('Earlier'), session); continue; }
    const age = Math.round((today - startOfDay(created)) / DAY_MS);
    if (age <= 0) add(msg('Today'), session);
    else if (age === 1) add(msg('Yesterday'), session);
    else if (age < 7) add(msg('Earlier this week'), session);
    else add(created.toLocaleString(getLanguage(), { month: 'long', year: 'numeric' }), session);
  }
  return groups;
}
