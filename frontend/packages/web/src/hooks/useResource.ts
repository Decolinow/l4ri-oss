import { useCallback, useEffect, useRef, useState } from 'react';

export interface UseResourceOptions {
  /** Read again when one of these changes (a filter, the API client). The list must keep its length. */
  deps?: readonly unknown[];
  /**
   * Who may share the read, usually the authenticated fetch of the session: components that ask for the same key in the same
   * scope send one request. Without a scope nothing is shared or kept.
   */
  scope?: object;
  /** How long a finished read is reused by others of the same scope, in milliseconds. */
  ttlMs?: number;
}

export interface Resource<T> {
  /** The last answer. It stays while a newer read runs, and after one that failed. */
  data: T | null;
  /** What the last finished read threw, or null. */
  error: unknown;
  loading: boolean;
  /**
   * Reads again, skipping what is kept. It never rejects. A silent read (a background refresh) does not show as loading and
   * leaves the screen as it is when it fails.
   */
  reload: (options?: { silent?: boolean }) => Promise<void>;
  /** Puts in the data a change the screen already knows about (the answer of a write). */
  update: (next: (current: T | null) => T | null) => void;
}

interface Shared {
  controller: AbortController;
  promise: Promise<unknown>;
  users: number;
  settledAt: number | null;
}

const shared = new WeakMap<object, Map<string, Shared>>();

interface Read<T> { promise: Promise<T>; release: () => void }

function acquire<T>(
  key: string,
  load: (signal: AbortSignal) => Promise<T>,
  { scope, ttlMs = 0, fresh }: { scope?: object; ttlMs?: number; fresh: boolean },
): Read<T> {
  let reads = scope ? shared.get(scope) : undefined;
  if (scope && !reads) shared.set(scope, reads = new Map());
  let entry = fresh ? undefined : reads?.get(key);
  if (entry && entry.settledAt !== null && Date.now() - entry.settledAt >= ttlMs) entry = undefined;
  if (!entry) {
    const controller = new AbortController();
    const created: Shared = { controller, promise: load(controller.signal), users: 0, settledAt: null };
    reads?.set(key, created);
    const forget = () => { if (reads?.get(key) === created) reads.delete(key); };
    created.promise.then(
      () => { created.settledAt = Date.now(); if (ttlMs <= 0) forget(); },
      () => { created.settledAt = Date.now(); forget(); },
    );
    entry = created;
  }
  const used = entry;
  used.users += 1;
  return {
    promise: used.promise as Promise<T>,
    // The request is cancelled only when nobody waits for it any more.
    release: () => {
      used.users -= 1;
      if (used.users > 0 || used.settledAt !== null) return;
      used.controller.abort();
      if (reads?.get(key) === used) reads.delete(key);
    },
  };
}

interface State<T> { data: T | null; error: unknown; loading: boolean }

/**
 * One read of a screen: the answer, the failure and whether it is running. A newer read cancels the older one through the
 * `AbortSignal`, and a late answer is dropped, so an old answer never takes the place of a new one. A null key reads nothing.
 */
export function useResource<T>(
  key: string | null,
  loader: (signal: AbortSignal) => Promise<T>,
  { deps = [], scope, ttlMs }: UseResourceOptions = {},
): Resource<T> {
  const [state, setState] = useState<State<T>>({ data: null, error: null, loading: key !== null });
  const version = useRef(0);
  const release = useRef<(() => void) | null>(null);
  const latest = useRef({ loader, scope, ttlMs });
  latest.current = { loader, scope, ttlMs };

  const run = useCallback(async (fresh: boolean, silent: boolean) => {
    if (key === null) return;
    const mine = ++version.current;
    const previous = release.current;
    let read: Read<T>;
    try {
      read = acquire<T>(key, latest.current.loader, { scope: latest.current.scope, ttlMs: latest.current.ttlMs, fresh });
    } catch (failure) {
      read = { promise: Promise.reject(failure), release: () => undefined };
    }
    release.current = read.release;
    previous?.();
    if (!silent) setState((current) => ({ ...current, loading: true }));
    try {
      const data = await read.promise;
      if (mine === version.current) setState({ data, error: null, loading: false });
    } catch (error) {
      if (mine !== version.current) return;
      setState((current) => (silent ? { ...current, loading: false } : { data: current.data, error: error ?? new Error(), loading: false }));
    }
  }, [key]);

  useEffect(() => {
    void run(false, false);
    return () => {
      version.current += 1;
      release.current?.();
      release.current = null;
    };
  }, [run, scope, ...deps]); // eslint-disable-line react-hooks/exhaustive-deps

  const reload = useCallback((options?: { silent?: boolean }) => run(true, options?.silent === true), [run]);
  const update = useCallback((next: (current: T | null) => T | null) => setState((current) => ({ ...current, data: next(current.data) })), []);

  return { ...state, reload, update };
}
