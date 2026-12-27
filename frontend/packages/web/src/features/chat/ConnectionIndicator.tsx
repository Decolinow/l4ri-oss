import React, { useEffect, useState } from 'react';
import { t, msg } from '../../i18n';

export type ChatConnectionStatus = 'connected' | 'connecting' | 'reconnecting' | 'disconnected';

/** A connection opened sooner than this says nothing in words: every visit would otherwise begin with a warning. */
const CONNECTING_GRACE_MS = 3000;

const COPY: Record<ChatConnectionStatus, { label: string; description: string }> = {
  connected: { label: msg('Connected'), description: msg('Connected: replies stream live.') },
  connecting: { label: msg('Connecting…'), description: msg('Connecting to the live stream.') },
  reconnecting: { label: msg('Reconnecting…'), description: msg('The live stream dropped; reconnecting.') },
  disconnected: { label: msg('Offline'), description: msg('Not connected: replies will not stream until you reconnect.') },
};

/**
 * The connection to the live stream, small and quiet: a dot next to the conversation title. Connected shows only the dot
 * (the text stays for screen readers and in the tooltip); every other state also says it in words, and the dot differs
 * in shape as well as colour (filled, ring, slashed), so the state is never colour only. The wrapper is a polite
 * status region, so a change is announced without taking focus. A dropped connection offers Reconnect.
 */
export function ConnectionIndicator({
  status,
  onReconnect,
}: {
  status: ChatConnectionStatus;
  onReconnect?: () => void;
}) {
  const { label, description } = COPY[status];
  const [slow, setSlow] = useState(false);
  useEffect(() => {
    setSlow(false);
    if (status !== 'connecting') return undefined;
    const timer = window.setTimeout(() => setSlow(true), CONNECTING_GRACE_MS);
    return () => window.clearTimeout(timer);
  }, [status]);
  const quiet = status === 'connected' || (status === 'connecting' && !slow);
  return (
    <span
      className={`connection-indicator connection-indicator--${status}`}
      role="status"
      aria-live="polite"
      title={t(description)}
    >
      <span className="connection-indicator__dot" aria-hidden="true" />
      <span className={quiet ? 'sr-only' : 'connection-indicator__label'}>{t(label)}</span>
      {status === 'disconnected' && onReconnect && (
        <button type="button" className="connection-indicator__retry" onClick={onReconnect}>
          {t('Reconnect')}
        </button>
      )}
    </span>
  );
}
