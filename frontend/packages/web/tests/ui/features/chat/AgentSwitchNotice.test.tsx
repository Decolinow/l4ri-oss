import React from 'react';
import { expect, test, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { AgentSwitchNotice } from '../../../../dist/features/chat/AgentSwitchNotice.js';
import { resolveSessionAgentOption } from '../../../../dist/pages/ChatPage/LariChat.js';

const agents = [
  { id: 'a-default', name: 'Default', isDefault: true },
  { id: 'a-legal', name: 'Legal', isDefault: false },
] as never;

function renderNotice(overrides: Record<string, unknown> = {}) {
  const props = { onCancelRun: vi.fn(), onKeepCurrent: vi.fn() };
  render(<AgentSwitchNotice fromName="Default" toName="Legal" isRunning={false} isCancelling={false} {...props} {...overrides} />);
  return props;
}

test('names both agents and says that a long history is compacted', () => {
  renderNotice();
  const notice = screen.getByTestId('agent-switch-notice');
  expect(notice).toHaveTextContent('This conversation has been with Default');
  expect(notice).toHaveTextContent('goes to Legal');
  expect(notice).toHaveTextContent('compacted');
  expect(screen.queryByRole('button', { name: 'Cancel the running execution' })).toBeNull();
});

test('keeps the previous agent on request', () => {
  const props = renderNotice();
  fireEvent.click(screen.getByRole('button', { name: 'Keep Default' }));
  expect(props.onKeepCurrent).toHaveBeenCalledTimes(1);
});

test('offers to cancel the execution that is still running', () => {
  const props = renderNotice({ isRunning: true });
  expect(screen.getByTestId('agent-switch-notice')).toHaveTextContent('Default is still working');
  fireEvent.click(screen.getByRole('button', { name: 'Cancel the running execution' }));
  expect(props.onCancelRun).toHaveBeenCalledTimes(1);
});

test('disables the cancel button while the cancellation is under way', () => {
  renderNotice({ isRunning: true, isCancelling: true });
  expect(screen.getByRole('button', { name: 'Cancelling…' })).toBeDisabled();
});

test('resolveSessionAgentOption reads the agent of a conversation by id or by name', () => {
  expect(resolveSessionAgentOption(undefined, agents)).toBe('automatic');
  expect(resolveSessionAgentOption({ id: 's', defaultAgentId: 'a-legal' } as never, agents)).toBe('a-legal');
  expect(resolveSessionAgentOption({ id: 's', defaultAgentId: { value: 'a-default' } } as never, agents)).toBe('automatic');
  expect(resolveSessionAgentOption({ id: 's', agentName: 'legal' } as never, agents)).toBe('a-legal');
  expect(resolveSessionAgentOption({ id: 's' } as never, agents)).toBe('automatic');
});
