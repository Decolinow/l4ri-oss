import { describe, expect, it } from 'vitest';
import { reconstructHistory, type RawHistoryMessage } from '../../../../dist/features/chat/reconstructHistory.js';
import { messageContainsRunEvent, reduceRunEvent } from '../../../../dist/features/chat/runEventReducer.js';
import { reduceTraceEvent, createEmptyTrace } from '../../../../dist/features/trace/traceProjection.js';
import { normalizeAgentRunEvent } from '../../../../dist/utils/normalizeRunEvent.js';
import type { AgentRunEvent, ChatMessage, ChatTimelineItem } from '../../../../dist/types/index.js';
// Recorded from the API host by CoreApiUserQuestionJourneyTests, which fails when the host stops sending exactly this.
import answered from './userQuestionWire/answered.json';
import delegated from './userQuestionWire/delegated.json';
import delegatedSuperseded from './userQuestionWire/delegatedSuperseded.json';
import dismissed from './userQuestionWire/dismissed.json';
import superseded from './userQuestionWire/superseded.json';

const events = (payloads: unknown[]) => payloads.map((payload) => normalizeAgentRunEvent(payload)!);
const load = (history: unknown[], replayed: unknown[]) =>
  reconstructHistory(history as RawHistoryMessage[], replayed as AgentRunEvent[]);
const items = (messages: ChatMessage[], kind: ChatTimelineItem['kind']) =>
  messages.flatMap((message) => (message.timeline ?? []).filter((item) => item.kind === kind));
const questionOf = (messages: ChatMessage[]) => {
  const found = items(messages, 'question');
  expect(found).toHaveLength(1);
  return found[0].question!;
};
const assistantOf = (history: unknown[], replayed: unknown[]) =>
  load(history, replayed).find((message) => message.role === 'assistant')!;

const chosen = [{ selected: ['16:9'], other: null }, { selected: ['Music'], other: '<b>a logo</b>' }];

describe('the question payloads of the API host', () => {
  it('shows the waiting question of a reloaded conversation', () => {
    const question = questionOf(load(answered.pendingHistory, answered.pendingHistoryEvents));

    expect(question).toMatchObject({ toolCallId: 'ask-1', status: 'pending', askedSequence: 4, expiresAt: '2999-01-01T00:00:00+00:00' });
    expect(question.questions).toEqual([
      {
        header: 'Format',
        question: 'Which format should the video use?',
        multiSelect: false,
        options: [
          { label: '9:16 (Recommended)', description: 'Vertical, for Reels and Shorts.' },
          { label: '16:9', description: 'Landscape.' },
        ],
      },
      {
        header: 'Extras',
        question: 'Which extras do you want?',
        multiSelect: true,
        options: [{ label: 'Captions', description: undefined }, { label: 'Music', description: undefined }],
      },
    ]);
  });

  it('shows the same answered card live and after a reload', () => {
    const live = events(answered.liveEvents).reduce(reduceRunEvent, assistantOf(answered.pendingHistory, []));
    const reloaded = load(answered.history, answered.historyEvents);

    expect(questionOf([live])).toMatchObject({ status: 'answered', answers: chosen });
    expect(questionOf(reloaded)).toMatchObject({ status: 'answered', answers: chosen });
    expect(reloaded.flatMap((message) => message.toolCalls ?? [])).toEqual([]);
  });

  it('sends the events of a reloaded run to the reply, never to the prompt that started it', () => {
    const reloaded = load(answered.pendingHistory, answered.pendingHistoryEvents);
    expect(reloaded.find((message) => message.role === 'user')?.runId).toBeDefined();

    for (const event of events(answered.liveEvents)) {
      const target = reloaded.find((message) => messageContainsRunEvent(message, event));
      expect(target?.role).toBe('assistant');
    }
  });

  it('shows a skipped question after a reload', () => {
    const question = questionOf(load(dismissed.history, dismissed.historyEvents));

    expect(question.status).toBe('dismissed');
    expect(question.answers).toBeUndefined();
  });

  it('brings the followed card up to date with the run a new message replaced', () => {
    const followed = events(superseded.historyEvents.slice(0, 4)).reduce(reduceRunEvent, assistantOf(superseded.history.slice(0, 2), []));
    const caughtUp = events(superseded.eventsAfterQuestion).reduce(reduceRunEvent, followed);

    expect(questionOf([followed]).status).toBe('pending');
    expect(questionOf([caughtUp]).status).toBe('dismissed');
    expect(questionOf(load(superseded.history, superseded.historyEvents)).status).toBe('dismissed');
  });

  it('keeps the delegation open while its specialist waits, and completes it once answered', () => {
    const waiting = load(delegated.pendingHistory, delegated.pendingHistoryEvents);

    expect(questionOf(waiting)).toMatchObject({ status: 'pending', agentName: 'VideoEditor', askedSequence: 8 });
    expect(items(waiting, 'delegation').map((item) => item.status)).toEqual(['running']);
    expect(waiting.flatMap((message) => message.toolCalls ?? []).map((call) => call.status)).toEqual(['executing']);

    for (const done of [
      [events(delegated.liveEvents).reduce(reduceRunEvent, assistantOf(delegated.pendingHistory, []))],
      load(delegated.history, delegated.historyEvents),
    ]) {
      expect(questionOf(done)).toMatchObject({ status: 'answered', answers: chosen });
      expect(items(done, 'delegation').map((item) => item.status)).toEqual(['completed']);
      expect(done.flatMap((message) => message.toolCalls ?? []).map((call) => call.status)).toEqual(['completed']);
    }
  });

  it('closes the delegation of a specialist whose question a new message replaced', () => {
    const replaced = load(delegatedSuperseded.history, delegatedSuperseded.historyEvents);

    expect(questionOf(replaced).status).toBe('dismissed');
    expect(items(replaced, 'delegation').map((item) => item.status)).toEqual(['failed']);
  });

  it('keeps the trace waiting while the specialist waits', () => {
    const trace = events(delegated.pendingRunEvents).reduce(reduceTraceEvent, createEmptyTrace('run'));

    expect(trace.state).toBe('awaiting-input');
    expect(trace.steps.at(-1)).toMatchObject({ title: 'Delegation paused', outcome: 'awaiting-input' });
  });
});
