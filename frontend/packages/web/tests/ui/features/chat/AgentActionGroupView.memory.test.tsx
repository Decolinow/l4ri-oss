import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { AgentActionGroupView } from '../../../../src/features/chat/AgentActionGroupView';
import type { ChatTimelineItem, ToolCall } from '../../../../src/types';

describe('memory tools in the steps card', () => {
  it.each([
    ['save_memory', 'Saved a memory'],
    ['search_memory', 'Searched memories'],
    ['delete_memory', 'Forgot a memory'],
  ])('a finished %s reads as a sentence', (toolName, sentence) => {
    const call = { id: 'c1', toolName, status: 'completed', arguments: '{}' } as unknown as ToolCall;
    const item = { id: 'i1', kind: 'tool', toolCallId: 'c1', sequence: 1, status: 'completed' } as ChatTimelineItem;

    render(<AgentActionGroupView items={[item]} isActive={false} toolCalls={[call]} onApproveTool={() => undefined} />);

    expect(screen.getByText(sentence)).toBeInTheDocument();
  });
});
