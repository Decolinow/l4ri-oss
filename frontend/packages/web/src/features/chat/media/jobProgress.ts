import type { RawHistoryMessage } from '../reconstructHistory';

/** `running` is a job in progress; the other three end it. A `succeeded` job is followed by the message that carries the result. */
export type MediaJobState = 'running' | 'succeeded' | 'failed' | 'canceled';

const jobStates: readonly MediaJobState[] = ['running', 'succeeded', 'failed', 'canceled'];

/** One progress report of a long job, as the session channel delivers it. Small by design: never bytes. */
export interface MediaJobProgress {
  jobId: string;
  /** The phase in the host's words (for example `voice` or `lipsync`); shown as sent unless a label is set for it. */
  stage: string;
  /** 0 to 100 when the host knows it; the card shows an indeterminate bar otherwise. */
  percent?: number;
  message?: string;
  state: MediaJobState;
  /** Strictly increasing per job; a report with a lower revision than the one shown is ignored. */
  revision: number;
  /** When the host published the report, in epoch milliseconds, as the server stamped it (`at` on the wire). */
  at?: number;
  /**
   * When the report counts from for the stalled rule, in epoch milliseconds: the time it was published, but never later than the moment this
   * screen received it, so a client clock that runs behind the server cannot keep a dead job alive. Set by `stampReport`.
   */
  reportedAt?: number;
  /** True when a running job has not reported for the stall window. A newer report clears it. Set by `markStalled`. */
  stalled?: boolean;
}

/** How long a running job may go without a report before the card shows it as stalled: 15 minutes (the server forgets an idle job after 30). */
export const JOB_STALL_AFTER_MS = 15 * 60 * 1000;

/** A run that started on the open conversation, from this screen or another one. */
export interface StartedRun {
  runId: string;
  /** What the person sent, clipped to a preview. */
  input: string;
}

/** What the session channel delivers, after validation. */
export type SessionChannelEvent =
  | { type: 'MessageAppended'; message: RawHistoryMessage & { sequence: number } }
  | { type: 'MediaJobProgress'; progress: MediaJobProgress }
  | { type: 'RunStarted'; run: StartedRun };

function pick(raw: Record<string, unknown>, name: string): unknown {
  return raw[name] ?? raw[name.charAt(0).toUpperCase() + name.slice(1)];
}

function asString(value: unknown): string | undefined {
  return typeof value === 'string' && value.trim() ? value : undefined;
}

