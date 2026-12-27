import { afterEach, describe, expect, it, vi } from 'vitest';
import { prefillChatComposer, subscribeComposerPrefill } from '../../../../dist/features/chat/composerPrefill.js';

afterEach(() => { vi.useRealTimers(); });

describe('composerPrefill', () => {
  it('gives a waiting text to the next chat once', () => {
    const first = vi.fn();
    const second = vi.fn();
    prefillChatComposer('Draft a message');

    subscribeComposerPrefill(first)();
    subscribeComposerPrefill(second)();

    expect(first).toHaveBeenCalledWith('Draft a message');
    expect(second).not.toHaveBeenCalled();
  });

  it('gives the text at once to an open chat', () => {
    const receive = vi.fn();
    const close = subscribeComposerPrefill(receive);

    prefillChatComposer('Now');
    close();

    expect(receive).toHaveBeenCalledWith('Now');
  });

  it('drops a text no chat took in time', () => {
    vi.useFakeTimers();
    const receive = vi.fn();
    prefillChatComposer('Old');
    vi.advanceTimersByTime(31_000);

    subscribeComposerPrefill(receive)();

    expect(receive).not.toHaveBeenCalled();
  });
});
