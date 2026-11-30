import React from 'react';
import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { ThinkingView } from '../../../../dist/features/chat/ThinkingView.js';
import type { ChatTimelineItem } from '../../../../dist/types/index.js';

function item(overrides: Partial<ChatTimelineItem> = {}): ChatTimelineItem {
  return {
    id: 'thinking-1',
    kind: 'thinking',
    sequence: 1,
    content: 'Weighing the options.',
    ...overrides,
  };
}

describe('ThinkingView', () => {
  it('is open by default while streaming and shows the reasoning text', () => {
    render(<ThinkingView item={item()} isStreaming />);
    expect(screen.getByRole('button', { name: /thinking/i })).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByText('Weighing the options.')).toBeInTheDocument();
  });

  it('auto-collapses once streaming stops, without a manual toggle', () => {
    const { rerender } = render(<ThinkingView item={item()} isStreaming />);
    expect(screen.getByRole('button', { name: /thinking/i })).toHaveAttribute('aria-expanded', 'true');

    rerender(<ThinkingView item={item()} isStreaming={false} />);
    expect(screen.getByRole('button', { name: /thinking/i })).toHaveAttribute('aria-expanded', 'false');
  });

  it('toggles open/closed on click', () => {
    render(<ThinkingView item={item()} isStreaming={false} />);
    const button = screen.getByRole('button', { name: /thinking/i });
    expect(button).toHaveAttribute('aria-expanded', 'false');

    fireEvent.click(button);
    expect(button).toHaveAttribute('aria-expanded', 'true');

    fireEvent.click(button);
    expect(button).toHaveAttribute('aria-expanded', 'false');
  });

  it('does not fight a manual open when streaming subsequently stops', () => {
    const { rerender } = render(<ThinkingView item={item()} isStreaming />);
    const button = screen.getByRole('button', { name: /thinking/i });

    // User manually collapses it while still streaming.
    fireEvent.click(button);
    expect(button).toHaveAttribute('aria-expanded', 'false');

    // Streaming ends — the auto-collapse effect must not override the
    // user's own choice (already collapsed here, but the point is it
    // shouldn't re-open it either).
    rerender(<ThinkingView item={item()} isStreaming={false} />);
    expect(button).toHaveAttribute('aria-expanded', 'false');

    // The user can still reopen it manually afterward.
    fireEvent.click(button);
    expect(button).toHaveAttribute('aria-expanded', 'true');
  });

  it('shows a streaming indicator only while isStreaming is true', () => {
    const { rerender } = render(<ThinkingView item={item()} isStreaming />);
    expect(screen.getByLabelText('Reasoning in progress')).toBeInTheDocument();

    rerender(<ThinkingView item={item()} isStreaming={false} />);
    expect(screen.queryByLabelText('Reasoning in progress')).not.toBeInTheDocument();
  });
});
