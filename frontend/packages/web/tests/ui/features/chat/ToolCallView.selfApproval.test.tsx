import { render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { authContextObject } from '../../../../src/app/authContextObject';
import { ToolCallView } from '../../../../src/features/chat/ToolCallView';
import type { ToolCall } from '../../../../src/types';

const pending = (overrides: Partial<ToolCall>): ToolCall => ({
  id: 'c1', toolName: 'home.act_high', arguments: '{}', sequence: 1, status: 'pending_approval', ...overrides,
});

describe('approval card', () => {
  it('offers only Deny to the requester of an action another person has to approve', () => {
    render(<ToolCallView tool={pending({ requesterMayApprove: false })} onApprove={vi.fn()} />);
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Deny' })).toBeTruthy();
    expect(screen.getByText(/someone else/i)).toBeTruthy();
  });

  it('shows the memory that would be forgotten', async () => {
    const apiFetch = vi.fn().mockResolvedValue({ ok: true, json: async () => [{ id: 'm1', excerpt: 'Prefers tea' }] });
    render(
      <authContextObject.Provider value={{ apiFetch }}>
        <ToolCallView tool={pending({ toolName: 'delete_memory', arguments: '{"memoryId":"m1"}' })} onApprove={vi.fn()} />
      </authContextObject.Provider>,
    );
    await waitFor(() => expect(screen.getByText('Prefers tea')).toBeTruthy());
  });
});
