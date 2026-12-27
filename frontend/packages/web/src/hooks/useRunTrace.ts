import { useCallback, useEffect, useRef, useState } from 'react';
import type { HubConnection } from '@microsoft/signalr';
import { HUB_STATE, loadSignalR } from '../services/realtime/signalr';
import { fetchHubTicket } from '../services/realtime/hubTicket';
import { RunTrace } from '../types';
import { createEmptyTrace, isTerminalTraceState, reduceTraceEvent } from '../features/trace/traceProjection';
import { API_URL } from '../services/http/api';
import { getAgentRunEventIdentity } from '../utils/runEventIdentity';
import { normalizeAgentRunEvent } from '../utils/normalizeRunEvent';
import { t } from '../i18n';

/**
 * Loads durable run history first, then follows live events over SignalR while
 * the run is still active. The REST bootstrap keeps finished traces available
 * even after the live event bus has expired its replay window. SubscribeRun can
 * also finish normally for an already-terminal run whose durable history is
 * missing its terminal event, so a successful hub invocation is a terminal
 * signal even when no terminal event can be projected.
 */
export const useRunTrace = (
  runId: string | null,
  accessToken: string | null,
  baseUrl: string = API_URL
) => {
  const [trace, setTrace] = useState<RunTrace>(() => createEmptyTrace(runId || ''));
  const [status, setStatus] = useState<'idle' | 'connecting' | 'streaming' | 'done' | 'error'>('idle');
  const [error, setError] = useState<string | null>(null);
  const connectionRef = useRef<HubConnection | null>(null);
  const seenEventIdsRef = useRef<Set<string>>(new Set());
  const generationRef = useRef(0);
  const terminalRef = useRef(false);
  // Source of truth for the projected trace. Terminal detection reads this
  // (never a state updater), so it is deterministic regardless of when React
  // flushes state.
  const traceRef = useRef<RunTrace>(createEmptyTrace(runId || ''));

  const load = useCallback(async () => {
    if (!runId || !accessToken) return;

    const generation = ++generationRef.current;
    seenEventIdsRef.current = new Set();
    terminalRef.current = false;
    traceRef.current = createEmptyTrace(runId);
    setTrace(traceRef.current);
    setStatus('connecting');
    setError(null);
    // Warm the live-connection library while the history loads (a finished run never needs it, so a failure is ignored here).
    void loadSignalR().catch(() => undefined);

    try {
      const response = await fetch(
        `${baseUrl}/api/lari/runs/${encodeURIComponent(runId)}/events?afterSequence=0`,
        { headers: { Authorization: `Bearer ${accessToken}` } },
      );
      if (!response.ok) {
        throw new Error(response.status === 404
          ? t('Run not found or access denied.')
          : t('Could not load the run trace ({status}).', { status: response.status }));
      }

      const payload = await response.json() as unknown;
      // A newer load (React StrictMode runs the effect twice in development, and
      // the run or token can change) owns the shared refs. Check before touching
      // them: a stale response that fills the seen-set first makes the current
      // load skip every event as a duplicate and show an empty trace.
      if (generationRef.current !== generation) return;
      const events = Array.isArray(payload) ? payload : [];
      let restored = createEmptyTrace(runId);
      for (const rawEvent of events) {
        const event = normalizeAgentRunEvent(rawEvent);
        if (!event) continue;
        const eventId = getAgentRunEventIdentity(event);
        if (seenEventIdsRef.current.has(eventId)) continue;
        seenEventIdsRef.current.add(eventId);
        restored = reduceTraceEvent(restored, event);
      }

      traceRef.current = restored;
      terminalRef.current = isTerminalTraceState(restored.state);
      setTrace(restored);
      if (terminalRef.current) {
        setStatus('done');
        return;
      }
      setStatus(restored.steps.length > 0 ? 'streaming' : 'connecting');
    } catch (historyError) {
      if (generationRef.current === generation) {
        setStatus('error');
        setError(historyError instanceof Error ? historyError.message : t('Could not load the run trace.'));
      }
      return;
    }

    let signalR: Awaited<ReturnType<typeof loadSignalR>>;
    try {
      signalR = await loadSignalR();
    } catch (loadError) {
      if (generationRef.current === generation) {
        setStatus('error');
        setError(loadError instanceof Error ? loadError.message : t('Could not load the live connection.'));
      }
      return;
    }
    if (generationRef.current !== generation) return;

    const connection = new signalR.HubConnectionBuilder()
      .withUrl(`${baseUrl}/hubs/lari/runs`, {
        accessTokenFactory: () => fetchHubTicket(baseUrl, accessToken),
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

    const subscribe = (afterSequence: number | null = null) => {
      // SubscribeRun is long-lived and is cancelled by SignalR when the
      // connection drops. It must be started again after a reconnect.
      void connection.invoke('SubscribeRun', runId, afterSequence).then((terminalState: unknown) => {
        if (generationRef.current !== generation) return;
        if (terminalRef.current) {
          setStatus('done');
          return;
        }

        const state = terminalTraceStateFromHubResult(terminalState);
        const finishedTrace = { ...traceRef.current, state };
        traceRef.current = finishedTrace;
        terminalRef.current = true;
        setTrace(finishedTrace);
        setError(null);
        setStatus('done');
      }).catch(() => {
        if (
          generationRef.current === generation
          && !terminalRef.current
          && connection.state === HUB_STATE.Connected
        ) {
          setStatus('error');
          setError(t('Could not subscribe to the run trace.'));
        }
      });
    };

    connection.on('OnEvent', (payload: unknown) => {
      const event = normalizeAgentRunEvent(payload);
      if (!event) return;

      if (generationRef.current !== generation) return;
      // Defense in depth against duplicate delivery on top of
      // reduceTraceEvent's own event-identity dedup. Sequence is an ordering
      // cursor, not an identity: two valid events must not be collapsed just
      // because a provider or projected child reused a sequence/type pair.
      const eventId = getAgentRunEventIdentity(event);
      if (seenEventIdsRef.current.has(eventId)) return;
      seenEventIdsRef.current.add(eventId);

      // Reduce outside of any state updater: the terminal flag must be
      // correct by the time the SubscribeRun promise settles, which can happen
      // before React runs a deferred updater.
      const next = reduceTraceEvent(traceRef.current, event);
      traceRef.current = next;
      terminalRef.current = isTerminalTraceState(next.state);
      setTrace(next);
      setStatus(terminalRef.current ? 'done' : 'streaming');
    });
    connection.onreconnecting(() => {
      if (generationRef.current === generation && !terminalRef.current) {
        setStatus('connecting');
        setError(null);
      }
    });
    connection.onreconnected(() => {
      if (generationRef.current !== generation || terminalRef.current) return;
      setStatus('streaming');
      // Replaying from the beginning closes any gap caused by events arriving
      // out of order immediately before the connection dropped. Event ids
      // make this safe; already-rendered rows are ignored.
      subscribe(null);
    });
    connection.onclose(() => {
      if (generationRef.current === generation) {
        if (terminalRef.current) {
          setStatus('done');
        } else {
          setStatus('error');
          setError(t('The real-time trace connection was closed.'));
        }
      }
    });

    connectionRef.current = connection;

    try {
      await connection.start();
      if (generationRef.current !== generation) {
        await connection.stop().catch(() => undefined);
        return;
      }
      // SubscribeRun remains open until the run terminates. Use invoke so a
      // hub-side failure is observable, but do not await the long-lived call:
      // the trace must continue receiving OnEvent callbacks immediately.
      subscribe(traceRef.current.lastSequence || null);
      setStatus((current) => (current === 'connecting' ? 'streaming' : current));
    } catch (connectError) {
      if (generationRef.current === generation) {
        setStatus('error');
        setError(t('Could not load the run trace.'));
      }
    }
  }, [runId, accessToken, baseUrl]);

  useEffect(() => {
    load().catch(() => undefined);

    return () => {
      generationRef.current += 1;
      const connection = connectionRef.current;
      connectionRef.current = null;
      if (connection) connection.stop().catch(() => undefined);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [runId, accessToken, baseUrl]);

  const reconnect = useCallback(() => {
    const connection = connectionRef.current;
    connectionRef.current = null;
    (connection ? connection.stop().catch(() => undefined) : Promise.resolve())
      .then(() => load());
  }, [load]);

  return {
    trace,
    status,
    error,
    isTerminal: isTerminalTraceState(trace.state),
    reconnect,
  };
};

function terminalTraceStateFromHubResult(result: unknown): RunTrace['state'] {
  if (typeof result !== 'string') return 'finished';

  switch (result.trim().toLowerCase()) {
    case 'completed':
      return 'completed';
    case 'failed':
    case 'timedout':
    case 'timed_out':
      return 'failed';
    case 'cancelled':
    case 'canceled':
      return 'cancelled';
    default:
      return 'finished';
  }
}
