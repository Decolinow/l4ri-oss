import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ToolCallView } from '../../../../dist/features/chat/ToolCallView.js';
import type { ToolCall } from '../../../../dist/types/index.js';

const tool: ToolCall = {
  id: 'call-1',
  toolName: 'animate_image',
  arguments: '{}',
  sequence: 1,
  status: 'pending_approval',
  approvalRequirement: {
    title: 'Confirm the rights to this picture',
    notice: 'The video is labelled as AI.',
    fields: [
      { name: 'rightsConfirmed', label: 'I hold the rights to it', type: 'Boolean', required: true },
      { name: 'subjectKind', label: 'Who is in it', type: 'Choice', required: true, options: [{ value: 'self', label: 'Me' }] },
    ],
  },
};

describe('ToolCallView approval statements', () => {
  it('keeps Approve disabled until the required statements are made, then sends them', () => {
    const onApprove = vi.fn();
    render(<ToolCallView tool={tool} onApprove={onApprove} />);
    const approve = screen.getByRole('button', { name: 'Approve' });

    expect(screen.getByText('The video is labelled as AI.')).toBeTruthy();
    expect(approve).toHaveProperty('disabled', true);
    fireEvent.click(screen.getByRole('checkbox'));
    expect(approve).toHaveProperty('disabled', true);
    fireEvent.click(screen.getByRole('radio', { name: 'Me' }));
    fireEvent.click(approve);

    expect(onApprove).toHaveBeenCalledWith(true, { rightsConfirmed: 'true', subjectKind: 'self' });
  });

  it('lets a person deny without making any statement', () => {
    const onApprove = vi.fn();
    render(<ToolCallView tool={tool} onApprove={onApprove} />);

    fireEvent.click(screen.getByRole('button', { name: 'Deny' }));
    expect(onApprove).not.toHaveBeenCalled();
    fireEvent.change(screen.getByRole('textbox'), { target: { value: 'Wrong amount' } });
    fireEvent.click(screen.getByRole('button', { name: 'Deny' }));

    expect(onApprove).toHaveBeenCalledWith(false, { reason: 'Wrong amount' });
  });
});
