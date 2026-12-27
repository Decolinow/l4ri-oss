import { AgentRunEventType } from '../../types';
import type { TraceStep } from '../../types/trace';
import { approvalDecisionOf, friendlyToolName } from './traceProjection';

/** An answer that opens by saying the thing was not done. Only the opening is read: a refusal is said first. */
const NOT_DONE_OPENING = /^(não,? (registrei|criei|fiz|consegui|apaguei|excluí|alterei|salvei|publiquei|enviei|executei|renomeei|cadastrei|agendei|atualizei|gerei|foi possível|posso|vou)|nada foi (feito|criado|registrado|alterado|apagado|enviado|publicado)|i (did not|didn't|could not|couldn't|was not able|was unable|am not able|am unable|cannot|can't|won't|will not)\b|i(’|')m (not able|unable)\b)/iu;

export function saysNotDone(answer: string): boolean {
  return NOT_DONE_OPENING.test(answer.replace(/^[\s>*_#`-]+/, '').replace(/[*_`]/g, ''));
}

const nameOf = (step: TraceStep): string => (typeof step.event.data?.toolName === 'string' ? step.event.data.toolName : '');

/** Whether an action of the run was denied, rejected or failed and never went through afterwards. */
export function hasUndoneAction(steps: readonly TraceStep[]): boolean {
  const names = new Map<string, string>();
  for (const step of steps) if (step.toolCallId && nameOf(step)) names.set(step.toolCallId, nameOf(step));
  const refused = new Set<string>();
  for (const step of [...steps].sort((a, b) => a.sequence - b.sequence)) {
    const name = nameOf(step) || (step.toolCallId ? names.get(step.toolCallId) ?? '' : '');
    const key = name || step.toolCallId || step.id;
    if (step.type === AgentRunEventType.ToolAuthorizationDenied
      || (step.type === AgentRunEventType.ApprovalDecided && approvalDecisionOf(step.event) === 'rejected')) refused.add(key);
    else if (step.type === AgentRunEventType.ToolCallCompleted) {
      // A failed read is a detour; only a call that waited for approval or was denied is known to be an action.
      if (!step.event.data?.isError) refused.delete(key);
    }
  }
  return refused.size > 0;
}

/** A completed run that did not do what was asked: it must not read as a success. */
export function isNotDone(steps: readonly TraceStep[], answer: string | undefined): boolean {
  return hasUndoneAction(steps) || (answer !== undefined && saysNotDone(answer));
}

/** "Call the tool delete_memory with …": the request names the action, so the action is the title. */
const NAMED_TOOL = /\b(?:tool|ferramenta|call|chame)\s+[`'"]?([a-z][a-z0-9]*(?:_[a-z0-9]+)+)\b/i;

export function actionTitle(summary: string | null | undefined): string | undefined {
  const name = summary?.match(NAMED_TOOL)?.[1];
  return name ? friendlyToolName(name) : undefined;
}

/** A message that only answers something said before it ("sim", "não", "pode fazer"). */
const SHORT_REPLY = /^(sim|não|nao|ok|pode|pode sim|pode fazer|sim,? pode( fazer)?|confirmo|isso|yes|no|sure|go ahead|do it)[.!]?$/i;

interface ListedRun { runId: string; sessionId?: string | null; summary?: string | null; createdAt: string; parentRunId?: string | null }

/** The request a short reply answers: the newest earlier one of the same conversation among the runs already listed. */
export function answeredRequest(run: ListedRun, listed: readonly ListedRun[]): string | undefined {
  if (!run.sessionId || !SHORT_REPLY.test((run.summary ?? '').trim())) return undefined;
  const at = Date.parse(run.createdAt);
  return listed
    .filter((other) => other.runId !== run.runId && other.sessionId === run.sessionId && !other.parentRunId
      && Date.parse(other.createdAt) < at && other.summary && !SHORT_REPLY.test(other.summary.trim()))
    .sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt))[0]?.summary ?? undefined;
}
