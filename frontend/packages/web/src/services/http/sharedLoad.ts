/**
 * Keeps the answer of a read that several screens ask for, for a short while, and lets callers that ask at the same time wait
 * for one request. The entries belong to an owner (the `apiFetch` of the signed-in session): another sign-in or tenant has
 * another owner, so it never sees them. A failure is not kept.
 */
const DEFAULT_TTL_MS = 60_000;

interface SharedEntry {
  readAt: number;
  value: Promise<unknown>;
}

const owners = new WeakMap<object, Map<string, SharedEntry>>();

function entriesOf(owner: object): Map<string, SharedEntry> {
  let entries = owners.get(owner);
  if (!entries) {
    entries = new Map();
    owners.set(owner, entries);
  }
  return entries;
}

export function sharedLoad<T>(owner: object, key: string, load: () => Promise<T>, ttlMs: number = DEFAULT_TTL_MS): Promise<T> {
  const entries = entriesOf(owner);
  const known = entries.get(key);
  if (known && Date.now() - known.readAt < ttlMs) return known.value as Promise<T>;
  const entry: SharedEntry = { readAt: Date.now(), value: load() };
  entries.set(key, entry);
  entry.value.catch(() => {
    if (entries.get(key) === entry) entries.delete(key);
  });
  return entry.value as Promise<T>;
}

/** Replaces what is kept, when the screen already holds a newer answer (after a change it made). */
export function storeShared<T>(owner: object, key: string, value: T): void {
  entriesOf(owner).set(key, { readAt: Date.now(), value: Promise.resolve(value) });
}

/** The module list: the navigation and the admin console both read it. */
export const ADMIN_MODULES_KEY = 'admin/modules';
