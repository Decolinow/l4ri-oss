import { act, renderHook } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { useChatAttachments } from '../../../../dist/features/chat/useChatAttachments.js';

const file = (name: string, content = 'text') => new File([content], name, { type: 'text/plain' });

const parsed = (name: string) => ({ ok: true, status: 200, headers: new Headers(), json: async () => ({ fileName: name, content: 'text' }) }) as Response;

describe('useChatAttachments', () => {
  it('attaches what the host parsed and says why a file was left out', async () => {
    const apiFetch = vi.fn(async () => parsed('a.txt'));
    const { result } = renderHook(() => useChatAttachments(apiFetch, false));

    await act(async () => { await result.current.uploadFiles([file('a.txt'), file('empty.txt', '')]); });

    expect(result.current.attachments.map((attachment) => attachment.fileName)).toEqual(['a.txt']);
    expect(result.current.uploadError).toBe('empty.txt is empty.');
    expect(apiFetch).toHaveBeenCalledTimes(1);
  });

  it('refuses more than ten files at once and uploads none', async () => {
    const apiFetch = vi.fn(async () => parsed('a.txt'));
    const { result } = renderHook(() => useChatAttachments(apiFetch, false));

    await act(async () => { await result.current.uploadFiles(Array.from({ length: 11 }, (_, index) => file(`${index}.txt`))); });

    expect(result.current.uploadError).toBe('You can attach up to 10 files per message.');
    expect(apiFetch).not.toHaveBeenCalled();
  });

  it('takes nothing while the chat is busy', async () => {
    const apiFetch = vi.fn(async () => parsed('a.txt'));
    const { result } = renderHook(() => useChatAttachments(apiFetch, true));

    await act(async () => { await result.current.uploadFiles([file('a.txt')]); });

    expect(apiFetch).not.toHaveBeenCalled();
  });
});
