import { render } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { ConversationStrip } from './ConversationStrip';

const conversation = {
  phase: 'listening', partial: 'two plus two', notice: null, interruptBySpeaking: false,
  interrupt: () => undefined, stop: () => undefined, setInterruptBySpeaking: () => undefined,
} as unknown as Parameters<typeof ConversationStrip>[0]['conversation'];

describe('voice conversation panel', () => {
  it('shrinks while a decision waits', () => {
    const { container } = render(<ConversationStrip conversation={conversation} decisionOpen />);

    expect(container.querySelector('.voice-conversation--compact')).not.toBeNull();
  });

  it('keeps its full size otherwise', () => {
    const { container } = render(<ConversationStrip conversation={conversation} />);

    expect(container.querySelector('.voice-conversation--compact')).toBeNull();
  });
});