function asNumber(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

/** A time as epoch milliseconds: an ISO 8601 string or a number. Anything else is undefined. */
function asTime(value: unknown): number | undefined {
  if (typeof value === 'number' && Number.isFinite(value)) return value;
  if (typeof value !== 'string') return undefined;
  const parsed = Date.parse(value);
  return Number.isNaN(parsed) ? undefined : parsed;
}

/** Reads a progress report; anything unusable (no job id, no stage, a non-numeric revision) gives null instead of an error. */
export function parseMediaJobProgress(raw: unknown): MediaJobProgress | null {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const source = raw as Record<string, unknown>;
  const jobId = asString(pick(source, 'jobId'));
  const stage = asString(pick(source, 'stage'));
  const revision = asNumber(pick(source, 'revision'));
  if (!jobId || !stage || revision === undefined) return null;
  const state = pick(source, 'state');
  const percent = asNumber(pick(source, 'percent'));
  const message = asString(pick(source, 'message'));
  const at = asTime(pick(source, 'at'));
  return {
    jobId,
    stage,
    revision,
    state: jobStates.includes(state as MediaJobState) ? (state as MediaJobState) : 'running',
    ...(percent !== undefined ? { percent: Math.min(100, Math.max(0, percent)) } : {}),
    ...(message ? { message } : {}),
    ...(at !== undefined ? { at } : {}),
  };
}

/** Reads one message the way `GET .../history` and the channel send it. A message with no id, role or sequence is dropped. */
export function parseHistoryMessage(raw: unknown): (RawHistoryMessage & { sequence: number }) | null {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const source = raw as Record<string, unknown>;
  const id = asString(pick(source, 'id'));
  const role = pick(source, 'role');
  const sequence = asNumber(pick(source, 'sequence'));
  if (!id || (role !== 'assistant' && role !== 'user') || sequence === undefined) return null;
  const correlationId = asString(pick(source, 'correlationId'));
  const runId = asString(pick(source, 'runId'));
  const createdAt = asString(pick(source, 'createdAt')) ?? new Date().toISOString();
  return {
    id,
    role,
    content: typeof source.content === 'string' ? source.content : '',
    createdAt,
    sequence,
    mediaParts: pick(source, 'mediaParts'),
    ...(runId ? { runId } : {}),
    ...(correlationId ? { correlationId } : {}),
  };
}

/** Reads the run of a `RunStarted` event or of `GET .../active-run`; null without a run id. */
export function parseStartedRun(raw: unknown): StartedRun | null {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const source = raw as Record<string, unknown>;
  const runId = asString(pick(source, 'runId'));
  return runId ? { runId, input: asString(pick(source, 'input')) ?? '' } : null;
}

/** Reads the payload of `OnSessionEvent`; an unknown type or an unusable body gives null. */
export function parseSessionChannelEvent(payload: unknown): SessionChannelEvent | null {
  if (!payload || typeof payload !== 'object' || Array.isArray(payload)) return null;
  const source = payload as Record<string, unknown>;
  const type = pick(source, 'type');
  if (type === 'MessageAppended') {
    const message = parseHistoryMessage(pick(source, 'message'));
    return message ? { type, message } : null;
  }
  if (type === 'RunStarted') {
    const run = parseStartedRun(pick(source, 'run'));
    return run ? { type, run } : null;
  }
  if (type === 'MediaJobProgress') {
    const progress = parseMediaJobProgress(pick(source, 'progress'));
    return progress ? { type, progress } : null;
  }
  return null;
}

/**
 * Applies a report to the jobs the chat shows. An older revision than the one held is ignored (reports can arrive late or twice); a
 * `succeeded` report removes the job, because the message with the result follows and the card has nothing left to say. A `failed` or
 * `canceled` report stays, so the person sees why nothing arrived, until they dismiss it.
 */
export function applyMediaJobProgress(jobs: readonly MediaJobProgress[], update: MediaJobProgress): MediaJobProgress[] {
  const current = jobs.find((job) => job.jobId === update.jobId);
  if (current && current.revision >= update.revision) return jobs as MediaJobProgress[];
  const others = jobs.filter((job) => job.jobId !== update.jobId);
  return update.state === 'succeeded' ? others : [...others, update];
}

/**
 * Marks the report as received at `receivedAt`: its `reportedAt` is the time the server published it, or the receipt time when the server
 * sent none, and never later than the receipt time. A report replayed from a snapshot after a reconnect therefore keeps its true age.
 */
export function stampReport(progress: MediaJobProgress, receivedAt: number): MediaJobProgress {
  return { ...progress, reportedAt: Math.min(progress.at ?? receivedAt, receivedAt) };
}

/** Whether a running job has gone `stallAfterMs` without a report. A window of zero, a negative one or a non-finite one never stalls a job. */
export function isStalled(job: MediaJobProgress, now: number, stallAfterMs: number): boolean {
  return job.state === 'running'
    && Number.isFinite(stallAfterMs) && stallAfterMs > 0
    && job.reportedAt !== undefined && now - job.reportedAt >= stallAfterMs;
}

/** Sets `stalled` on the running jobs that are past the window and clears it on the others; returns the same array when nothing changes. */
export function markStalled(jobs: readonly MediaJobProgress[], now: number, stallAfterMs: number): MediaJobProgress[] {
  let changed = false;
  const marked = jobs.map((job) => {
    const stalled = isStalled(job, now, stallAfterMs);
    if (stalled === (job.stalled === true)) return job;
    changed = true;
    const next = { ...job };
    if (stalled) next.stalled = true;
    else delete next.stalled;
    return next;
  });
  return changed ? marked : (jobs as MediaJobProgress[]);
}

/** The moment the next running job that is not stalled yet becomes stalled, in epoch milliseconds; null when none will. */
export function nextStallAt(jobs: readonly MediaJobProgress[], now: number, stallAfterMs: number): number | null {
  if (!Number.isFinite(stallAfterMs) || stallAfterMs <= 0) return null;
  let next: number | null = null;
  for (const job of jobs) {
    if (job.state !== 'running' || job.reportedAt === undefined || isStalled(job, now, stallAfterMs)) continue;
    const at = job.reportedAt + stallAfterMs;
    if (next === null || at < next) next = at;
  }
  return next;
}

/**
 * Brings the jobs of this screen up to date with the snapshot a (re)subscription replays, which is the view of the replica it reached:
 * each report is applied by its revision (a newer one wins, an older or equal one is ignored, a `succeeded` one removes the card). A running
 * job the snapshot does not mention is kept as it is: another replica may simply not know it, and its own report time decides when it stalls.
 */
export function reconcileWithSnapshot(jobs: readonly MediaJobProgress[], snapshot: readonly MediaJobProgress[]): MediaJobProgress[] {
  return [...snapshot]
    .sort((left, right) => left.revision - right.revision)
    .reduce<MediaJobProgress[]>((current, report) => applyMediaJobProgress(current, report), jobs as MediaJobProgress[]);
}

/** Whether any job is still running and has reported within the stall window: the polling fallback runs only then. */
export function hasActiveJob(jobs: readonly MediaJobProgress[]): boolean {
  return jobs.some((job) => job.state === 'running' && !job.stalled);
}

/** Drops the card of the job a delivered message answers (the message's `correlationId` is the job id). */
export function removeJob(jobs: readonly MediaJobProgress[], jobId: string): MediaJobProgress[] {
  return jobs.some((job) => job.jobId === jobId) ? jobs.filter((job) => job.jobId !== jobId) : (jobs as MediaJobProgress[]);
}
