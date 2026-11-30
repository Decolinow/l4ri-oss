import { AgentRunEvent } from '../types';

type WireRunId = string | { value?: unknown } | null | undefined;

const normalizeRunId = (value: WireRunId): string | undefined => {
  if (typeof value === 'string') return value;
  if (value && typeof value === 'object') return normalizeRunId(value.value as WireRunId);
  return undefined;
};

/**
 * The server sends the keys of an event's data in camelCase on every route (RunEventWireCasing); this stays as a safety net for
 * an older server, whose stored history can come back with a capital first letter. The views read camelCase, so the first level
 * of an object payload is lower-cased at the boundary. A text, array or missing payload, and a key that is already lower-case, are untouched.
 */
const camelCaseDataKeys = (data: unknown): unknown => {
  if (!data || typeof data !== 'object' || Array.isArray(data)) return data;
  const entries = Object.entries(data as Record<string, unknown>);
  if (!entries.some(([key]) => key[0] !== key[0].toLowerCase())) return data;
  return Object.fromEntries(entries.map(([key, value]) => [key[0].toLowerCase() + key.slice(1), value]));
};

/**
 * Accepts both the current string wire contract and older servers that
 * serialized AgentRunId as `{ value: string }`. Normalizing at the transport
 * boundary keeps the reducer and trace projection operating on one shape.
 */
export const normalizeAgentRunEvent = (payload: unknown): AgentRunEvent | null => {
  if (!payload || typeof payload !== 'object') return null;

  const candidate = payload as Partial<AgentRunEvent> & {
    runId?: WireRunId;
    rootRunId?: WireRunId;
    parentRunId?: WireRunId;
    sourceRunId?: WireRunId;
  };
  const runId = normalizeRunId(candidate.runId);
  if (typeof candidate.type !== 'string') return null;

  return {
    ...candidate,
    data: camelCaseDataKeys(candidate.data),
    // Some older test/infrastructure events omit the correlation id. Keep
    // those lifecycle events usable; real run events are normalized to their
    // string id above and still pass the active-run guard in useLari.
    runId: runId || '',
    rootRunId: normalizeRunId(candidate.rootRunId),
    parentRunId: normalizeRunId(candidate.parentRunId),
    sourceRunId: normalizeRunId(candidate.sourceRunId),
  } as AgentRunEvent;
};
