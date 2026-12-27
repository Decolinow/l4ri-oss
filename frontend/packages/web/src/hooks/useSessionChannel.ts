import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { HubConnection } from '@microsoft/signalr';
import { loadSignalR } from '../services/realtime/signalr';
import { fetchHubTicket } from '../services/realtime/hubTicket';
import { API_URL } from '../services/http/api';
import type { RawHistoryMessage } from '../features/chat/reconstructHistory';
import {
  applyMediaJobProgress,
  hasActiveJob,
  JOB_STALL_AFTER_MS,
  markStalled,
  MediaJobProgress,
  nextStallAt,
  parseHistoryMessage,
  parseSessionChannelEvent,
  reconcileWithSnapshot,
  removeJob,
  StartedRun,
  stampReport,
} from '../features/chat/media/jobProgress';

/** Connection status for the session event hub. */
export type SessionChannelStatus = 'idle' | 'connecting' | 'live' | 'reconnecting' | 'offline';

/** How often the history is read while a job may be active. */
export const SESSION_POLL_INTERVAL_MS = 5_000;

/** After this many failed starts the channel stays offline until the conversation or the sign-in changes. */
const MAX_START_ATTEMPTS = 3;
const RETRY_DELAY_MS = 15_000;

export interface UseSessionChannelOptions {
  /** The open conversation; null closes the channel. */
  sessionId: string | null;
  accessToken: string | null;
  baseUrl?: string;
  /** Reads `GET api/lari/sessions/{id}/history?after={cursor}` for the polling fallback. */
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>;
  /** Called with each message a host module published into the conversation (live, replayed or polled). The caller ignores an id it already shows. */
  onMessage: (message: RawHistoryMessage & { sequence: number }) => void;
  /** Called when a run starts on the conversation, also from another screen; the caller ignores the one it started itself. */
  onRunStarted?: (run: StartedRun) => void;
  /**
   * Epoch milliseconds until which the fallback polls even before any progress card exists: the caller knows a job may have started (a run
   * just ended). Past it, polling follows the running cards only.
   */
  pollUntil?: number | null;
  /** Poll period; defaults to `SESSION_POLL_INTERVAL_MS`. */
  pollIntervalMs?: number;
  /**
   * How long a running job may go without a report before its card shows it as stalled (dismissable, and it no longer keeps the polling
   * going). Defaults to `JOB_STALL_AFTER_MS` (15 minutes); zero or a negative value turns the rule off.
   */
  jobStallAfterMs?: number;
}

export interface SessionChannel {
  status: SessionChannelStatus;
  /**
   * The jobs to show a card for: running ones, and failed or canceled ones until dismissed. A running job that has not reported for
   * `jobStallAfterMs` has `stalled: true` until a newer report arrives.
   */
  jobs: MediaJobProgress[];
  /** Tells the channel the highest `sequence` the screen already shows (after loading the history), so replay and polling start after it. */
  advanceCursor: (sequence: number) => void;
  /** Removes the card of a failed, canceled or stalled job. A report older than the one dismissed does not bring it back. */
  dismissJob: (jobId: string) => void;
}

/**
 * Follows the open conversation for messages a host module publishes into it (a finished video, for example) and for the progress of
 * its jobs. It opens its **own** hub connection (the run connection is busy following a run), calls `SubscribeSession` with the last
 * cursor, resubscribes after a reconnect, and closes when the conversation changes. While a job may be active and the tab is visible,
 * it reads history every 5 seconds to cover messages from another replica. It never throws: an
 * unavailable hub just leaves the channel `offline`.
 */
