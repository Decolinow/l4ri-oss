import type { ChatMessage, ToolCall } from '../../types';
import { parseArgumentsObject } from '../tool-arguments/toolArguments';

/** The longest reason the server accepts for a refusal. */
export const MAX_ADJUSTMENT_CHARACTERS = 500;

/**
 * The call a typed adjustment would decline: the only one waiting for approval in the conversation. With none or several, or with a
 * question open, typed text is not tied to a card. Typed text only ever declines; approving is done on the card.
 */
export function findAdjustableApproval(messages: readonly ChatMessage[]): { message: ChatMessage; tool: ToolCall } | null {
  const waiting = messages.flatMap((message) => (message.role === 'assistant'
    ? (message.toolCalls ?? []).filter((tool) => tool.status === 'pending_approval').map((tool) => ({ message, tool }))
    : []));
  return waiting.length === 1 ? waiting[0] : null;
}

const APPROVAL_WORDS = new Set(('aprovo aprovado aprovada aprovar sim pode fazer faca fazer ok okay confirmo confirmado confirma confirmar autorizo autorizado '
  + 'autorizar manda ver bora isso claro seguir siga prossiga yes approve approved confirm confirmed go ahead do it sure please por favor').split(' '));

/** Whether a typed message is only a yes. It still approves nothing; it says how the refusal is explained. */
export function isApprovalText(text: string): boolean {
  const words = text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase().split(/[^a-z]+/).filter(Boolean);
  return words.length > 0 && words.every((word) => APPROVAL_WORDS.has(word));
}

/** The names of the arguments that differ between two calls, compared as they would be sent. */
export function changedArgumentNames(before: string | undefined, after: string | undefined): string[] {
  const old = parseArgumentsObject(before) ?? {};
  const next = parseArgumentsObject(after) ?? {};
  return Object.keys({ ...old, ...next }).filter((key) => JSON.stringify(old[key]) !== JSON.stringify(next[key]));
}
