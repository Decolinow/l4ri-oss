import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { ToolCallView } from '../../../../dist/features/chat/ToolCallView.js';
import type { ToolCall } from '../../../../dist/types/index.js';

const tool: ToolCall = {
  id: 'call-1',
  toolName: 'animate_image',
  arguments: '{"voicePreset":"woman"}',
  sequence: 1,
  status: 'pending_approval',
  approvalRequirement: {
    title: 'Create a video',
    fields: [{ name: 'voice', label: 'Which voice?', type: 'Choice', required: false, options: [{ value: 'male', label: 'A man' }] }],
  },
};

const context = { tenantId: null, roles: [], permissions: [], enabledBackendModules: [] };

describe('ToolCallView host part of an approval', () => {
  it('shows it inside the approval, with the arguments and the statements made so far', () => {
    const renderApprovalExtra = vi.fn(({ values }) => <span>extra for {values.voice ?? 'none'}</span>);
    const onApprove = vi.fn();
    render(
      <FrontendHostProvider value={{ path: '/chat', context, chat: { renderApprovalExtra } }}>
        <ToolCallView tool={tool} onApprove={onApprove} />
      </FrontendHostProvider>,
    );

    expect(screen.getByText('extra for none').closest('.approval')).not.toBeNull();
    expect(renderApprovalExtra).toHaveBeenLastCalledWith({ toolName: 'animate_image', arguments: { voicePreset: 'woman' }, values: {} });
    fireEvent.click(screen.getByRole('radio', { name: 'A man' }));
    expect(screen.getByText('extra for male')).toBeTruthy();
    expect(onApprove).not.toHaveBeenCalled();
  });

  it('keeps the approval when the host function throws', () => {
    render(
      <FrontendHostProvider value={{ path: '/chat', context, chat: { renderApprovalExtra: () => { throw new Error('boom'); } } }}>
        <ToolCallView tool={tool} onApprove={vi.fn()} />
      </FrontendHostProvider>,
    );

    expect(screen.getByRole('button', { name: 'Approve' })).toBeTruthy();
  });
});
