import type {
  ChatMessage,
  ChatTimelineItem,
  UserQuestion,
  UserQuestionAnswer,
  UserQuestionState,
  UserQuestionStatus,
} from '../../types/chat';

/** The longest free answer the server accepts for one question. */
export const OTHER_ANSWER_MAX_LENGTH = 2000;

type Loose = Record<string, unknown>;

const asRecord = (value: unknown): Loose | undefined =>
  value && typeof value === 'object' && !Array.isArray(value) ? value as Loose : undefined;

/** Stored history of a nested object can come back with a capital first letter, so both spellings are read. */
const read = (record: Loose, key: string): unknown => record[key] ?? record[key[0].toUpperCase() + key.slice(1)];

const text = (value: unknown): string => (typeof value === 'string' ? value : '');

export function parseUserQuestions(value: unknown): UserQuestion[] {
  if (!Array.isArray(value)) return [];
  return value.flatMap((entry) => {
    const record = asRecord(entry);
    if (!record) return [];
    const options = read(record, 'options');
    return [{
      header: text(read(record, 'header')),
      question: text(read(record, 'question')),
      multiSelect: read(record, 'multiSelect') === true,
      options: (Array.isArray(options) ? options : []).flatMap((option) => {
        const candidate = asRecord(option);
        const label = candidate ? text(read(candidate, 'label')) : '';
        if (!candidate || !label) return [];
        const preview = text(read(candidate, 'preview'));
        return [{ label, description: text(read(candidate, 'description')) || undefined, ...(preview ? { preview } : {}) }];
      }),
    }];
  });
}

const CLOSING_STATUSES = new Set<UserQuestionStatus>(['answered', 'dismissed', 'expired']);

export const parseQuestionStatus = (value: unknown): UserQuestionStatus | undefined => {
  const status = text(value).toLowerCase() as UserQuestionStatus;
  return CLOSING_STATUSES.has(status) ? status : undefined;
};

/** The tool result the model reads: `{ status, answers: [{ header, selected, other }] }`, as an object or as its JSON text. */
export function parseQuestionOutcome(result: unknown): { status?: UserQuestionStatus; answers?: UserQuestionAnswer[] } {
  let value = result;
  if (typeof value === 'string') {
    try {
      value = JSON.parse(value) as unknown;
    } catch {
      return {};
    }
  }
  const record = asRecord(value);
  if (!record) return {};
  const answers = read(record, 'answers');
  return {
    status: parseQuestionStatus(read(record, 'status')),
    answers: Array.isArray(answers) && answers.length > 0
      ? answers.map((entry) => {
        const answer = asRecord(entry) ?? {};
        const selected = read(answer, 'selected');
        return {
          selected: Array.isArray(selected) ? selected.filter((label): label is string => typeof label === 'string') : [],
          other: text(read(answer, 'other')) || null,
        };
      })
      : undefined,
  };
}

/** True while the question can still be answered. */
export function isQuestionOpen(question: UserQuestionState, now: number = Date.now()): boolean {
  if (question.status !== 'pending') return false;
  const expiresAt = question.expiresAt ? Date.parse(question.expiresAt) : Number.NaN;
  return !Number.isFinite(expiresAt) || expiresAt > now;
}

export interface PendingQuestion {
  messageId: string;
  /** The run that asked: the one the answer and dismiss routes are called with. */
  runId: string;
  /** The top-level run whose event stream carries what happens next. */
  rootRunId: string;
  toolCallId: string;
  timelineToolCallId: string;
  askedSequence: number;
}

/** The questions of the conversation that still wait for the person, oldest first. */
export function findPendingQuestions(messages: readonly ChatMessage[], now: number = Date.now()): PendingQuestion[] {
  return messages.flatMap((message) => (message.timeline ?? []).flatMap((item) => (
    item.kind === 'question' && item.question && isQuestionOpen(item.question, now)
      ? [{
        messageId: message.id,
        runId: item.question.runId,
        rootRunId: message.runId || item.question.runId,
        toolCallId: item.question.toolCallId,
        timelineToolCallId: item.toolCallId!,
        askedSequence: item.question.askedSequence,
      }]
      : []
  )));
}

/** Closes a pending question of a message (`timelineToolCallId` is the timeline key of the call). */
export function settleUserQuestion(
  message: ChatMessage,
  timelineToolCallId: string,
  status: UserQuestionStatus,
  answers?: UserQuestionAnswer[],
): ChatMessage {
  return updateQuestion(message, timelineToolCallId, (question) => {
    if (question.status === 'pending') return { ...question, status, answers };
    return question.status === status && !question.answers && answers ? { ...question, answers } : question;
  });
}

/** Applies a change to one question card; the message is returned unchanged when it has no such card. */
export function updateQuestion(
  message: ChatMessage,
  timelineToolCallId: string,
  update: (question: UserQuestionState) => UserQuestionState,
): ChatMessage {
  let changed = false;
  const timeline = (message.timeline ?? []).map((item): ChatTimelineItem => {
    if (item.kind !== 'question' || item.toolCallId !== timelineToolCallId || !item.question) return item;
    const question = update(item.question);
    if (question === item.question) return item;
    changed = true;
    return { ...item, question };
  });
  return changed ? { ...message, timeline } : message;
}
