import { describe, expect, it } from 'vitest';
import { AgentRunEventType } from '../../types';
import { localizeTraceDetail } from './TraceEventRow';
import { withoutContextTags } from './traceProjection';

const line = (detail: string) => localizeTraceDetail({ type: AgentRunEventType.AgentStarted, detail });

describe('lines the runtime writes about a run', () => {
  it('are all known, so each can be said in the reader language', () => {
    expect(line('Resuming run after approval.')).toBe('Resuming the run after the approval.');
    expect(line("Skill 'chat-media.story-video' activated.")).toBe('Skill activated: chat-media.story-video');
  });
});

describe('the message that started a run', () => {
  it('is shown without the markers written for the model', () => {
    expect(withoutContextTags('<ORIGINAL_USER_REQUEST_CONTEXT>\nmake a video\n</ORIGINAL_USER_REQUEST_CONTEXT>')).toBe('make a video');
    expect(withoutContextTags('use <b> here')).toBe('use <b> here');
  });
});

describe('cost of a usage line', () => {
  const usage = { type: AgentRunEventType.UsageRecorded, detail: 'Input: 4 | Est. Cost: 0.002208 USD' };

  it('is shown in reais when there is a rate for the dollar', () => {
    expect(localizeTraceDetail(usage, 5)).toMatch(/R\$\s?0[.,]01104/);
    expect(localizeTraceDetail(usage, 5)).not.toContain('US$');
  });

  it('stays in dollars without a rate', () => {
    expect(localizeTraceDetail(usage, null)).toMatch(/\$\s?0[.,]002208/);
  });
});

