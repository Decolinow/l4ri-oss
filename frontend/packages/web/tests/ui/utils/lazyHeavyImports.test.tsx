import React from 'react';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// The markdown parser, its sanitiser and the SignalR client are large and are not needed to show the first screen, so they
// load on first use. These tests start from a fresh module registry each time to see that first use.

beforeEach(() => {
  // The test setup has loaded the parser already; start from a registry that has not.
  vi.resetModules();
});

afterEach(() => {
  cleanup();
  vi.resetModules();
});

describe('markdown loader', () => {
  it('has no renderer until the first load, then shares one', async () => {
    const loader = await import('../../../dist/utils/markdownLoader.js');
    expect(loader.getMarkdownRenderer()).toBeNull();

    const first = loader.loadMarkdownRenderer();
    const second = loader.loadMarkdownRenderer();
    expect(second).toBe(first);
    const render = await first;
    expect(loader.getMarkdownRenderer()).toBe(render);
    expect(render('**bold**')).toContain('<strong>bold</strong>');
  });

  it('shows the text as it is until the parser arrives, then the formatted message', async () => {
    const { MarkdownContent } = await import('../../../dist/features/chat/MarkdownContent.js');
    const { container } = render(<MarkdownContent markdown={'first line\n**bold** second'} />);

    // First paint, before the parser chunk: the raw text, line breaks kept by the style.
    const plain = container.querySelector('.message__content');
    expect(plain).toHaveClass('message__content--plain');
    expect(plain?.textContent).toBe('first line\n**bold** second');

    await waitFor(() => expect(container.querySelector('strong')?.textContent).toBe('bold'));
    expect(container.querySelector('.message__content--plain')).toBeNull();
  });

  it('renders at once when the parser is already loaded', async () => {
    const loader = await import('../../../dist/utils/markdownLoader.js');
    await loader.loadMarkdownRenderer();
    const { MarkdownContent } = await import('../../../dist/features/chat/MarkdownContent.js');
    render(<MarkdownContent markdown="**ready**" />);
    expect(screen.getByText('ready').tagName).toBe('STRONG');
  });
});

describe('SignalR loader', () => {
  it('loads the client once and shares the promise', async () => {
    const loader = await import('../../../dist/services/realtime/signalr.js');
    const first = loader.loadSignalR();
    expect(loader.loadSignalR()).toBe(first);
    const module = await first;
    expect(typeof module.HubConnectionBuilder).toBe('function');
  });

  it('names the connection states with the values of the library enum', async () => {
    const { HUB_STATE } = await import('../../../dist/services/realtime/signalr.js');
    const { HubConnectionState } = await import('@microsoft/signalr');
    expect(HUB_STATE).toEqual({
      Disconnected: HubConnectionState.Disconnected,
      Connecting: HubConnectionState.Connecting,
      Connected: HubConnectionState.Connected,
      Disconnecting: HubConnectionState.Disconnecting,
      Reconnecting: HubConnectionState.Reconnecting,
    });
  });
});
