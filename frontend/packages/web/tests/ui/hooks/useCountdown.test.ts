import { describe, expect, it, vi } from 'vitest';
import { renderHook, act } from '@testing-library/react';
import { useCountdown } from '../../../dist/hooks/useCountdown.js';

describe('useCountdown', () => {
  it('returns null when until is null', () => {
    const { result } = renderHook(() => useCountdown(null));
    expect(result.current).toBeNull();
  });

  it('returns the whole seconds remaining and ticks down', () => {
    vi.useFakeTimers();
    try {
      const until = new Date(Date.now() + 3000);
      const { result } = renderHook(() => useCountdown(until));

      expect(result.current).toBe(3);

      act(() => {
        vi.advanceTimersByTime(1000);
      });
      expect(result.current).toBe(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it('returns null once the target time has passed', () => {
    vi.useFakeTimers();
    try {
      const until = new Date(Date.now() + 1000);
      const { result } = renderHook(() => useCountdown(until));

      act(() => {
        vi.advanceTimersByTime(1500);
      });
      expect(result.current).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });
});
