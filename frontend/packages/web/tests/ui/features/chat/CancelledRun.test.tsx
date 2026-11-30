import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { AgentActionGroupView } from '../../../../dist/features/chat/AgentActionGroupView.js';
import { AgentActivityView } from '../../../../dist/features/chat/AgentActivityView.js';

const activity = (status: 'running' | 'completed' | 'failed' | 'cancelled') => ({
  id: 'agent-activity',
  kind: 'activity' as const,
  sequence: 1,
  content: 'Run cancelled.',
  status,
});

describe('a run the person cancelled', () => {
  it('shows a neutral Cancelled badge on the activity group, never Failed', () => {
    const { container } = render(
      <AgentActionGroupView items={[activity('cancelled')]} isActive={false} toolCalls={[]} onApproveTool={() => undefined} />
    );

    expect(screen.getByText('Cancelled')).toBeInTheDocument();
    expect(screen.queryByText('Failed')).not.toBeInTheDocument();
    expect(container.querySelector('.action-group--cancelled')).not.toBeNull();
    // Neutral tone: not the red one.
    expect(container.querySelector('.lari-status-tag')?.getAttribute('data-tone')).toBe('neutral');
  });

  it('still shows Failed for a run that failed', () => {
    render(
      <AgentActionGroupView items={[activity('failed')]} isActive={false} toolCalls={[]} onApproveTool={() => undefined} />
    );

    expect(screen.getByText('Failed')).toBeInTheDocument();
    expect(screen.queryByText('Cancelled')).not.toBeInTheDocument();
  });

  it('says Run cancelled in the activity card with its own neutral state', () => {
    const { container } = render(<AgentActivityView item={activity('cancelled')} isStreaming={false} />);

    expect(screen.getByText('Run cancelled')).toBeInTheDocument();
    expect(container.querySelector('.agent-activity--cancelled')).not.toBeNull();
    expect(container.querySelector('.agent-activity--failed')).toBeNull();
  });
});
