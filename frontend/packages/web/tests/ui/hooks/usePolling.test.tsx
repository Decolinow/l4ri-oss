import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { usePolling } from '../../../src/hooks/usePolling';

function show(state: 'visible' | 'hidden') {
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => state });
  act(() => { document.dispatchEvent(new Event('visibilitychange')); });
}

describe('usePolling', () => {
  beforeEach(() => { vi.useFakeTimers(); show('visible'); });
  afterEach(() => { show('visible'); vi.useRealTimers(); });

  it('asks nothing while the tab is hidden and asks at once when it comes back', () => {
    const poll = vi.fn();
    renderHook(() => usePolling(poll, 1000));
    act(() => { vi.advanceTimersByTime(1000); });
    expect(poll).toHaveBeenCalledTimes(1);
    show('hidden');
    act(() => { vi.advanceTimersByTime(10_000); });
    expect(poll).toHaveBeenCalledTimes(1);
    show('visible');
    expect(poll).toHaveBeenCalledTimes(2);
    act(() => { vi.advanceTimersByTime(1000); });
    expect(poll).toHaveBeenCalledTimes(3);
  });

  it('waits for a hidden tab before the immediate run, and stops with a null interval', () => {
    show('hidden');
    const poll = vi.fn();
    const hook = renderHook(({ ms }: { ms: number | null }) => usePolling(poll, ms, { immediate: true }), { initialProps: { ms: 1000 as number | null } });
    expect(poll).not.toHaveBeenCalled();
    show('visible');
    expect(poll).toHaveBeenCalledTimes(1);
    hook.rerender({ ms: null });
    act(() => { vi.advanceTimersByTime(5000); });
    expect(poll).toHaveBeenCalledTimes(1);
  });
});
