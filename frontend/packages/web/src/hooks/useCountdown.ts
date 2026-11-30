import { useEffect, useState } from 'react';

/**
 * Seconds remaining until `until`, ticking every second and clamped to 0.
 * `null` when `until` is `null` or already in the past. Used to show a
 * "retry in Ns" countdown that re-enables itself without the caller
 * needing its own interval.
 */
export function useCountdown(until: Date | null): number | null {
  const [remainingSeconds, setRemainingSeconds] = useState<number | null>(
    computeRemainingSeconds(until)
  );

  useEffect(() => {
    setRemainingSeconds(computeRemainingSeconds(until));
    if (!until) {
      return undefined;
    }

    const interval = window.setInterval(() => {
      setRemainingSeconds(computeRemainingSeconds(until));
    }, 1000);
    return () => window.clearInterval(interval);
  }, [until]);

  return remainingSeconds;
}

function computeRemainingSeconds(until: Date | null): number | null {
  if (!until) {
    return null;
  }
  const seconds = Math.ceil((until.getTime() - Date.now()) / 1000);
  return seconds > 0 ? seconds : null;
}
