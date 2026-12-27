import { AgentRunEventType, type AgentRunEvent } from '../../../../dist/types/index.js';

export const questions = [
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
    options: [{ label: 'Captions' }, { label: 'Music' }],
  },
];

export const answerResult = {
  status: 'answered',
  answers: [
    { header: 'Format', selected: ['16:9'], other: null },
    { header: 'Extras', selected: ['Music'], other: '<b>a logo</b>' },
  ],
};

const at = '2026-12-13T10:00:00Z';

export const runEvent = (sequence: number, type: AgentRunEventType, data?: unknown, extra: Partial<AgentRunEvent> = {}): AgentRunEvent => ({
  eventId: `${extra.sourceRunId ?? 'run-1'}-${sequence}`,
  type,
  sequence,
  data,
  message: '',
  timestamp: at,
  runId: 'run-1',
  tenantId: 'default',
  ...extra,
});

export const started = (sequence: number, extra?: Partial<AgentRunEvent>) =>
  runEvent(sequence, AgentRunEventType.ToolCallStarted, { toolCallId: 'ask-1', toolName: 'ask_user_question', arguments: { questions } }, extra);

export const asked = (sequence: number, extra?: Partial<AgentRunEvent>, expiresAt = '2999-01-01T00:00:00Z') =>
  runEvent(sequence, AgentRunEventType.UserQuestionAsked, { toolCallId: 'ask-1', questions, expiresAt }, extra);

export const answered = (sequence: number, status = 'answered', extra?: Partial<AgentRunEvent>) =>
  runEvent(sequence, AgentRunEventType.UserQuestionAnswered, { toolCallId: 'ask-1', status }, extra);

export const completedCall = (sequence: number, result: unknown, extra?: Partial<AgentRunEvent>) =>
  runEvent(sequence, AgentRunEventType.ToolCallCompleted, { toolCallId: 'ask-1', toolName: 'ask_user_question', result }, extra);
