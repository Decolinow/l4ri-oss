import type { ChatTimelineItem, ToolCall } from '../../types';
import type { ChatDisplayEntry } from './AgentActionGroupView';
import { isQuestionOpen } from './userQuestions';
import { msg } from '../../i18n';

/** What a run is stopped on: something only the person can give. */
export type RunWait = 'pending_approval' | 'awaiting_input';

export const RUN_WAIT_LABELS: Readonly<Record<RunWait, string>> = {
  pending_approval: msg('Needs approval'),
  awaiting_input: msg('Waiting for your answer'),
};

/** The runs, root or delegated, with a question that can still be answered. */
export const findAskingRunIds = (timeline: readonly ChatTimelineItem[]): ReadonlySet<string> => new Set(
  timeline.flatMap((item) => (
    item.kind === 'question' && item.question && isQuestionOpen(item.question) ? [item.question.runId] : []
  )),
);

/** What the run behind a whole message is stopped on. An approval comes first: it holds the composer. */
export function findRunWait(toolCalls: readonly ToolCall[], askingRunIds: ReadonlySet<string>): RunWait | undefined {
  if (toolCalls.some((tool) => tool.status === 'pending_approval')) return 'pending_approval';
  return askingRunIds.size ? 'awaiting_input' : undefined;
}

const hasAsked = (item: ChatTimelineItem, askingRunIds: ReadonlySet<string>): boolean =>
  (item.runId !== undefined && askingRunIds.has(item.runId))
  || (item.children ?? []).some((child) => child.kind === 'delegation' && hasAsked(child, askingRunIds));

const hasPendingApproval = (item: ChatTimelineItem, toolCalls: readonly ToolCall[]): boolean =>
  (item.children ?? []).some((child) => {
    if (child.kind === 'delegation') return child.status === 'running' && hasPendingApproval(child, toolCalls);
    return child.kind === 'tool'
      && toolCalls.some((tool) => tool.id === child.toolCallId && tool.status === 'pending_approval');
  });

/** What an unfinished delegation, or a specialist under it, is stopped on. */
export function findDelegationWait(
  item: ChatTimelineItem,
  toolCalls: readonly ToolCall[],
  askingRunIds: ReadonlySet<string>,
): RunWait | undefined {
  if (item.status !== 'running') return undefined;
  if (hasPendingApproval(item, toolCalls)) return 'pending_approval';
  return hasAsked(item, askingRunIds) ? 'awaiting_input' : undefined;
}

/**
 * The action groups that stand for an open question: the ones holding the specialist that asked, or, when the agent itself
 * asked, the latest group before the question card.
 */
export function findGroupsAwaitingAnswer(entries: readonly ChatDisplayEntry[]): ReadonlySet<string> {
  const groups = entries.flatMap((entry) => (entry.kind === 'action-group' ? [entry] : []));
  const waiting = new Set<string>();
  let latestGroupId: string | undefined;

  for (const entry of entries) {
    if (entry.kind === 'action-group') {
      latestGroupId = entry.id;
      continue;
    }
    const { question } = entry.item;
    if (entry.item.kind !== 'question' || !question || !isQuestionOpen(question)) continue;

    const asked = new Set([question.runId]);
    const asking = groups.filter((group) => group.items.some((item) => item.kind === 'delegation' && hasAsked(item, asked)));
    if (asking.length) asking.forEach((group) => waiting.add(group.id));
    else if (latestGroupId) waiting.add(latestGroupId);
  }

  return waiting;
}
