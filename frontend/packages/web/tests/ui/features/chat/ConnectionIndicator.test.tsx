import React from 'react';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import { ConnectionIndicator } from '../../../../dist/features/chat/ConnectionIndicator.js';

afterEach(cleanup);

describe('ConnectionIndicator', () => {
  test('is a polite status region and keeps the connected text for screen readers only', () => {
    render(<ConnectionIndicator status="connected" />);

    const region = screen.getByRole('status');
    expect(region.getAttribute('aria-live')).toBe('polite');
    expect(screen.getByText('Connected').className).toContain('sr-only');
  });

  test.each([
    ['reconnecting', 'Reconnecting…'],
    ['disconnected', 'Offline'],
  ] as const)('%s says so in words, not only in colour', (status, label) => {
    render(<ConnectionIndicator status={status} />);

    expect(screen.getByText(label).className).toContain('connection-indicator__label');
    expect(screen.getByRole('status').className).toContain(`connection-indicator--${status}`);
  });

  test('connecting is said in words only when it takes more than three seconds', () => {
    vi.useFakeTimers();
    try {
      render(<ConnectionIndicator status="connecting" />);
      expect(screen.getByText('Connecting…').className).toContain('sr-only');
      act(() => { vi.advanceTimersByTime(3000); });
      expect(screen.getByText('Connecting…').className).toContain('connection-indicator__label');
    } finally {
      vi.useRealTimers();
    }
  });

  test('a dropped connection offers Reconnect, and only then', () => {
    const onReconnect = vi.fn();
    const { rerender } = render(<ConnectionIndicator status="disconnected" onReconnect={onReconnect} />);

    fireEvent.click(screen.getByRole('button', { name: 'Reconnect' }));
    expect(onReconnect).toHaveBeenCalledTimes(1);

    rerender(<ConnectionIndicator status="connected" onReconnect={onReconnect} />);
    expect(screen.queryByRole('button', { name: 'Reconnect' })).toBeNull();
  });
});
