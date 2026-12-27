import React, { useRef, useSyncExternalStore } from 'react';
import { Button, notification } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { usePolling } from '../../hooks/usePolling';
import { isFinished, needsDecision, readItems, readPlan, type Plan } from '../../features/plans/plansApi';
import { t } from '../../i18n';

const POLL_MS = 30_000;
const LIST_URL = '/api/lari/plans?status=AwaitingApproval&status=Running&status=Paused&status=Verifying&pageSize=100';

let count = 0;
const listeners = new Set<() => void>();
const subscribe = (listener: () => void) => {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
};

/** How many of the person's own plans wait for them; the Plans menu entry shows it. */
export const planAttentionCount = () => count;

function setCount(next: number) {
  if (next === count) return;
  count = next;
  listeners.forEach((listener) => listener());
}

export const waitsForPerson = (plan: Plan) => !isFinished(plan.status)
  && (plan.status === 'AwaitingApproval' || needsDecision(plan) || (plan.attentionTasks?.length ?? 0) > 0);

/** Watches the person's plans and says once, wherever they are, that one waits for them. Returns the count, so the menu redraws. */
export function usePlanAttention(enabled: boolean, path: string, navigate: (path: string) => void) {
  const request = useApiRequest();
  const [api, holder] = notification.useNotification();
  const said = useRef(new Set<string>());
  const latest = useRef({ path, navigate });
  latest.current = { path, navigate };

  usePolling(async (signal) => {
    let waiting: Plan[];
    try {
      waiting = readItems<Plan>(await request(LIST_URL)).map(readPlan).filter(waitsForPerson);
    } catch {
      // Plans may be off in this host: nothing to show, and the next read tries again.
      return;
    }
    if (signal.aborted) return;
    setCount(waiting.length);
    for (const id of said.current) if (!waiting.some((plan) => plan.id === id)) said.current.delete(id);
    for (const plan of waiting) {
      if (said.current.has(plan.id)) continue;
      said.current.add(plan.id);
      if (latest.current.path === `/plans/${plan.id}`) continue;
      api.warning({
        key: plan.id,
        title: t('A plan is waiting for you'),
        description: plan.title,
        duration: 0,
        actions: (
          <Button onClick={() => { api.destroy(plan.id); latest.current.navigate(`/plans/${encodeURIComponent(plan.id)}`); }}>
            {t('Open plan')}
          </Button>
        ),
      });
    }
  }, enabled ? POLL_MS : null, { immediate: true, restartOn: request });

  const waiting = useSyncExternalStore(subscribe, planAttentionCount);
  return { waiting, holder };
}
