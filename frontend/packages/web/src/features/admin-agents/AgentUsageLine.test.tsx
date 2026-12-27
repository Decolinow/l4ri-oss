import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { AgentUsageLine, isNeverUsed } from './AgentUsageLine';

const usage = { agentId: 'a', toolsNeedingApproval: 3, known: true, lastRunAt: null, runsLast30Days: 0 };

describe('agent usage in the list', () => {
  it('says when an agent was never used', () => {
    render(<AgentUsageLine usage={usage} />);
    expect(screen.getByText('Never used')).toBeTruthy();
    expect(isNeverUsed(usage)).toBe(true);
  });

  it('does not call an agent unused when the server cannot tell', () => {
    expect(isNeverUsed({ ...usage, known: false })).toBe(false);
  });

  it('counts the runs of the last 30 days', () => {
    const { container } = render(<AgentUsageLine usage={{ ...usage, lastRunAt: '2027-01-01T00:00:00Z', runsLast30Days: 41 }} now={Date.parse('2027-01-03T00:00:00Z')} />);
    expect(container.textContent).toContain('41 runs in 30 days');
    expect(container.textContent).not.toContain('Never used');
  });
});
