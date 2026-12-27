import { describe, expect, it } from 'vitest';
import {
  applyMediaJobProgress,
  hasActiveJob,
  isStalled,
  markStalled,
  nextStallAt,
  parseHistoryMessage,
  parseMediaJobProgress,
  parseSessionChannelEvent,
  reconcileWithSnapshot,
  removeJob,
  stampReport,
} from '../../../../../dist/features/chat/media/jobProgress.js';
import { defaultMediaJobLabels, resolveJobLabels } from '../../../../../dist/features/chat/media/jobLabels.js';

const report = (overrides: Record<string, unknown> = {}) => ({
  jobId: 'job-1', stage: 'voice', percent: 10, message: 'm', state: 'running', revision: 1, at: '2026-12-12T10:00:00Z', ...overrides,
});

describe('parseMediaJobProgress', () => {
  it('reads a report and clamps the percent', () => {
    expect(parseMediaJobProgress(report({ percent: 140 }))).toEqual({ jobId: 'job-1', stage: 'voice', percent: 100, message: 'm', state: 'running', revision: 1, at: Date.parse('2026-12-12T10:00:00Z') });
    expect(parseMediaJobProgress(report({ percent: undefined, message: undefined, at: undefined }))).toEqual({ jobId: 'job-1', stage: 'voice', state: 'running', revision: 1 });
  });

  it('treats an unknown state as running and drops a report that cannot be shown', () => {
    expect(parseMediaJobProgress(report({ state: 'weird' }))?.state).toBe('running');
    expect(parseMediaJobProgress(report({ jobId: '' }))).toBeNull();
    expect(parseMediaJobProgress(report({ stage: undefined }))).toBeNull();
    expect(parseMediaJobProgress(report({ revision: 'x' }))).toBeNull();
    expect(parseMediaJobProgress(null)).toBeNull();
    expect(parseMediaJobProgress([report()])).toBeNull();
  });

  it('reads PascalCase names too', () => {
    expect(parseMediaJobProgress({ JobId: 'j', Stage: 's', Revision: 3, State: 'failed' })).toEqual({ jobId: 'j', stage: 's', revision: 3, state: 'failed' });
  });
});

describe('applyMediaJobProgress', () => {
  it('keeps the highest revision per job and ignores a late older report', () => {
    let jobs = applyMediaJobProgress([], parseMediaJobProgress(report({ revision: 5, stage: 'lipsync' }))!);
    jobs = applyMediaJobProgress(jobs, parseMediaJobProgress(report({ revision: 4, stage: 'voice' }))!);
    expect(jobs).toHaveLength(1);
    expect(jobs[0].stage).toBe('lipsync');
    jobs = applyMediaJobProgress(jobs, parseMediaJobProgress(report({ revision: 5, stage: 'again' }))!);
    expect(jobs[0].stage).toBe('lipsync');
    jobs = applyMediaJobProgress(jobs, parseMediaJobProgress(report({ revision: 6, stage: 'compose' }))!);
    expect(jobs[0].stage).toBe('compose');
  });

  it('tracks several jobs and removes a succeeded one', () => {
    let jobs = applyMediaJobProgress([], parseMediaJobProgress(report())!);
    jobs = applyMediaJobProgress(jobs, parseMediaJobProgress(report({ jobId: 'job-2', revision: 2 }))!);
    expect(jobs.map((job) => job.jobId)).toEqual(['job-1', 'job-2']);
    jobs = applyMediaJobProgress(jobs, parseMediaJobProgress(report({ revision: 9, state: 'succeeded' }))!);
    expect(jobs.map((job) => job.jobId)).toEqual(['job-2']);
  });

  it('keeps a failed job until it is removed, and only a running job is active', () => {
    const jobs = applyMediaJobProgress([], parseMediaJobProgress(report({ state: 'failed' }))!);
    expect(jobs).toHaveLength(1);
    expect(hasActiveJob(jobs)).toBe(false);
    expect(hasActiveJob(applyMediaJobProgress(jobs, parseMediaJobProgress(report({ jobId: 'b', state: 'running' }))!))).toBe(true);
    expect(removeJob(jobs, 'job-1')).toEqual([]);
    expect(removeJob(jobs, 'nope')).toBe(jobs);
  });
});

