// Runs: start a run, follow its events by polling until it ends (or pauses for an approval), and read what happened.
import { sleep, errorMessage } from './util.mjs';

/** Events that end a run. `BudgetExceeded` ends a refused run too (the final state is Failed), and so does a context overflow. */
export const TERMINAL = new Set(['RunCompleted', 'RunFailed', 'RunCancelled', 'BudgetExceeded', 'ContextLimitExceeded']);

export class RunHandle {
  constructor(runId, sessionId, start) {
    this.runId = runId;
    this.sessionId = sessionId;
    this.start = start;
    this.events = [];
  }
}

/**
 * Starts a run. `agent` is { name } or { id } or { useDefault: true }. Returns { runId, sessionId, response }.
 * `fileContents` attaches uploaded files (see `uploadFile`).
 */
export async function startRun(client, { agent, input, sessionId, fileContents, expect = 200 }) {
  const body = { input };
  if (agent?.useDefault) body.useDefaultAgent = true;
  else if (agent?.id) body.agentId = agent.id;
  else body.agentName = agent?.name;
  if (sessionId) body.sessionId = sessionId;
  if (fileContents) body.fileContents = fileContents;
  const response = await client.post('/api/lari/runs', body, { expect });
  return { runId: response.json?.runId, sessionId: response.json?.sessionId, response };
}

/**
 * Polls the events of a run until a terminal event, or (with `stopAtApproval`) until an approval is requested.
 * Returns { events, terminal, state, paused, timedOut, ms }. Never throws on a failed run: the caller decides.
 */
export async function waitForRun(client, runId, { timeoutMs = 180_000, stopAtApproval = false, intervalMs = 600, afterSequence = 0 } = {}) {
  const started = Date.now();
  const events = [];
  let after = afterSequence;
  let seenApproval = false;
  while (Date.now() - started < timeoutMs) {
    const response = await client.get(`/api/lari/runs/${runId}/events?afterSequence=${after}`);
    if (response.ok && Array.isArray(response.json)) {
      for (const event of response.json) {
        // The polled events endpoint writes the data keys in PascalCase; the checks read camelCase (as the stream sends it).
        if (event.data && typeof event.data === 'object') {
          event.data = camelKeys(event.data);
          if (event.data.tokens && typeof event.data.tokens === 'object') event.data.tokens = camelKeys(event.data.tokens);
        }
        events.push(event);
        after = Math.max(after, event.sequence ?? after);
      }
    } else if (response.status >= 400 && response.status !== 429) {
      throw new Error(`Reading the events of run ${runId} answered HTTP ${response.status}`);
    }
    const terminal = events.find((event) => TERMINAL.has(event.type));
    if (terminal) return { events, terminal, state: terminalState(terminal), paused: false, timedOut: false, ms: Date.now() - started };
    if (events.some((event) => event.type === 'ApprovalRequested')) seenApproval = true;
    if (stopAtApproval && seenApproval) {
      // An approval pause leaves the run waiting: give the runtime a moment to publish the pause before returning.
      await sleep(400);
      return { events, terminal: null, state: 'WaitingForApproval', paused: true, timedOut: false, ms: Date.now() - started };
    }
    await sleep(intervalMs);
  }
  return { events, terminal: null, state: 'Timeout', paused: false, timedOut: true, ms: Date.now() - started };
}

function terminalState(event) {
  switch (event.type) {
    case 'RunCompleted': return 'Completed';
    case 'RunCancelled': return 'Cancelled';
    case 'BudgetExceeded': return 'BudgetExceeded';
    case 'ContextLimitExceeded': return 'ContextLimitExceeded';
    default: return 'Failed';
  }
}

/** Starts a run and waits for it. */
export async function runAndWait(client, request, wait = {}) {
  const started = await startRun(client, request);
  const result = await waitForRun(client, started.runId, wait);
  return { ...started, ...result };
}

// ---- reading events ------------------------------------------------------------------------------------------

/** Events of the run itself (not the ones projected from delegated child runs). */
export const rootEvents = (events, runId) => events.filter((event) => !event.sourceRunId || event.sourceRunId === (runId ?? event.runId));

export function outputText(events, runId) {
  return rootEvents(events, runId)
    .filter((event) => event.type === 'OutputDeltaProduced')
    .map((event) => (typeof event.data === 'string' ? event.data : (event.message ?? '')))
    .join('');
}

export function toolCalls(events) {
  const calls = new Map();
  for (const event of events) {
    const id = event.data?.toolCallId;
    if (!id) continue;
    if (event.type === 'ToolCallStarted') {
      calls.set(id, { id, name: event.data.toolName, args: event.data.arguments, annotation: event.data.annotation, annotationText: event.data.annotationText, runId: event.runId, startedAt: event.timestamp, sequence: event.sequence });
    } else if (event.type === 'ToolCallCompleted') {
      const call = calls.get(id) ?? { id, name: event.data.toolName };
      Object.assign(call, { result: event.data.result, isError: event.data.isError, errorCode: event.data.errorCode, completedAnnotation: event.data.annotation, completedAnnotationText: event.data.annotationText, completedAt: event.timestamp });
      calls.set(id, call);
    }
  }
  return [...calls.values()];
}

/** Sums UsageRecorded over the run tree: { input, output, total, cost, priced, unpriced, records }. */
// The run events come camelCase from the stream and PascalCase from the polled events endpoint: read either.
export const pick = (object, name) => object?.[name] ?? object?.[name[0].toUpperCase() + name.slice(1)];

/** One level of keys with a lower-case first letter, whatever case the host sent. */
export const camelKeys = (object) => Object.fromEntries(Object.entries(object ?? {}).map(([key, value]) => [key[0].toLowerCase() + key.slice(1), value]));

export function usageOf(events) {
  const sum = { input: 0, output: 0, total: 0, cost: 0, priced: 0, unpriced: 0, records: 0 };
  for (const event of events) {
    const tokens = event.type === 'UsageRecorded' ? pick(event.data, 'tokens') : null;
    if (!tokens) continue;
    sum.records++;
    sum.input += pick(tokens, 'inputTokens') ?? 0;
    sum.output += pick(tokens, 'outputTokens') ?? 0;
    sum.total += pick(tokens, 'totalTokens') ?? 0;
    const cost = pick(event.data, 'estimatedCost');
    if (cost == null) sum.unpriced++;
    else {
      sum.priced++;
      sum.cost += Number(cost);
    }
  }
  return sum;
}

export const eventsOfType = (events, type) => events.filter((event) => event.type === type);

/** The message of the terminal failure, for a report. */
export function failureText(result) {
  const terminal = result.terminal;
  if (!terminal) return result.timedOut ? 'the run did not finish in time' : 'no terminal event';
  return `${terminal.type}: ${terminal.message ?? ''}`.trim();
}

/** Writes a text file into the session workspace by uploading it through the file route; returns the fileContents entry. */
export async function uploadFile(client, fileName, text, contentType = 'text/plain') {
  const form = new FormData();
  form.append('file', new Blob([text], { type: contentType }), fileName);
  const response = await client.request('POST', '/api/FileUpload/parse', { form, expect: 200 });
  const info = response.json;
  return { entry: { fileName: info.fileName, fileId: info.fileId, contentType: info.contentType, sizeBytes: info.sizeBytes, lineCount: info.lineCount }, info };
}

export { errorMessage };