export function useSessionChannel(options: UseSessionChannelOptions): SessionChannel {
  const {
    sessionId, accessToken, baseUrl = API_URL, pollUntil = null, pollIntervalMs = SESSION_POLL_INTERVAL_MS, jobStallAfterMs = JOB_STALL_AFTER_MS,
  } = options;
  const [status, setStatus] = useState<SessionChannelStatus>('idle');
  const [heldJobs, setJobs] = useState<MediaJobProgress[]>([]);
  const [now, setNow] = useState(() => Date.now());
  const cursorRef = useRef(0);
  // The revision each dismissed job had: a replayed report that is not newer (the server keeps an idle job for 30 minutes) must not bring the card back.
  const dismissedRef = useRef(new Map<string, number>());
  // While a subscription replays its snapshot the progress reports are collected, then reconciled with the jobs held here in one step.
  const replayRef = useRef<MediaJobProgress[] | null>(null);
  const onMessageRef = useRef(options.onMessage);
  onMessageRef.current = options.onMessage;
  const onRunStartedRef = useRef(options.onRunStarted);
  onRunStartedRef.current = options.onRunStarted;
  const apiFetchRef = useRef(options.apiFetch);
  apiFetchRef.current = options.apiFetch;

  const advanceCursor = useCallback((sequence: number) => {
    if (Number.isFinite(sequence) && sequence > cursorRef.current) cursorRef.current = sequence;
  }, []);

  const dismissJob = useCallback((jobId: string) => {
    setJobs((current) => {
      const held = current.find((job) => job.jobId === jobId);
      if (held) dismissedRef.current.set(jobId, held.revision);
      return removeJob(current, jobId);
    });
  }, []);

  const applyReport = useCallback((report: MediaJobProgress) => {
    const dismissed = dismissedRef.current.get(report.jobId);
    if (dismissed !== undefined && report.revision <= dismissed) return;
    setJobs((current) => applyMediaJobProgress(current, report));
  }, []);

  const finishReplay = useCallback(() => {
    const snapshot = replayRef.current;
    replayRef.current = null;
    if (!snapshot || snapshot.length === 0) return;
    const fresh = snapshot.filter((report) => {
      const dismissed = dismissedRef.current.get(report.jobId);
      return dismissed === undefined || report.revision > dismissed;
    });
    setJobs((current) => reconcileWithSnapshot(current, fresh));
  }, []);

  // The one door for a message, whatever brought it: the cursor moves, the job it answers is done, the screen is told.
  const deliver = useCallback((message: RawHistoryMessage & { sequence: number }) => {
    advanceCursor(message.sequence);
    if (!message.correlationId) return;
    setJobs((current) => removeJob(current, message.correlationId as string));
    onMessageRef.current(message);
  }, [advanceCursor]);

  useEffect(() => {
    cursorRef.current = 0;
    dismissedRef.current.clear();
    replayRef.current = null;
    setJobs([]);
    if (!sessionId || !accessToken) {
      setStatus('idle');
      return undefined;
    }

    let disposed = false;
    let connection: HubConnection | null = null;
    let retryTimer: number | null = null;
    let attempts = 0;

    const subscribe = async (target: HubConnection) => {
      // The reports the server replays arrive before the call returns; they are reconciled with the jobs held here once it has.
      replayRef.current = [];
      try {
        await target.invoke('SubscribeSession', sessionId, cursorRef.current > 0 ? cursorRef.current : null);
      } finally {
        finishReplay();
      }
    };

    const scheduleRetry = () => {
      if (disposed || attempts >= MAX_START_ATTEMPTS) return;
      retryTimer = window.setTimeout(() => {
        retryTimer = null;
        void start();
      }, RETRY_DELAY_MS);
    };

    const start = async () => {
      if (disposed) return;
      attempts += 1;
      setStatus('connecting');
      try {
        const signalR = await loadSignalR();
        if (disposed) return;
        const next = new signalR.HubConnectionBuilder()
          .withUrl(`${baseUrl}/hubs/lari/runs`, {
            accessTokenFactory: () => fetchHubTicket(baseUrl, accessToken),
            withCredentials: false,
            // Same settings as the run connection: WebSockets only, no negotiate request (see useLari).
            skipNegotiation: true,
            transport: signalR.HttpTransportType.WebSockets,
          })
          .withAutomaticReconnect([0, 2_000, 5_000, 10_000, 30_000])
          .configureLogging(signalR.LogLevel.Warning)
          .build();
        next.on('OnSessionEvent', (payload: unknown) => {
          const event = parseSessionChannelEvent(payload);
          if (!event || disposed) return;
          if (event.type === 'MessageAppended') deliver(event.message);
          else if (event.type === 'RunStarted') onRunStartedRef.current?.(event.run);
          else {
            const report = stampReport(event.progress, Date.now());
            if (replayRef.current) replayRef.current.push(report);
            else applyReport(report);
          }
        });
        next.onreconnecting(() => {
          if (!disposed) setStatus('reconnecting');
        });
        next.onreconnected(async () => {
          if (disposed) return;
          try {
            // The group membership ended with the old connection: join again and replay what was missed.
            await subscribe(next);
            setStatus('live');
          } catch {
            setStatus('offline');
          }
        });
        next.onclose(() => {
          if (disposed) return;
          setStatus('offline');
          scheduleRetry();
        });
        connection = next;
        await next.start();
        if (disposed) {
          await next.stop().catch(() => undefined);
          return;
        }
        await subscribe(next);
        attempts = 0;
        if (!disposed) setStatus('live');
      } catch {
        if (disposed) return;
        setStatus('offline');
        const failed = connection;
        connection = null;
        if (failed) await failed.stop().catch(() => undefined);
        scheduleRetry();
      }
    };

    void start();

    return () => {
      disposed = true;
      if (retryTimer !== null) window.clearTimeout(retryTimer);
      const closing = connection;
      connection = null;
      if (closing) {
        void closing.invoke('UnsubscribeSession', sessionId).catch(() => undefined);
        void closing.stop().catch(() => undefined);
      }
    };
  }, [sessionId, accessToken, baseUrl, deliver, applyReport, finishReplay]);

  // A running job that stops reporting is shown as stalled once the window has passed: wake up at the moment the next one does.
  useEffect(() => {
    const at = nextStallAt(heldJobs, now, jobStallAfterMs);
    if (at === null) return undefined;
    const timer = window.setTimeout(() => setNow(Date.now()), Math.max(0, at - Date.now()) + 1);
    return () => window.clearTimeout(timer);
  }, [heldJobs, now, jobStallAfterMs]);
  const jobs = useMemo(() => markStalled(heldJobs, now, jobStallAfterMs), [heldJobs, now, jobStallAfterMs]);

  // Read history while a job may be running, including when another replica may publish outside this hub connection.
  const jobRunning = hasActiveJob(jobs);
  const shouldPoll = !!sessionId && status !== 'idle' && (jobRunning || (pollUntil !== null && Date.now() < pollUntil));
  useEffect(() => {
    if (!shouldPoll || !sessionId) return undefined;
    let stopped = false;
    let inFlight = false;

    const poll = async () => {
      if (stopped || inFlight || document.visibilityState === 'hidden') return;
      if (!jobRunning && pollUntil !== null && Date.now() >= pollUntil) return;
      inFlight = true;
      try {
        const response = await apiFetchRef.current(`/api/lari/Sessions/${sessionId}/history?after=${cursorRef.current}`);
        if (!response.ok || stopped) return;
        const items: unknown = await response.json();
        if (!Array.isArray(items) || stopped) return;
        for (const item of items) {
          const message = parseHistoryMessage(item);
          if (message) deliver(message);
        }
      } catch {
        // The next tick tries again; a failed read must never surface in the chat.
      } finally {
        inFlight = false;
      }
    };

    const timer = window.setInterval(() => void poll(), pollIntervalMs);
    const onVisible = () => {
      if (document.visibilityState === 'visible') void poll();
    };
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      stopped = true;
      window.clearInterval(timer);
      document.removeEventListener('visibilitychange', onVisible);
    };
  }, [shouldPoll, jobRunning, sessionId, pollUntil, pollIntervalMs, deliver]);

  return { status, jobs, advanceCursor, dismissJob };
}
