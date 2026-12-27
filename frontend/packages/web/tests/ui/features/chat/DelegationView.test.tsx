import React from 'react';
import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { DelegationView } from '../../../../dist/features/chat/DelegationView.js';
import type { ChatTimelineItem, ToolCall } from '../../../../dist/types/index.js';

function delegationItem(overrides: Partial<ChatTimelineItem> = {}): ChatTimelineItem {
  return {
    id: 'delegation-child-1',
    kind: 'delegation',
    sequence: 1,
    runId: 'child-1',
    agentName: 'Insights Assistant',
    status: 'running',
    ...overrides,
  };
}

function toolCall(overrides: Partial<ToolCall> = {}): ToolCall {
  return {
    id: 'child-1:call-1',
    toolCallId: 'call-1',
    toolName: 'search_registry',
    arguments: '{}',
    sequence: 2,
    status: 'completed',
    ...overrides,
  };
}

describe('DelegationView', () => {
  it('shows the delegated agent name and its own streamed content', () => {
    render(
      <DelegationView
        item={delegationItem({ content: 'Found the company records.' })}
        isStreaming
        toolCalls={[]}
        onApproveTool={vi.fn()}
      />
    );
    expect(screen.getByText('Insights Assistant')).toBeInTheDocument();
    expect(screen.getByText('Found the company records.')).toBeInTheDocument();
  });

  it("renders a nested tool call as its own card, resolved from the message's toolCalls list", () => {
    const call = toolCall();
    const item = delegationItem({
      children: [{ id: 'tool-child-1:call-1', kind: 'tool', sequence: 2, toolCallId: call.id }],
    });

    render(<DelegationView item={item} isStreaming={false} toolCalls={[call]} onApproveTool={vi.fn()} />);

    expect(screen.getByText('search_registry')).toBeInTheDocument();
  });

  it('renders agent activity according to child sequence, after an earlier tool', () => {
    const call = toolCall({ id: 'child-1:call-1', sequence: 2 });
    const item = delegationItem({
      content: 'The balance is $10,000.',
      sequence: 1,
      children: [
        { id: 'tool-child-1:call-1', kind: 'tool', sequence: 2, toolCallId: call.id },
        { id: 'content-child-1-4', kind: 'content', sequence: 4, content: 'The balance is $10,000.' },
      ],
    });

    const { container } = render(
      <DelegationView item={item} isStreaming={false} toolCalls={[call]} onApproveTool={vi.fn()} />
    );

    const details = container.querySelector('.delegation-card__details')!;
    const tool = details.querySelector('.tool-card')!;
    const answer = screen.getByText('The balance is $10,000.');
    expect(tool.compareDocumentPosition(answer) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('recurses into a nested delegation child as its own DelegationView', () => {
    const grandchild = delegationItem({
      id: 'delegation-child-2',
      runId: 'child-2',
      agentName: 'Researcher',
      status: 'completed',
      content: 'Corporate data found.',
    });
    const child = delegationItem({ children: [grandchild] });

    render(<DelegationView item={child} isStreaming={false} toolCalls={[]} onApproveTool={vi.fn()} />);

    expect(screen.getByText('Insights Assistant')).toBeInTheDocument();
    expect(screen.getByText('Researcher')).toBeInTheDocument();
    expect(screen.getByText('Corporate data found.')).toBeInTheDocument();
  });

  it('threads tool approval through to the callback with the resolved ToolCall', () => {
    const call = toolCall({ status: 'pending_approval' });
    const item = delegationItem({
      children: [{ id: 'tool-child-1:call-1', kind: 'tool', sequence: 2, toolCallId: call.id }],
    });
    const onApproveTool = vi.fn();

    render(<DelegationView item={item} isStreaming={false} toolCalls={[call]} onApproveTool={onApproveTool} />);
    fireEvent.click(screen.getByRole('button', { name: /approve/i }));

    expect(onApproveTool).toHaveBeenCalledWith(call, true, undefined);
  });
});
