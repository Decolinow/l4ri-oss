import { useCallback, useRef } from 'react';

/**
 * A function with the same identity for the life of the component that always runs the latest `callback`. For handlers
 * passed to memoized children; not for a function called while rendering.
 */
export function useStableCallback<A extends unknown[], R>(callback: (...args: A) => R): (...args: A) => R {
  const latest = useRef(callback);
  latest.current = callback;
  return useCallback((...args: A) => latest.current(...args), []);
}
