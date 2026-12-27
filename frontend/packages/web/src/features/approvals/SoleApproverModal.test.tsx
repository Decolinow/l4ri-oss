import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { SoleApproverModal } from './SoleApproverModal';
import type { PendingApproval } from './approvalsApi';

const approval = { runId: 'r', toolCallId: 'c', toolName: 'unlock', argumentsSummary: 'kitchen door' } as PendingApproval;

describe('approving one\'s own request', () => {
  it('asks for a code and a reason before it can be sent', () => {
    const onApprove = vi.fn();
    render(<SoleApproverModal approval={approval} busy={false} error={null} onApprove={onApprove} onClose={() => undefined} />);
    const send = screen.getByRole('button', { name: 'Approve tool call' }) as HTMLButtonElement;
    expect(send.disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Code from your authenticator app'), { target: { value: '123456' } });
    fireEvent.change(screen.getByLabelText('Why are you approving your own request?'), { target: { value: 'Arriving home' } });
    fireEvent.click(send);
    expect(onApprove).toHaveBeenCalledWith('123456', 'Arriving home');
  });
});
