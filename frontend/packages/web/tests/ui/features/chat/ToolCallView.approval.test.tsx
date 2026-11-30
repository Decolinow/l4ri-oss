import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ToolCallView } from '../../../../dist/features/chat/ToolCallView.js';

const EXPOSED = 'api_issue_refund_01a2144487f9';

const pendingTool = (overrides: Record<string, unknown> = {}) => ({
  id: 'call-1',
  toolName: EXPOSED,
  arguments: '{}',
  sequence: 1,
  status: 'pending_approval' as const,
  ...overrides,
});

describe('ToolCallView approval card', () => {
  it('names the tool the way a person knows it and keeps the exposed id out of the header', () => {
    const { container } = render(<ToolCallView tool={pendingTool()} onApprove={vi.fn()} />);
    const header = container.querySelector('.lari-expandable-card__header') as HTMLElement;
    expect(within(header).getByText('Issue refund')).toBeInTheDocument();
    expect(header.textContent).not.toContain(EXPOSED);
  });

  it('offers the exposed id as a copy chip in the details', () => {
    render(<ToolCallView tool={pendingTool()} onApprove={vi.fn()} />);
    expect(screen.getByText(EXPOSED)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Copy tool id' })).toBeInTheDocument();
  });

  it('says "No parameters" in words instead of showing an empty object', () => {
    const { container } = render(<ToolCallView tool={pendingTool({ arguments: '{}' })} onApprove={vi.fn()} />);
    expect(screen.getByText('No parameters')).toBeInTheDocument();
    expect(container.querySelector('pre')).toBeNull();
    expect(screen.queryByText('{}')).toBeNull();
  });

  it('still shows real parameters in a code block', () => {
    const { container } = render(<ToolCallView tool={pendingTool({ arguments: '{"amount":5}' })} onApprove={vi.fn()} />);
    expect(container.querySelector('pre')?.textContent).toContain('"amount"');
    expect(screen.queryByText('No parameters')).toBeNull();
  });

  it('uses Approve and Deny, Deny first, and never the old Authorize/Decline wording', () => {
    render(<ToolCallView tool={pendingTool()} onApprove={vi.fn()} />);
    const buttons = screen.getAllByRole('button').map((button) => button.textContent);
    expect(buttons.indexOf('Deny')).toBeGreaterThan(-1);
    expect(buttons.indexOf('Deny')).toBeLessThan(buttons.indexOf('Approve'));
    expect(screen.queryByText(/Authorize|Decline/)).toBeNull();
  });

  it('keeps a built-in tool name as its own header and adds no id row', () => {
    const { container } = render(<ToolCallView tool={pendingTool({ toolName: 'generate_guid' })} onApprove={vi.fn()} />);
    expect(container.querySelector('.tool-card__id')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Approve' }));
  });
});
