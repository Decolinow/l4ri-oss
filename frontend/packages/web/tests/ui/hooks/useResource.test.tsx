import { act, renderHook } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { useResource } from '../../../src/hooks/useResource';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((yes, no) => { resolve = yes; reject = no; });
  return { promise, resolve, reject };
}

describe('useResource', () => {
  it('never lets an older answer replace a newer one, and cancels the older read', async () => {
    const reads = [deferred<string>(), deferred<string>()];
    const signals: AbortSignal[] = [];
    const loader = vi.fn((signal: AbortSignal) => { signals.push(signal); return reads[signals.length - 1].promise; });
    const hook = renderHook(({ filter }) => useResource('list', loader, { deps: [filter] }), { initialProps: { filter: 'a' } });
    hook.rerender({ filter: 'b' });
    expect(signals[0].aborted).toBe(true);
    await act(async () => { reads[1].resolve('new'); reads[0].resolve('old'); });
    expect(hook.result.current).toMatchObject({ data: 'new', loading: false, error: null });
  });

  it('keeps the data after a failed read, and ignores a failed silent one', async () => {
    const loader = vi.fn<() => Promise<string>>().mockResolvedValueOnce('first').mockRejectedValue(new Error('offline'));
    const hook = renderHook(() => useResource('list', loader));
    await act(async () => undefined);
    await act(() => hook.result.current.reload({ silent: true }));
    expect(hook.result.current).toMatchObject({ data: 'first', error: null });
    await act(() => hook.result.current.reload());
    expect(hook.result.current.data).toBe('first');
    expect(hook.result.current.error).toEqual(new Error('offline'));
  });

  it('sends one request for two readers of the same key and scope', async () => {
    const scope = {};
    const loader = vi.fn(async () => 'shared');
    renderHook(() => [useResource('k', loader, { scope }), useResource('k', loader, { scope })]);
    await act(async () => undefined);
    expect(loader).toHaveBeenCalledTimes(1);
  });

  it('reads nothing with a null key', () => {
    const loader = vi.fn(async () => 'x');
    const hook = renderHook(() => useResource(null, loader));
    expect(loader).not.toHaveBeenCalled();
    expect(hook.result.current.loading).toBe(false);
  });
});
