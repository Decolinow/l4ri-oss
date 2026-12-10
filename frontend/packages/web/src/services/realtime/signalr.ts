import type * as SignalR from '@microsoft/signalr';
import type { HubConnectionState } from '@microsoft/signalr';

/** The SignalR client module. */
export type SignalRModule = typeof SignalR;

let loading: Promise<SignalRModule> | null = null;

/**
 * Loads the SignalR client the first time a run is followed live. The library is large and nothing on the sign-in page, the
 * navigation or the administration screens needs it, so it is requested here instead of being part of the entry chunk. The
 * promise is shared; a failed load (a dropped network) is forgotten so that the next attempt tries again.
 */
export function loadSignalR(): Promise<SignalRModule> {
  if (!loading) {
    loading = import('@microsoft/signalr').catch((error: unknown) => {
      loading = null;
      throw error;
    });
  }
  return loading;
}

/**
 * The connection states by name, for code that only compares `connection.state` (a connection exists only after the library
 * has loaded, but the enum needs no import). The values are the string values of the library's own `HubConnectionState`;
 * a test checks them against it.
 */
export const HUB_STATE = {
  Disconnected: 'Disconnected' as HubConnectionState,
  Connecting: 'Connecting' as HubConnectionState,
  Connected: 'Connected' as HubConnectionState,
  Disconnecting: 'Disconnecting' as HubConnectionState,
  Reconnecting: 'Reconnecting' as HubConnectionState,
} as const;
