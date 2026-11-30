import React from 'react';

export type ChatConnectionStatus = 'connected' | 'connecting' | 'reconnecting' | 'disconnected';

const COPY: Record<ChatConnectionStatus, { label: string; description: string }> = {
  connected: { label: 'Connected', description: 'Connected: replies stream live.' },
  connecting: { label: 'Connecting…', description: 'Connecting to the live stream.' },
  reconnecting: { label: 'Reconnecting…', description: 'The live stream dropped; reconnecting.' },
  disconnected: { label: 'Offline', description: 'Not connected: replies will not stream until you reconnect.' },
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
  const quiet = status === 'connected';
  return (
    <span
      className={`connection-indicator connection-indicator--${status}`}
      role="status"
      aria-live="polite"
      title={description}
    >
      <span className="connection-indicator__dot" aria-hidden="true" />
      <span className={quiet ? 'sr-only' : 'connection-indicator__label'}>{label}</span>
      {status === 'disconnected' && onReconnect && (
        <button type="button" className="connection-indicator__retry" onClick={onReconnect}>
          Reconnect
        </button>
      )}
    </span>
  );
}
