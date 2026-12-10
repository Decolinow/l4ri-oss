import { useCallback, useEffect, useRef, useState } from 'react';
import type { HubConnection } from '@microsoft/signalr';
import { HUB_STATE, loadSignalR } from '../services/realtime/signalr';
import {
  AgentRunEvent,
  AgentRunEventType,
  ConnectionStatus,
  CreateRunRequest,
  CreateRunResult,
} from '../types';
import { API_URL } from '../services/http/api';
import { ApiRequestError, friendlyErrorMessage } from '../services/http/apiError';
import { parseRetryAfter, RateLimitError } from '../services/http/retryAfter';
import { getAgentRunEventIdentity } from '../utils/runEventIdentity';
import { normalizeAgentRunEvent } from '../utils/normalizeRunEvent';

const terminalEvents = new Set<AgentRunEventType>([
  AgentRunEventType.RunCompleted,
  AgentRunEventType.RunFailed,
  AgentRunEventType.RunCancelled,
  AgentRunEventType.BudgetExceeded,
  AgentRunEventType.ContextLimitExceeded,
]);

export interface UseLariOptions {
  /** Called when the API rejects the access token (HTTP 401), so the host can end the stale session. */
  onUnauthorized?: () => void;
}

export const useLari = (
  accessToken: string | null,
  baseUrl: string = API_URL,
  options?: UseLariOptions
) => {
  const onUnauthorizedRef = useRef(options?.onUnauthorized);
  onUnauthorizedRef.current = options?.onUnauthorized;
  const [isRunning, setIsRunning] = useState(false);
  const [isCancelling, setIsCancelling] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // Absolute time the caller may retry run-creation at, after a 429
  // from POST /api/lari/Runs (the "lari-runs" rate-limit policy). Consumers
  // (the chat composer) disable Send and show a countdown until this passes.
  const [runsThrottledUntil, setRunsThrottledUntil] = useState<Date | null>(null);
  const [connectionStatus, setConnectionStatus] = useState<ConnectionStatus>('disconnected');
  const connectionRef = useRef<HubConnection | null>(null);
  const connectionTokenRef = useRef<string | null>(null);
  const connectionStartRef = useRef<Promise<void> | null>(null);
  const cleanupTimerRef = useRef<number | null>(null);
  const reconnectTimerRef = useRef<number | null>(null);
  const connectRef = useRef<(() => Promise<void>) | null>(null);
  const lastResumeAtRef = useRef(0);
  const activeRunIdRef = useRef<string | null>(null);
  const afterSequenceRef = useRef<number | null>(null);
  const contiguousSequenceRef = useRef(0);
  const receivedSequencesRef = useRef<Set<number>>(new Set());
  const seenEventIdsRef = useRef<Set<string>>(new Set());
  const subscriptionRef = useRef<{
    connection: HubConnection;
    runId: string;
  } | null>(null);
  const onEventRef = useRef<((event: AgentRunEvent) => void) | null>(null);

  // One entry point for events that arrive over the hub and for events recovered from the
  // durable history, so both end a run the same way.
  const processEvent = useCallback((event: AgentRunEvent) => {
    const activeRunId = activeRunIdRef.current;
    // A previous long-lived hub invocation can finish after a new run has
    // started on the same SignalR connection. Never let that stale stream
    // mutate the new assistant message.
    const eventRunIds = [event.runId, event.rootRunId, event.parentRunId, event.sourceRunId]
      .filter((value): value is string => typeof value === 'string' && value.length > 0);
    if (!activeRunId || eventRunIds.length === 0 || !eventRunIds.includes(activeRunId)) {
      return;
    }

    const eventId = getAgentRunEventIdentity(event);
    if (seenEventIdsRef.current.has(eventId)) return;
    seenEventIdsRef.current.add(eventId);

    // SignalR delivery is not a reliable ordering boundary. Advance the
    // replay cursor only across a contiguous prefix; if sequence 8 arrives
    // before 7, keep 6 as the cursor so a reconnect replays the gap.
    if (Number.isFinite(event.sequence) && event.sequence > 0) {
      receivedSequencesRef.current.add(event.sequence);
      while (receivedSequencesRef.current.has(contiguousSequenceRef.current + 1)) {
        receivedSequencesRef.current.delete(contiguousSequenceRef.current + 1);
        contiguousSequenceRef.current += 1;
      }
      afterSequenceRef.current = contiguousSequenceRef.current || null;
    }

    onEventRef.current?.(event);
    // A terminal event from a child run must not close the root composer.
    // The backend projects root-owned terminal events without sourceRunId.
    if (terminalEvents.has(event.type) && activeRunId === event.runId && !event.sourceRunId) {
      setIsRunning(false);
      setIsCancelling(false);
      activeRunIdRef.current = null;
      afterSequenceRef.current = null;
      contiguousSequenceRef.current = 0;
      receivedSequencesRef.current.clear();
      subscriptionRef.current = null;
      onEventRef.current = null;
    }
  }, []);

  // Ends the active run as failed when the hub cannot say how it ended, so the chat never
  // stays in a busy state with no way forward. The failure travels as an ordinary RunFailed
  // event, which the chat reducer already renders with the reason.
  const failActiveRun = useCallback((runId: string, message: string) => {
    if (activeRunIdRef.current !== runId) return;
    setError(message);
    processEvent({
      eventId: `client-failure-${runId}`,
      type: AgentRunEventType.RunFailed,
      message,
      timestamp: new Date().toISOString(),
      sequence: Number.MAX_SAFE_INTEGER,
      runId,
      tenantId: '',
    });
  }, [processEvent]);

  // After the hub subscription ends, the durable history is the authority: it holds the
  // terminal event even when the live stream did not deliver it.
  const recoverTerminalEvent = useCallback(async (runId: string, token: string) => {
    try {
      const after = afterSequenceRef.current ?? 0;
      const response = await fetch(`${baseUrl}/api/lari/runs/${runId}/events?afterSequence=${after}`, {
        headers: { Authorization: `Bearer ${token}` },
      });
      if (response.status === 401) {
        onUnauthorizedRef.current?.();
        return false;
      }
      if (!response.ok) return false;
      const history: unknown = await response.json();
      if (!Array.isArray(history)) return false;
      for (const payload of history) {
        const event = normalizeAgentRunEvent(payload);
        if (event) processEvent(event);
      }
      return activeRunIdRef.current !== runId;
    } catch {
      return false;
    }
  }, [baseUrl, processEvent]);

  const scheduleReconnect = useCallback((delay = 1_000) => {
    if (
      !accessToken
      || !activeRunIdRef.current
      || document.visibilityState === 'hidden'
      || reconnectTimerRef.current !== null
    ) {
      return;
    }

    reconnectTimerRef.current = window.setTimeout(() => {
      reconnectTimerRef.current = null;
      if (!activeRunIdRef.current || document.visibilityState === 'hidden') return;
      connectRef.current?.().catch(() => undefined);
    }, delay);
  }, [accessToken]);

  const subscribeActiveRun = useCallback(async () => {
    const connection = connectionRef.current;
    const runId = activeRunIdRef.current;
    if (!connection || !runId || connection.state !== HUB_STATE.Connected) {
      return;
    }

    const existingSubscription = subscriptionRef.current;
    if (
      existingSubscription?.connection === connection
      && existingSubscription.runId === runId
    ) {
      return;
    }

    // SubscribeRun is a long-lived hub method and only completes when the run
    // reaches a terminal state. `invoke` still matters here because it
    // surfaces server-side subscription failures; deliberately do not await
    // it or connection setup would block until the delegated tree finishes.
    const subscription = connection.invoke('SubscribeRun', runId, afterSequenceRef.current)
      .then(() => {
        // The hub only ends the subscription once the run is over. If no terminal event
        // reached this client, ask the durable history instead of waiting forever.
        if (activeRunIdRef.current === runId && accessToken) {
          void recoverTerminalEvent(runId, accessToken);
        }
      })
      .catch(() => {
        if (activeRunIdRef.current !== runId) return;
        if (connection.state === HUB_STATE.Connected && accessToken) {
          // The server answered and refused the subscription (unknown run, no access). Retrying
          // cannot help: recover what the history knows, otherwise end the run as failed.
          void recoverTerminalEvent(runId, accessToken).then((recovered) => {
            if (!recovered) {
              failActiveRun(runId, 'The run could not be followed. Try sending the message again.');
            }
          });
          return;
        }
        setError('The real-time run subscription is unavailable.');
        scheduleReconnect();
      });
    subscriptionRef.current = { connection, runId };
    void subscription.then(() => {
      if (
        subscriptionRef.current?.connection === connection
        && subscriptionRef.current.runId === runId
      ) {
        subscriptionRef.current = null;
      }
    });
  }, [accessToken, failActiveRun, recoverTerminalEvent, scheduleReconnect]);

  const connect = useCallback(async () => {
    if (!accessToken) return;

    // Loaded before anything is read from the refs: from here to the assignment of connectionRef nothing awaits, so two
    // calls cannot both decide to open a connection.
    const signalR = await loadSignalR();
    let current = connectionRef.current;
    if (current && connectionTokenRef.current !== accessToken) {
      connectionRef.current = null;
      connectionTokenRef.current = null;
      connectionStartRef.current = null;
      subscriptionRef.current = null;
      await current.stop().catch(() => undefined);
      current = null;
    }

    if (
      current?.state === HUB_STATE.Connecting
      && connectionStartRef.current
    ) {
      await connectionStartRef.current;
      return;
    }

    if (
      current?.state === HUB_STATE.Connected
      || current?.state === HUB_STATE.Reconnecting
    ) {
      return;
    }

    setConnectionStatus('connecting');
    setError(null);
    const connection = new signalR.HubConnectionBuilder()
      .withUrl(`${baseUrl}/hubs/lari/runs`, {
        accessTokenFactory: () => accessToken,
        // The hub authenticates with the bearer token; credentialed requests would need a credentialed CORS policy.
        withCredentials: false,
        // WebSockets only, with no negotiate request: a connection token is valid only on the replica that issued it, so a
        // negotiate and the upgrade that follow it could land on two replicas. No fallback transport, no session affinity.
        skipNegotiation: true,
        transport: signalR.HttpTransportType.WebSockets,
      })
      .withAutomaticReconnect([0, 2_000, 5_000, 10_000, 30_000])
      .configureLogging(signalR.LogLevel.Warning)
      .build();

    connection.on('OnEvent', (payload: unknown) => {
      const event = normalizeAgentRunEvent(payload);
      if (event) processEvent(event);
    });
    connection.onreconnecting(() => {
      if (connectionRef.current === connection) {
        subscriptionRef.current = null;
        setConnectionStatus('reconnecting');
      }
    });
    connection.onreconnected(async () => {
      if (connectionRef.current !== connection) return;
      subscriptionRef.current = null;
      setConnectionStatus('connected');
      setError(null);
      await subscribeActiveRun().catch(() => {
        scheduleReconnect();
      });
    });
    connection.onclose(() => {
      if (connectionRef.current === connection) {
        subscriptionRef.current = null;
        setConnectionStatus('disconnected');
        scheduleReconnect();
      }
    });

    connectionRef.current = connection;
    connectionTokenRef.current = accessToken;
    const startPromise = connection.start();
    connectionStartRef.current = startPromise;
    try {
      await startPromise;
      if (connectionRef.current !== connection) {
        await connection.stop();
        return;
      }
      setConnectionStatus('connected');
      setError(null);
      await subscribeActiveRun();
    } catch (connectionError) {
      if (connectionRef.current === connection) {
        setConnectionStatus('disconnected');
        setError('The real-time connection is unavailable.');
      }
      throw connectionError;
    } finally {
      if (connectionStartRef.current === startPromise) {
        connectionStartRef.current = null;
      }
    }
  }, [accessToken, baseUrl, processEvent, scheduleReconnect, subscribeActiveRun]);

  connectRef.current = connect;

  const resumeLiveConnection = useCallback(async () => {
    if (!accessToken || document.visibilityState === 'hidden') return;

    const now = Date.now();
    if (activeRunIdRef.current) {
      if (now - lastResumeAtRef.current < 500) return;
      lastResumeAtRef.current = now;
    }

    const current = connectionRef.current;
    if (current?.state === HUB_STATE.Reconnecting) {
      // A browser may leave SignalR stuck in its reconnecting state while a
      // background tab is suspended. Starting a fresh connection immediately
      // on return is faster and still safe because SubscribeRun replays from
      // afterSequenceRef.current.
      connectionRef.current = null;
      connectionTokenRef.current = null;
      connectionStartRef.current = null;
      subscriptionRef.current = null;
      await current.stop().catch(() => undefined);
    }

    const connected = connectionRef.current;
    if (connected?.state === HUB_STATE.Connected) {
      await subscribeActiveRun();
      return;
    }

    await connect();
  }, [accessToken, connect, subscribeActiveRun]);

  useEffect(() => {
    const resume = () => {
      resumeLiveConnection().catch(() => undefined);
    };

    const handleVisibilityChange = () => {
      if (document.visibilityState === 'visible') resume();
    };

    document.addEventListener('visibilitychange', handleVisibilityChange);
    window.addEventListener('focus', resume);
    window.addEventListener('pageshow', resume);
    window.addEventListener('online', resume);

    return () => {
      document.removeEventListener('visibilitychange', handleVisibilityChange);
      window.removeEventListener('focus', resume);
      window.removeEventListener('pageshow', resume);
      window.removeEventListener('online', resume);
    };
  }, [resumeLiveConnection]);

  useEffect(() => {
    if (cleanupTimerRef.current !== null) {
      window.clearTimeout(cleanupTimerRef.current);
      cleanupTimerRef.current = null;
    }
    if (reconnectTimerRef.current !== null) {
      window.clearTimeout(reconnectTimerRef.current);
      reconnectTimerRef.current = null;
    }

    if (!accessToken) {
      const connection = connectionRef.current;
      connectionRef.current = null;
      connectionTokenRef.current = null;
      connectionStartRef.current = null;
      subscriptionRef.current = null;
      if (connection) connection.stop().catch(() => undefined);
      setConnectionStatus('disconnected');
      return;
    }

    connect().catch(() => undefined);

    return () => {
      const connection = connectionRef.current;
      const token = accessToken;
      cleanupTimerRef.current = window.setTimeout(() => {
        cleanupTimerRef.current = null;
        if (
          connection
          && connectionRef.current === connection
          && connectionTokenRef.current === token
        ) {
          connectionRef.current = null;
          connectionTokenRef.current = null;
          connectionStartRef.current = null;
          connection.stop().catch(() => undefined);
        }
      }, 0);
    };
  }, [accessToken, connect]);

  const startRun = useCallback(
    async (request: CreateRunRequest, onEvent: (event: AgentRunEvent) => void) => {
      if (!accessToken) throw new Error('Authentication is required.');

      setIsRunning(true);
      setIsCancelling(false);
      setError(null);
      setRunsThrottledUntil(null);
      onEventRef.current = onEvent;
      activeRunIdRef.current = null;
      afterSequenceRef.current = null;
      contiguousSequenceRef.current = 0;
      receivedSequencesRef.current.clear();
      seenEventIdsRef.current.clear();
      subscriptionRef.current = null;

      try {
        await connect();
        if (
          connectionRef.current?.state
          !== HUB_STATE.Connected
        ) {
          throw new Error('The real-time connection is not yet available.');
        }

        const response = await fetch(`${baseUrl}/api/lari/Runs`, {
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            Authorization: `Bearer ${accessToken}`,
          },
          body: JSON.stringify(request),
        });
        if (response.status === 401) {
          onUnauthorizedRef.current?.();
          throw new ApiRequestError('Your session has expired. Sign in again.', { status: 401 });
        }
        if (response.status === 429) {
          const retryAt = parseRetryAfter(response.headers.get('Retry-After'));
          throw new RateLimitError('Too many requests. Please wait before sending another message.', retryAt);
        }
        if (response.status === 413) {
          // The host's own message names the limit (Lari:Chat:MaxInputCharacters), which is more useful than a status code.
          const body = await response.json().catch(() => null) as { message?: string } | null;
          throw new ApiRequestError(
            body?.message ?? 'The message is too large to send. Split it or attach it as a file.',
            { status: 413 },
          );
        }
        if (response.status === 503) {
          // `large_input_unavailable`: the host could not save the long message and says so in its own words.
          const body = await response.json().catch(() => null) as { message?: string } | null;
          throw new ApiRequestError(body?.message ?? 'The service is unavailable. Try again.', { status: 503 });
        }
        if (!response.ok) {
          throw new ApiRequestError(`Failed to start the run (${response.status}).`, { status: response.status });
        }

        const { runId, sessionId, largeInput, inlineInputCharacters } = await response.json() as CreateRunResult;
        activeRunIdRef.current = runId;
        await subscribeActiveRun();
        return { runId, sessionId, largeInput, inlineInputCharacters };
      } catch (runError) {
        if (runError instanceof RateLimitError) {
          setRunsThrottledUntil(runError.retryAt);
        }
        setError(friendlyErrorMessage(runError, 'Failed to start the run.'));
        setIsRunning(false);
        throw runError;
      }
    },
    [accessToken, baseUrl, connect, subscribeActiveRun]
  );

  const cancelRun = useCallback(
    async (runId: string) => {
      if (!accessToken) return;
      const response = await fetch(`${baseUrl}/api/lari/runs/${runId}/cancel`, {
        method: 'POST',
        headers: { Authorization: `Bearer ${accessToken}` },
      });
      if (response.status === 401) onUnauthorizedRef.current?.();
      if (response.status === 409) {
        // The run had already reached a terminal state before the request
        // arrived — not an error the user needs to act on.
        if (activeRunIdRef.current === runId) {
          setIsRunning(false);
          setIsCancelling(false);
          // A 409 is the server's authoritative answer that the run already
          // reached a terminal state. Clear the local cursor as well, or a
          // later focus/reconnect cycle can keep trying to subscribe to a
          // completed run and block the next interaction.
          activeRunIdRef.current = null;
          afterSequenceRef.current = null;
          contiguousSequenceRef.current = 0;
          receivedSequencesRef.current.clear();
          subscriptionRef.current = null;
          onEventRef.current = null;
        }
        return;
      }
      if (!response.ok) {
        const message = 'Could not cancel the run.';
        if (activeRunIdRef.current === runId) {
          setIsCancelling(false);
          setError(message);
        }
        throw new Error(message);
      }
      if (activeRunIdRef.current === runId) {
        // HTTP 202 means the cooperative cancellation was accepted, not
        // that the runtime has stopped. Keep the composer locked until the
        // authoritative RunCancelled/RunFailed event arrives.
        setIsCancelling(true);
      }
    },
    [accessToken, baseUrl]
  );

  const resetRunState = useCallback(() => {
    activeRunIdRef.current = null;
    afterSequenceRef.current = null;
    contiguousSequenceRef.current = 0;
    receivedSequencesRef.current.clear();
    seenEventIdsRef.current.clear();
    subscriptionRef.current = null;
    onEventRef.current = null;
    if (reconnectTimerRef.current !== null) {
      window.clearTimeout(reconnectTimerRef.current);
      reconnectTimerRef.current = null;
    }
    setIsRunning(false);
    setIsCancelling(false);
    setError(null);
    setRunsThrottledUntil(null);
  }, []);

  const approveTool = useCallback(
    async (
      runId: string,
      toolCallId: string,
      approved: boolean,
      onEvent?: (event: AgentRunEvent) => void
    ) => {
      if (!accessToken) throw new Error('Authentication is required.');

      // Approval can be clicked after a page reload, when this hook has no
      // active run yet. Bind the run and callback before subscribing so the
      // durable replay and the continuation land in the current chat.
      if (activeRunIdRef.current !== runId) {
        activeRunIdRef.current = runId;
        afterSequenceRef.current = null;
        contiguousSequenceRef.current = 0;
        receivedSequencesRef.current.clear();
        seenEventIdsRef.current.clear();
        subscriptionRef.current = null;
      }
      if (onEvent) onEventRef.current = onEvent;
      setIsRunning(true);
      setIsCancelling(false);
      try {
        await connect();
        await subscribeActiveRun();

        const action = approved ? 'approve' : 'reject';
        const response = await fetch(
          `${baseUrl}/api/lari/runs/${runId}/approvals/${toolCallId}/${action}`,
          {
            method: 'POST',
            headers: { Authorization: `Bearer ${accessToken}` },
          }
        );
        if (response.status === 401) onUnauthorizedRef.current?.();
        if (!response.ok) {
          throw new ApiRequestError(`Could not record the decision (${response.status}).`, { status: response.status });
        }

        // The backend dispatches the continuation atomically after recording
        // either decision. Keeping one authoritative transition avoids the old
        // approve-only second request and guarantees reject also unblocks the run.
      } catch (decisionError) {
        // A connection or HTTP failure must not leave the composer locked in
        // a phantom running state. The card remains retryable and the durable
        // run remains authoritative if the server had already accepted it.
        setIsRunning(false);
        setError(friendlyErrorMessage(decisionError, 'Could not record the decision.'));
        throw decisionError;
      }
    },
    [accessToken, baseUrl, connect, subscribeActiveRun]
  );

  return {
    isRunning,
    isCancelling,
    error,
    connectionStatus,
    runsThrottledUntil,
    startRun,
    approveTool,
    cancelRun,
    resetRunState,
    reconnect: connect,
  };
};
