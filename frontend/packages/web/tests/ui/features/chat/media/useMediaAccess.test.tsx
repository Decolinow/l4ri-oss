import { act, renderHook } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { MEDIA_ACCESS_TIMEOUT_MS, useMediaAccess } from '../../../../../src/features/chat/media/useMediaAccess';
import type { MediaAccessClient } from '../../../../../src/features/chat/media/mediaClient';

describe('useMediaAccess', () => {
  afterEach(() => vi.useRealTimers());

  it('stops loading and allows a retry when the server never answers', async () => {
    vi.useFakeTimers();
    const client: MediaAccessClient = { requestAccess: vi.fn(() => new Promise<never>(() => {})), deleteMedia: vi.fn() };
    const { result } = renderHook(() => useMediaAccess(client, 'm1', true));
    expect(result.current.phase).toBe('loading');

    await act(() => vi.advanceTimersByTimeAsync(MEDIA_ACCESS_TIMEOUT_MS));
    expect(result.current.phase).toBe('error');

    act(() => result.current.reload());
    expect(result.current.phase).toBe('loading');
    expect(client.requestAccess).toHaveBeenCalledTimes(2);
  });
});
