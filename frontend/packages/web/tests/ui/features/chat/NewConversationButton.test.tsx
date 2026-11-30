import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import { NewConversationButton } from '../../../../dist/features/chat/NewConversationButton.js';

test('the sidebar button is named by its visible label and starts a conversation', () => {
  const onClick = vi.fn();
  render(<NewConversationButton onClick={onClick} />);
  const button = screen.getByRole('button', { name: 'New conversation' });
  expect(button).toHaveClass('new-chat-button');
  expect(button).not.toHaveAttribute('aria-disabled');
  expect(button.querySelector('svg')).toHaveAttribute('aria-hidden', 'true');
  fireEvent.click(button);
  expect(onClick).toHaveBeenCalledTimes(1);
});

test('the shortcut hint that never existed is gone', () => {
  render(<NewConversationButton onClick={vi.fn()} />);
  expect(document.querySelector('kbd')).toBeNull();
});

test('while the chat is busy the button stays focusable, explains why and does nothing', () => {
  const onClick = vi.fn();
  render(<NewConversationButton onClick={onClick} disabled />);
  const button = screen.getByRole('button', { name: /New conversation/ });
  expect(button).toHaveAttribute('aria-disabled', 'true');
  expect(button).not.toBeDisabled();
  expect(button).toHaveAccessibleDescription('Finish or resolve the current run first');
  button.focus();
  expect(button).toHaveFocus();
  fireEvent.click(button);
  expect(onClick).not.toHaveBeenCalled();
});

test('the compact variant is an icon button with the same accessible name', () => {
  const onClick = vi.fn();
  render(<NewConversationButton variant="compact" onClick={onClick} />);
  const button = screen.getByRole('button', { name: 'New conversation' });
  expect(button).toHaveClass('new-chat-button--compact');
  expect(screen.queryByText('New conversation')).not.toBeInTheDocument();
  fireEvent.click(button);
  expect(onClick).toHaveBeenCalledTimes(1);
});
