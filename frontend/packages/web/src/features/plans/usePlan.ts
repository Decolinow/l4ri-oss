import { useCallback, useEffect, useRef, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { ApiRequestError, getApiBaseUrl } from '../../services/http/api';
import { loadSignalR } from '../../services/realtime/signalr';
import { fetchHubTicket } from '../../services/realtime/hubTicket';
import { t } from '../../i18n';
import { isFinished, planUrl, readItems, readPlan, type Plan, type PlanEvent } from './plansApi';

const POLL_MS = 10_000;

/** Calls `onUpdate` when the runs hub says the plan changed. Polling covers a hub that is not reachable. */
function usePlanUpdates(planId: string, onUpdate: () => void) {
  const { accessToken } = useAuth();
  useEffect(() => {
    if (!accessToken) return undefined;
    let stopped = false;
    let stop: (() => Promise<void>) | undefined;
    void (async () => {
      const signalR = await loadSignalR();
      if (stopped) return;
      const connection = new signalR.HubConnectionBuilder()
        .withUrl(`${getApiBaseUrl()}/hubs/lari/runs`, {
          accessTokenFactory: () => fetchHubTicket(getApiBaseUrl(), accessToken),
          withCredentials: false,
          skipNegotiation: true,
          transport: signalR.HttpTransportType.WebSockets,
        })
        .withAutomaticReconnect()
        .configureLogging(signalR.LogLevel.None)
        .build();
      connection.on('PlanUpdated', (payload: { planId?: string }) => {
        if (payload?.planId === planId) onUpdate();
      });
      // Updates sent while the connection was down are not repeated.
      connection.onreconnected(() => onUpdate());
      stop = () => connection.stop();
      await connection.start();
    })().catch(() => undefined);
    return () => {
      stopped = true;
      void stop?.().catch(() => undefined);
    };
  }, [accessToken, planId, onUpdate]);
}

export function usePlan(planId: string) {
  const request = useApiRequest();
  const [plan, setPlan] = useState<Plan | null>(null);
  const [events, setEvents] = useState<PlanEvent[]>([]);
  const [error, setError] = useState<unknown>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const after = useRef(0);

  const reload = useCallback(async () => {
    try {
      setPlan(readPlan(await request(planUrl(planId))));
      setError(null);
    } catch (failure) {
      setError(failure);
      return;
    }
    try {
      const fresh = readItems<PlanEvent>(await request(planUrl(planId, `/events?after=${after.current}`)));
      if (fresh.length) {
        after.current = Math.max(after.current, ...fresh.map((event) => event.sequence));
        setEvents((known) => [...known, ...fresh.filter((event) => !known.some((k) => k.sequence === event.sequence))]);
      }
    } catch {
      // The timeline is secondary: the plan stays on screen and the next read tries again.
    }
  }, [planId, request]);

  useEffect(() => {
    after.current = 0;
    setEvents([]);
    setPlan(null);
    void reload();
  }, [reload]);

  const onUpdate = useCallback(() => void reload(), [reload]);
  usePlanUpdates(planId, onUpdate);

  const live = plan !== null && !isFinished(plan.status);
  useEffect(() => {
    if (!live) return undefined;
    const timer = window.setInterval(onUpdate, POLL_MS);
    return () => window.clearInterval(timer);
  }, [live, onUpdate]);

  /** Sends one change. A version conflict rereads the plan and tells the person to look again. */
  const act = useCallback(async (suffix: string, init: RequestInit): Promise<boolean> => {
    setBusy(true);
    setNotice(null);
    try {
      await request(planUrl(planId, suffix), init);
      await reload();
      return true;
    } catch (failure) {
      if (failure instanceof ApiRequestError && failure.status === 409) {
        await reload();
        setNotice(t('The plan changed in the meantime. It was reloaded: review it and try again.'));
      } else {
        setNotice(failure instanceof Error ? failure.message : t('Could not change the plan.'));
      }
      return false;
    } finally {
      setBusy(false);
    }
  }, [planId, reload, request]);

  return { plan, events, error, notice, setNotice, busy, reload, act };
}
