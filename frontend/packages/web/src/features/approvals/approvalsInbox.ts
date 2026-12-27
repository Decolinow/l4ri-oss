import { describeToolArguments, toolNameAsWords } from '../chat/approvalSummary';
import { toolDisplay } from '../../utils/toolName';
import { needsApprovalConfirmation } from './approvalsApi';
import { approvalIsBlind } from './ApprovalTarget';
import type { InboxRow } from './backgroundActionsApi';
import { t } from '../../i18n';

/** The lists of five or fewer need no filters: the whole list is already on the screen. */
export const FILTER_THRESHOLD = 5;

export function showFilters(rowCount: number): boolean {
  return rowCount > FILTER_THRESHOLD;
}

/**
 * One plain sentence for a waiting call: who asks, for what and with which values ("Support Bot wants to use Send email with
 * subject “Welcome”, to ana@example.com."). The raw arguments stay behind "View arguments". A call whose arguments are not shared
 * falls back to the summary the runtime wrote.
 */
export function describeRequest(row: Pick<InboxRow, 'toolName' | 'agentName' | 'argumentsSummary' | 'inlinePending' | 'background'>): string {
  const who = row.agentName?.trim() || t('An agent');
  const display = toolDisplay(row.toolName);
  // A built-in tool keeps its technical name as its label (`send_email`); a sentence reads it as words.
  const tool = display.label ? (display.isFriendly ? display.label : toolNameAsWords(display.label)) : t('a tool');
  const args = row.inlinePending?.arguments ?? row.background?.arguments;
  const fromArguments = args ? describeToolArguments(JSON.stringify(args)).summary : '';
  const detail = fromArguments || row.argumentsSummary?.replace(/\s+/g, ' ').trim() || '';
  return detail
    ? t('{who} wants to use {tool} with {details}.', { who, tool, details: detail })
    : t('{who} wants to use {tool}.', { who, tool });
}

/**
 * Whether a call may be approved in a batch: an inline call this person may approve, with no statements to attest and no second
 * confirmation (neither destructive nor privileged). Anything else is decided one call at a time.
 */
export function canApproveInBatch(row: InboxRow): boolean {
  const call = row.inlinePending;
  if (!call || row.source !== 'inline') return false;
  // An edit of a stored record is read with its before and after, one at a time.
  if (!call.canApprove || call.approvalRequirement || call.changes?.length || approvalIsBlind(call)) return false;
  // A call whose arguments are only an id is read with what it names, one at a time.
  if (call.preview || call.toolName === 'delete_memory') return false;
  return !needsApprovalConfirmation(call);
}

/** The key of the row `delta` places from `current` (or the first row when nothing is focused), staying inside the list. */
export function moveFocus(keys: readonly string[], current: string | null, delta: 1 | -1): string | null {
  if (keys.length === 0) return null;
  const index = current === null ? -1 : keys.indexOf(current);
  if (index === -1) return delta === 1 ? keys[0] : keys[keys.length - 1];
  return keys[Math.min(keys.length - 1, Math.max(0, index + delta))];
}

/** A key press that belongs to a field, a button or a dialog is never a list shortcut. */
export function isTypingTarget(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false;
  if (target.isContentEditable) return true;
  if (target.closest('[role="dialog"], .ant-modal, .ant-drawer, .ant-select-dropdown, .ant-picker-dropdown')) return true;
  return /^(INPUT|TEXTAREA|SELECT|BUTTON|A)$/.test(target.tagName);
}

export type ApprovalShortcut = 'next' | 'previous' | 'approve' | 'deny';

/** j and k move, a approves and d denies the focused call; a modified key (Ctrl+D, Cmd+A) is the browser's. */
export function shortcutFor(event: Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'metaKey' | 'altKey'>): ApprovalShortcut | null {
  if (event.ctrlKey || event.metaKey || event.altKey) return null;
  switch (event.key) {
    case 'j': return 'next';
    case 'k': return 'previous';
    case 'a': return 'approve';
    case 'd': return 'deny';
    default: return null;
  }
}
