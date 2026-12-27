import { msg } from '../../i18n';
export type PaletteEntryKind = 'page' | 'agent' | 'user' | 'run';

export interface PaletteEntry {
  id: string;
  kind: PaletteEntryKind;
  label: string;
  /** The muted second line: where the page lives, the user's email, the run's state. */
  hint?: string;
  path: string;
}

export const PALETTE_KIND_LABEL: Record<PaletteEntryKind, string> = {
  page: msg('Pages'),
  agent: msg('Agents'),
  user: msg('Users'),
  run: msg('Recent runs'),
};

const KIND_ORDER: PaletteEntryKind[] = ['page', 'agent', 'user', 'run'];

/**
 * The entries the text matches, best first: a label that starts with the text, then one that contains it, then one whose hint does.
 * An empty text keeps every entry in its kind order (pages, agents, users, runs), at most `limit` of each kind.
 */
export function rankPaletteEntries(entries: readonly PaletteEntry[], query: string, limit = 8): PaletteEntry[] {
  const needle = query.trim().toLowerCase();
  const scored = entries.map((entry, index) => {
    const label = entry.label.toLowerCase();
    const hint = (entry.hint ?? '').toLowerCase();
    let score = 0;
    if (!needle) score = 1;
    else if (label.startsWith(needle)) score = 4;
    else if (label.includes(needle)) score = 3;
    else if (hint.includes(needle)) score = 2;
    return { entry, index, score };
  }).filter((item) => item.score > 0);
  scored.sort((a, b) => KIND_ORDER.indexOf(a.entry.kind) - KIND_ORDER.indexOf(b.entry.kind) || b.score - a.score || a.index - b.index);
  const taken = new Map<PaletteEntryKind, number>();
  return scored.filter(({ entry }) => {
    const count = taken.get(entry.kind) ?? 0;
    taken.set(entry.kind, count + 1);
    return count < limit;
  }).map((item) => item.entry);
}

/** True for the shortcut that opens the palette: Ctrl+K, or Cmd+K on a Mac. */
export function isPaletteShortcut(event: Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'metaKey' | 'altKey' | 'shiftKey'>): boolean {
  return (event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'k';
}
