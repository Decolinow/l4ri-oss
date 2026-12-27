import { describe, expect, it } from 'vitest';
import {
  canApproveInBatch,
  describeRequest,
  isTypingTarget,
  moveFocus,
  shortcutFor,
  showFilters,
} from '../../../../dist/features/approvals/approvalsInbox.js';

const call = (overrides: Record<string, unknown> = {}) => ({
  runId: 'run-1', toolCallId: 'call-1', agentId: 'a', agentName: 'Support Bot', toolName: 'send_email', kind: 'tool',
  risk: 'Write', requestedBy: 'u', requestedAt: '2026-12-01T10:00:00Z', requiresPrivilege: false, canApprove: true, ...overrides,
});
const row = (inline: Record<string, unknown> = {}) => {
  const inlinePending = call(inline) as never;
  return { key: 'inline:run-1:call-1', source: 'inline' as const, toolName: 'send_email', risk: 'Write', agentName: 'Support Bot', runId: 'run-1', at: '2026-12-01T10:00:00Z', inlinePending };
};

describe('approvals inbox helpers', () => {
  it('hides the filters for five items or fewer', () => {
    expect([0, 1, 5, 6, 40].map(showFilters)).toEqual([false, false, false, true, true]);
  });

  it('writes one plain sentence per call and keeps the raw arguments out of it', () => {
    const sentence = describeRequest({ ...row({ arguments: { subject: 'Welcome aboard', to: 'ana@example.com', messageId: '3f2a9c1d-5b7e-4f10-8a2c-9d4e6b1a7c30' } }) });
    expect(sentence).toBe('Support Bot wants to use Send email with subject “Welcome aboard”, to “ana@example.com”.');
    expect(sentence).not.toContain('{');
    expect(sentence).not.toContain('3f2a9c1d');
  });

  it('falls back to the runtime summary, and to a bare sentence with nothing', () => {
    expect(describeRequest({ ...row(), argumentsSummary: 'recipient: ana@example.com' })).toBe('Support Bot wants to use Send email with recipient: ana@example.com.');
    expect(describeRequest({ toolName: 'send_email', agentName: null })).toBe('An agent wants to use Send email.');
  });

  it('allows a batch only for a call with no second confirmation and nothing to attest', () => {
    expect(canApproveInBatch(row())).toBe(true);
    expect(canApproveInBatch(row({ risk: 'ReadOnly' }))).toBe(true);
    expect(canApproveInBatch(row({ risk: 'Destructive' }))).toBe(false);
    expect(canApproveInBatch(row({ risk: 'Privileged' }))).toBe(false);
    expect(canApproveInBatch(row({ requiresPrivilege: true }))).toBe(false);
    expect(canApproveInBatch(row({ canApprove: false }))).toBe(false);
    expect(canApproveInBatch(row({ approvalRequirement: { statements: [] } }))).toBe(false);
    expect(canApproveInBatch({ ...row(), source: 'background', inlinePending: undefined })).toBe(false);
  });

  it('moves the focus inside the list and stops at both ends', () => {
    const keys = ['a', 'b', 'c'];
    expect(moveFocus(keys, null, 1)).toBe('a');
    expect(moveFocus(keys, null, -1)).toBe('c');
    expect(moveFocus(keys, 'a', 1)).toBe('b');
    expect(moveFocus(keys, 'c', 1)).toBe('c');
    expect(moveFocus(keys, 'a', -1)).toBe('a');
    expect(moveFocus(keys, 'gone', 1)).toBe('a');
    expect(moveFocus([], 'a', 1)).toBeNull();
  });

  it('maps only the bare j, k, a and d keys, never a modified one', () => {
    const press = (key: string, extra: Record<string, boolean> = {}) => shortcutFor({ key, ctrlKey: false, metaKey: false, altKey: false, ...extra });
    expect([press('j'), press('k'), press('a'), press('d'), press('x')]).toEqual(['next', 'previous', 'approve', 'deny', null]);
    expect(press('a', { metaKey: true })).toBeNull();
    expect(press('d', { ctrlKey: true })).toBeNull();
  });

  it('ignores a key press inside a field, a button or a dialog', () => {
    const input = document.createElement('input');
    const button = document.createElement('button');
    const dialog = document.createElement('div');
    dialog.setAttribute('role', 'dialog');
    const inner = document.createElement('span');
    dialog.appendChild(inner);
    expect([input, button, inner].map(isTypingTarget)).toEqual([true, true, true]);
    expect(isTypingTarget(document.createElement('div'))).toBe(false);
    expect(isTypingTarget(null)).toBe(false);
  });
});