describe('parseHistoryMessage and parseSessionChannelEvent', () => {
  const message = { id: 'm1', role: 'assistant', content: 'done', createdAt: '2026-12-12T10:00:00Z', runId: null, sequence: 7, correlationId: 'job-1', mediaParts: [{ mediaId: 'x' }] };

  it('reads a message with its cursor and correlation id', () => {
    expect(parseHistoryMessage(message)).toMatchObject({ id: 'm1', role: 'assistant', content: 'done', sequence: 7, correlationId: 'job-1' });
    expect(parseHistoryMessage({ ...message, runId: null })).not.toHaveProperty('runId');
  });

  it('drops a message without an id, a usable role or a sequence', () => {
    expect(parseHistoryMessage({ ...message, id: '' })).toBeNull();
    expect(parseHistoryMessage({ ...message, role: 'system' })).toBeNull();
    expect(parseHistoryMessage({ ...message, sequence: undefined })).toBeNull();
  });

  it('reads both event types and ignores anything else', () => {
    expect(parseSessionChannelEvent({ type: 'MessageAppended', sessionId: 's', message })).toMatchObject({ type: 'MessageAppended' });
    expect(parseSessionChannelEvent({ type: 'MediaJobProgress', sessionId: 's', progress: report() })).toMatchObject({ type: 'MediaJobProgress' });
    expect(parseSessionChannelEvent({ type: 'MessageAppended', message: null })).toBeNull();
    expect(parseSessionChannelEvent({ type: 'Other' })).toBeNull();
    expect(parseSessionChannelEvent('x')).toBeNull();
  });
});

describe('job labels', () => {
  it('has English defaults and merges stage names one by one', () => {
    expect(defaultMediaJobLabels.stages.lipsync).toBe('Animating the video');
    const merged = resolveJobLabels({ dismiss: 'Fechar', stages: { voice: 'Gerando a voz' } }, { failed: 'Falhou.' });
    expect(merged.dismiss).toBe('Fechar');
    expect(merged.failed).toBe('Falhou.');
    expect(merged.stages.voice).toBe('Gerando a voz');
    expect(merged.stages.lipsync).toBe('Animating the video');
    expect(defaultMediaJobLabels.stages.voice).toBe('Creating the voice');
  });
});

describe('stalled jobs', () => {
  const MINUTE = 60_000;
  const window = 15 * MINUTE;
  const running = (overrides: Record<string, unknown> = {}) => stampReport(parseMediaJobProgress(report(overrides))!, Date.parse('2026-12-12T10:00:00Z'));

  it('counts a report from the time the server published it, never later than it was received', () => {
    const published = Date.parse('2026-12-12T10:00:00Z');
    expect(stampReport(parseMediaJobProgress(report())!, published + 5 * MINUTE).reportedAt).toBe(published);
    expect(stampReport(parseMediaJobProgress(report())!, published - 5 * MINUTE).reportedAt).toBe(published - 5 * MINUTE);
    expect(stampReport(parseMediaJobProgress(report({ at: undefined }))!, published).reportedAt).toBe(published);
  });

  it('stalls only a running job past the window, and a window of zero never stalls', () => {
    const job = running();
    const start = job.reportedAt!;
    expect(isStalled(job, start + window - 1, window)).toBe(false);
    expect(isStalled(job, start + window, window)).toBe(true);
    expect(isStalled(job, start + 10 * window, 0)).toBe(false);
    expect(isStalled(job, start + 10 * window, Number.POSITIVE_INFINITY)).toBe(false);
    expect(isStalled({ ...job, state: 'failed' }, start + 10 * window, window)).toBe(false);
  });

  it('marks and clears the stalled flag, keeping the array when nothing changes', () => {
    const jobs = [running()];
    const start = jobs[0].reportedAt!;
    expect(markStalled(jobs, start + MINUTE, window)).toBe(jobs);
    const stalled = markStalled(jobs, start + window, window);
    expect(stalled[0].stalled).toBe(true);
    expect(hasActiveJob(stalled)).toBe(false);
    expect(markStalled(stalled, start + window + 1, window)).toBe(stalled);
    const revived = markStalled(applyMediaJobProgress(stalled, { ...running({ revision: 2 }), reportedAt: start + window }), start + window, window);
    expect(revived[0].stalled).toBeUndefined();
    expect(hasActiveJob(revived)).toBe(true);
  });

  it('says when the next running job will stall', () => {
    const early = running({ jobId: 'a' });
    const late = { ...running({ jobId: 'b' }), reportedAt: early.reportedAt! + 3 * MINUTE };
    const done = { ...running({ jobId: 'c', state: 'failed' }) };
    expect(nextStallAt([late, early, done], early.reportedAt!, window)).toBe(early.reportedAt! + window);
    expect(nextStallAt([late, early], early.reportedAt! + window, window)).toBe(late.reportedAt! + window);
    expect(nextStallAt([done], early.reportedAt!, window)).toBeNull();
    expect(nextStallAt([early], early.reportedAt!, 0)).toBeNull();
  });

  it('reconciles the held jobs with a snapshot by revision and leaves the jobs it does not mention', () => {
    const held = [running({ jobId: 'a', revision: 2 }), running({ jobId: 'b', revision: 2 }), running({ jobId: 'c', revision: 2 })];
    const snapshot = [
      running({ jobId: 'b', revision: 7, state: 'succeeded' }),
      running({ jobId: 'a', revision: 1, stage: 'older' }),
      running({ jobId: 'd', revision: 3 }),
    ];
    const merged = reconcileWithSnapshot(held, snapshot);
    expect(merged.map((job) => `${job.jobId}:${job.revision}`).sort()).toEqual(['a:2', 'c:2', 'd:3']);
  });
});
