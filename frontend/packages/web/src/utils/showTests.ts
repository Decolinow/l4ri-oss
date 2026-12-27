import { useSyncExternalStore } from 'react';

/**
 * One choice for every list: samples and tests stay hidden until the person asks for them, and once asked they show on all of
 * them, so two screens never disagree about how many things wait. Lives in memory only.
 */
let shown = false;
const listeners = new Set<() => void>();

export const testsVisibility = {
  get: (): boolean => shown,
  set(next: boolean): void {
    if (shown === next) return;
    shown = next;
    listeners.forEach((listener) => listener());
  },
  subscribe(listener: () => void): () => void {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
};

export function useShowTests(): [boolean, (next: boolean) => void] {
  return [useSyncExternalStore(testsVisibility.subscribe, testsVisibility.get, testsVisibility.get), testsVisibility.set];
}
