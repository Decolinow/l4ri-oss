import { useEffect, useRef } from 'react';

export interface UsePollingOptions {
  /** Also run when the polling starts, not only after the first interval. */
  immediate?: boolean;
  /** Start over when this changes (what is being followed, the API client). */
  restartOn?: unknown;
}

/**
 * Runs `poll` every `ms` while the tab is visible: a hidden tab asks nothing, and coming back runs it at once. A null `ms`
 * stops it. The signal is aborted when the polling stops or starts over, so a late answer can be ignored.
 */
export function usePolling(poll: (signal: AbortSignal) => unknown, ms: number | null, { immediate = false, restartOn }: UsePollingOptions = {}): void {
  const latest = useRef(poll);
  latest.current = poll;

  useEffect(() => {
    if (ms === null) return undefined;
    const controller = new AbortController();
    let timer: number | undefined;
    const run = () => { void latest.current(controller.signal); };
    const hidden = () => document.visibilityState === 'hidden';
    const stop = () => {
      window.clearInterval(timer);
      timer = undefined;
    };
    const start = () => { timer = window.setInterval(run, ms); };
    const visibilityChanged = () => {
      if (hidden()) stop();
      else if (timer === undefined) {
        run();
        start();
      }
    };
    if (!hidden()) {
      if (immediate) run();
      start();
    }
    document.addEventListener('visibilitychange', visibilityChanged);
    return () => {
      controller.abort();
      stop();
      document.removeEventListener('visibilitychange', visibilityChanged);
    };
  }, [ms, immediate, restartOn]);
}
