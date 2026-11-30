import React, { useCallback, useState } from 'react';
import { LariErrorState } from '../../design-system/components';

/**
 * Tracks a failed first load of an admin panel. A panel passes `fail` to the
 * `.catch` of its load, re-runs the load when `attempt` changes, and renders
 * `AdminLoadFailure` instead of its (empty) content while `failure` is set.
 */
export function useLoadFailure() {
  const [failure, setFailure] = useState<{ error: unknown } | null>(null);
  const [attempt, setAttempt] = useState(0);
  const fail = useCallback((error: unknown) => setFailure({ error }), []);
  const retry = useCallback(() => {
    setFailure(null);
    setAttempt((value) => value + 1);
  }, []);
  return { failure, fail, retry, attempt };
}

/** Error state for a panel whose data could not be loaded, with the cause and a next step. */
export function AdminLoadFailure({
  error,
  subject,
  onRetry,
}: {
  error: unknown;
  subject: string;
  onRetry: () => void;
}) {
  return <LariErrorState error={error} subject={subject} retry={onRetry} variant="panel" />;
}
