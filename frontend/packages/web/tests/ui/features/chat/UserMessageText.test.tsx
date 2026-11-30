import React from 'react';
import { describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { UserMessageText } from '../../../../dist/features/chat/UserMessageText.js';
import {
  approximateTokens,
  countLines,
  needsCollapse,
  previewOf,
  summarizeLargeInput,
  windowOf,
  largeInputFromRun,
  LargeInputExpiredError,
  EXPANDED_WINDOW_CHARACTERS,
} from '../../../../dist/features/chat/longInput.js';
import type { ChatMessage } from '../../../../dist/types/index.js';

const user = (content: string, extra: Partial<ChatMessage> = {}): ChatMessage => ({
  id: 'm1',
  role: 'user',
  content,
  ...extra,
});

describe('UserMessageText', () => {
  it('shows a short message as before, with no toggle and no badge', () => {
    render(<UserMessageText message={user('Hello **there**')} />);
    expect(screen.getByText('there')).toBeInTheDocument();
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
    expect(screen.queryByRole('note')).not.toBeInTheDocument();
  });

  it('collapses a message of more than twelve lines and expands it again', () => {
    const text = Array.from({ length: 30 }, (_, index) => `line ${index}`).join('\n');
    render(<UserMessageText message={user(text)} />);
    const toggle = screen.getByRole('button', { name: 'Show more' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(toggle).toHaveAttribute('aria-controls');

    fireEvent.click(toggle);
    expect(screen.getByRole('button', { name: 'Show less' })).toHaveAttribute('aria-expanded', 'true');
    fireEvent.click(screen.getByRole('button', { name: 'Show less' }));
    expect(screen.getByRole('button', { name: 'Show more' })).toBeInTheDocument();
  });

  it('shows a badge with name and size for a message the host saved, and says when the agent only saw the start', () => {
    const { rerender } = render(
      <UserMessageText
        message={user('preview', {
          largeInput: { fileId: 'f1', fileName: 'message-1.txt', characters: 200_000, lines: 4_000, approxTokens: 50_000, delivery: 'File' },
        })}
      />,
    );
    const badge = screen.getByRole('note');
    expect(badge).toHaveTextContent('Saved as file');
    expect(badge).toHaveTextContent('message-1.txt');
    expect(badge).toHaveTextContent('200,000 characters · 4,000 lines');

    rerender(
      <UserMessageText
        message={user('preview', {
          largeInput: { fileId: 'f1', fileName: 'message-1.txt', characters: 5, lines: 1, approxTokens: 2, delivery: 'PreviewOnly' },
        })}
      />,
    );
    expect(screen.getByRole('note')).toHaveTextContent('agent saw only the start');
  });

  it('loads the full text once and shows an error with a way to try again when it cannot', async () => {
    const loadFullText = vi.fn()
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce('THE FULL TEXT');
    render(
      <UserMessageText
        loadFullText={loadFullText}
        message={user('preview only', {
          largeInput: { fileId: 'f1', characters: 50_000, lines: 900, approxTokens: 12_500 },
        })}
      />,
    );

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('could not be loaded');

    fireEvent.click(screen.getByRole('button', { name: 'Show less' }));
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    await waitFor(() => expect(screen.getByText('THE FULL TEXT')).toBeInTheDocument());
    expect(loadFullText).toHaveBeenCalledTimes(2);
    expect(loadFullText).toHaveBeenCalledWith('f1');
  });

  it('does not run an expanded 200,000-character message through the Markdown parser', () => {
    const text = 'word '.repeat(40_000);
    const { container } = render(<UserMessageText message={user(text)} />);
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    expect(container.querySelector('.message__content')).toBeNull();
    expect(container.querySelector('.user-text__plain')).not.toBeNull();
  });
});

describe('long input helpers', () => {
  it('counts lines like the host does and ignores a trailing line break', () => {
    expect(countLines('')).toBe(0);
    expect(countLines('a')).toBe(1);
    expect(countLines('a\nb\n')).toBe(2);
    expect(countLines('a\n\nb')).toBe(3);
  });

  it('estimates tokens as a quarter of the characters', () => {
    expect(approximateTokens(200_000)).toBe(50_000);
    expect(approximateTokens(1)).toBe(1);
  });

  it('cuts a preview at a line break when one is close and never inside a surrogate pair', () => {
    expect(previewOf('a'.repeat(1_000) + '\n' + 'b'.repeat(2_000))).toBe('a'.repeat(1_000));
    expect(previewOf('short')).toBe('short');
    const emoji = '\u{1F600}'.repeat(2_000);
    const preview = previewOf(emoji, 1_201);
    const last = preview.charCodeAt(preview.length - 1);
    expect(last >= 0xd800 && last <= 0xdbff).toBe(false);
  });

  it('collapses on size or on lines', () => {
    expect(needsCollapse('x'.repeat(1_201))).toBe(true);
    expect(needsCollapse('a\n'.repeat(13))).toBe(true);
    expect(needsCollapse('hello')).toBe(false);
  });

  it('summarizes only a long sent message, or one the host reports', () => {
    expect(summarizeLargeInput(user('hi'))).toBeNull();
    expect(summarizeLargeInput(user('x'.repeat(12_001)))).toMatchObject({ characters: 12_001, delivery: 'File' });
    expect(summarizeLargeInput({ id: 'a', role: 'assistant', content: 'x'.repeat(50_000) })).toBeNull();
  });
});

const saved = (extra: Record<string, unknown> = {}): ChatMessage['largeInput'] => ({
  fileId: 'f1',
  fileName: 'message-1.txt',
  characters: 50_000,
  lines: 900,
  approxTokens: 12_500,
  delivery: 'File',
  ...extra,
});

describe('UserMessageText with very long text', () => {
  it('puts at most 200,000 characters into the page for a 5,000,000-character message, and says so', () => {
    const text = 'abcdefghij'.repeat(500_000);
    const started = performance.now();
    const { container } = render(<UserMessageText message={user(text, { largeInput: saved({ local: true, characters: text.length }) })} />);
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));

    const plain = container.querySelector('.user-text__plain');
    expect(plain).not.toBeNull();
    expect((plain!.textContent ?? '').length).toBeLessThanOrEqual(EXPANDED_WINDOW_CHARACTERS);
    expect(container.textContent).toContain('Showing the first 200,000 of 5,000,000 characters');
    expect(screen.getByRole('button', { name: 'Download full text' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Copy' })).toBeInTheDocument();
    // Every text node of the message is bounded, not only the first one.
    const longest = Array.from(container.querySelectorAll('*')).reduce((max, element) => {
      const own = Array.from(element.childNodes)
        .filter((node) => node.nodeType === 3)
        .reduce((sum, node) => sum + (node.textContent ?? '').length, 0);
      return Math.max(max, own);
    }, 0);
    expect(longest).toBeLessThanOrEqual(EXPANDED_WINDOW_CHARACTERS);
    expect(performance.now() - started).toBeLessThan(5_000);
  });

  it('does not count the lines of a message again when it renders again', () => {
    const text = 'abcdefghij\n'.repeat(500_000);
    const message = user(text);
    const { rerender } = render(<UserMessageText message={message} />);
    const started = performance.now();
    for (let index = 0; index < 20; index += 1) rerender(<UserMessageText message={message} />);
    // Twenty re-renders of a 5,500,000-character message: a scan per render would take seconds.
    expect(performance.now() - started).toBeLessThan(1_500);
    expect(screen.getByRole('note')).toHaveTextContent('5,500,000 characters');
  });

  it('downloads the whole text, not only the window, and copies it', async () => {
    const text = 'x'.repeat(250_000);
    const createObjectURL = vi.fn((_blob: Blob) => 'blob:full');
    const revokeObjectURL = vi.fn();
    Object.assign(URL, { createObjectURL, revokeObjectURL });
    const writeText = vi.fn(async (_value: string) => undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    render(<UserMessageText message={user(text, { largeInput: saved({ local: true, characters: text.length }) })} />);
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));

    fireEvent.click(screen.getByRole('button', { name: 'Download full text' }));
    await waitFor(() => expect(createObjectURL).toHaveBeenCalledTimes(1));
    expect(createObjectURL.mock.calls[0][0].size).toBe(250_000);
    expect(click).toHaveBeenCalled();
    expect(revokeObjectURL).toHaveBeenCalledWith('blob:full');

    fireEvent.click(screen.getByRole('button', { name: 'Copy' }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(text));
    expect(await screen.findByText('Copied the full text.')).toBeInTheDocument();
    click.mockRestore();
  });

  it('fetches the saved text for a download when it was not read yet', async () => {
    const loadFullText = vi.fn(async () => 'THE SAVED TEXT');
    const createObjectURL = vi.fn((_blob: Blob) => 'blob:saved');
    Object.assign(URL, { createObjectURL, revokeObjectURL: vi.fn() });
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    render(<UserMessageText loadFullText={loadFullText} message={user('preview', { largeInput: saved() })} />);
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));

    fireEvent.click(await screen.findByRole('button', { name: 'Download full text' }));

    await waitFor(() => expect(createObjectURL).toHaveBeenCalledTimes(1));
    expect(loadFullText).toHaveBeenCalledTimes(1);
    click.mockRestore();
  });
});

describe('UserMessageText Show more of a saved message', () => {
  it('offers Retry after a failed read, loads on Retry, and forgets the failure when it is collapsed', async () => {
    const loadFullText = vi.fn()
      .mockRejectedValueOnce(new Error('offline'))
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce('THE FULL TEXT');
    render(<UserMessageText loadFullText={loadFullText} message={user('preview', { largeInput: saved() })} />);

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('could not be loaded');
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(loadFullText).toHaveBeenCalledTimes(2));
    expect(await screen.findByRole('alert')).toBeInTheDocument();

    // Collapsing clears the failed state, so nothing stale is shown when it is expanded again.
    fireEvent.click(screen.getByRole('button', { name: 'Show less' }));
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Retry' })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    await waitFor(() => expect(screen.getByText('THE FULL TEXT')).toBeInTheDocument());
    expect(loadFullText).toHaveBeenCalledTimes(3);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('joins a read that is already in flight instead of fetching twice', async () => {
    let resolve: (value: string) => void = () => undefined;
    const loadFullText = vi.fn(() => new Promise<string>((done) => { resolve = done; }));
    render(<UserMessageText loadFullText={loadFullText} message={user('preview', { largeInput: saved() })} />);

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    fireEvent.click(screen.getByRole('button', { name: 'Show less' }));
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    expect(loadFullText).toHaveBeenCalledTimes(1);

    await act(async () => { resolve('ONE READ'); });
    await waitFor(() => expect(screen.getByText('ONE READ')).toBeInTheDocument());
    expect(loadFullText).toHaveBeenCalledTimes(1);
  });

  it('says the text is no longer available when the file expired, without a request or a Retry', () => {
    const loadFullText = vi.fn();
    render(<UserMessageText loadFullText={loadFullText} message={user('preview', { largeInput: saved({ expired: true, delivery: 'Expired' }) })} />);
    expect(screen.getByRole('note')).toHaveTextContent('no longer available');

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));

    expect(screen.getByText(/no longer available: the saved file was removed/)).toBeInTheDocument();
    expect(loadFullText).not.toHaveBeenCalled();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('turns a "not found" answer into the expired message instead of an error', async () => {
    const loadFullText = vi.fn().mockRejectedValue(new LargeInputExpiredError());
    render(<UserMessageText loadFullText={loadFullText} message={user('preview', { largeInput: saved() })} />);

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));

    expect(await screen.findByText(/no longer available: the saved file was removed/)).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Retry' })).not.toBeInTheDocument();
  });

  it('shows the text and a notice when the file was modified after it was sent', async () => {
    const loadFullText = vi.fn(async () => ({ text: 'WHAT IS IN THE FILE NOW', modifiedSinceSent: true }));
    render(<UserMessageText loadFullText={loadFullText} message={user('preview', { largeInput: saved() })} />);

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));

    expect(await screen.findByText('WHAT IS IN THE FILE NOW')).toBeInTheDocument();
    expect(screen.getByText('This file was modified after it was sent.')).toBeInTheDocument();
    expect(screen.getByText(/Line endings are normalized and very long lines are wrapped/)).toBeInTheDocument();
  });

  it('does not show the modified notice for an unchanged file', async () => {
    const loadFullText = vi.fn(async () => ({ text: 'UNCHANGED', modifiedSinceSent: false }));
    render(<UserMessageText loadFullText={loadFullText} message={user('preview', { largeInput: saved() })} />);

    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));

    expect(await screen.findByText('UNCHANGED')).toBeInTheDocument();
    expect(screen.queryByText('This file was modified after it was sent.')).not.toBeInTheDocument();
  });
});

describe('long input helpers for the host report', () => {
  it('cuts a window without splitting a surrogate pair', () => {
    expect(windowOf('short', 100)).toBe('short');
    expect(windowOf('a\u{1F600}'.repeat(5), 2)).toBe('a');
    expect(windowOf('abcdef', 3)).toBe('abc');
  });

  it('badges a message from what the host reported, not from a guess', () => {
    const summary = largeInputFromRun({
      delivery: 'CliAttachment',
      fileId: 'f9',
      fileName: 'message-9.txt',
      characters: 30_000,
      lines: 600,
      approxTokens: 7_500,
      previewCharacters: 1_500,
    });
    expect(summary).toMatchObject({ delivery: 'CliAttachment', fileId: 'f9', local: true });
  });

  it('uses the host threshold when it is known', () => {
    expect(summarizeLargeInput(user('x'.repeat(6_000)), 5_000)).toMatchObject({ characters: 6_000 });
    expect(summarizeLargeInput(user('x'.repeat(6_000)), 7_000)).toBeNull();
    expect(summarizeLargeInput(user('x'.repeat(6_000)))).toBeNull();
  });
});
