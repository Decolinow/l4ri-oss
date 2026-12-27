import { act, renderHook, waitFor } from '@testing-library/react';
import { useState } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { useChatRunActions } from '../../../../src/features/chat/useChatRunActions';
import type { ChatMessage, ToolCall } from '../../../../src/types';

const call = (id: string, status: string) => ({ id, toolCallId: id, name: 'crm_update_company', status }) as unknown as ToolCall;

function setup() {
  const startRun = vi.fn().mockResolvedValue({ runId: 'r2', sessionId: 's1' });
  const approveTool = vi.fn().mockResolvedValue(undefined);
  const view = renderHook(({ isChatBusy }: { isChatBusy: boolean }) => {
    const [messages, setMessages] = useState<ChatMessage[]>([
      { id: 'a1', role: 'assistant', content: '', runId: 'r1', toolCalls: [call('t1', 'pending_approval')], timeline: [] },
    ]);
    const [input, setInput] = useState('change the sector to industry');
    const actions = useChatRunActions({
      messages, setMessages, input, setInput, isChatBusy, startRun, approveTool,
      attachmentState: { attachments: [], setAttachments: vi.fn(), images: [], setImages: vi.fn() },
      pendingQuestions: [], currentSessionId: 's1', chatAgents: [], selectedAgentId: 'automatic', maxInputCharacters: null,
      isThrottled: false, editing: null, voiceDraft: null, setVoiceDraft: vi.fn(), setAgentUsedBySession: vi.fn(),
      setInlineThreshold: vi.fn(), activeAssistantIdRef: { current: null }, jumpToEndRef: { current: false },
      sendCountRef: { current: 0 }, historySettledRef: { current: true },
    } as unknown as Parameters<typeof useChatRunActions>[0]);
    return { actions, messages, setMessages };
  }, { initialProps: { isChatBusy: true } });
  const settle = (status: string, more: ToolCall[] = []) => act(() => view.result.current.setMessages(
    (current) => current.map((message) => (message.id === 'a1' ? { ...message, toolCalls: [call('t1', status), ...more] } : message))));
  return { view, startRun, approveTool, settle };
}

describe('a change typed while a call waits for approval', () => {
  it('declines the call and, when the run ends without a new proposal, goes as the next message', async () => {
    const { view, startRun, approveTool, settle } = setup();
    await act(() => view.result.current.actions.handleSend());
    expect(approveTool.mock.calls[0][2]).toBe(false);
    settle('rejected');
    expect(startRun).not.toHaveBeenCalled();
    view.rerender({ isChatBusy: false });
    await waitFor(() => expect(startRun).toHaveBeenCalledTimes(1));
    expect(startRun.mock.calls[0][0].input).toBe('change the sector to industry');
    expect(view.result.current.messages.some((m) => m.role === 'user' && m.content === 'change the sector to industry')).toBe(true);
  });

  it('is only shown, not sent again, when the same run already proposes anew', async () => {
    const { view, startRun, settle } = setup();
    await act(() => view.result.current.actions.handleSend());
    settle('rejected', [call('t2', 'pending_approval')]);
    await waitFor(() => expect(view.result.current.messages.some((m) => m.role === 'user')).toBe(true));
    expect(startRun).not.toHaveBeenCalled();
  });
});
