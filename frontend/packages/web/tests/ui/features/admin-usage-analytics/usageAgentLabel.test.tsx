import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, it, expect } from 'vitest';
import {
  UNATTRIBUTED_AGENT_LABEL,
  UsageAgentCell,
  describeUsageAgent,
  shortId,
} from '../../../../dist/features/admin-usage-analytics/usageAgentLabel.js';
import {
  budgetAgentLabel,
  budgetUserLabel,
  describeBudgetLabel,
} from '../../../../dist/features/admin-budgets/budgetLabel.js';

const GUID = '3f2a9c1d-5b7e-4f10-8a2c-9d4e6b1a7c30';

describe('describeUsageAgent', () => {
  it('uses the name the report resolved for an existing agent', () => {
    expect(describeUsageAgent({ agentId: GUID, agentName: 'Ops assistant', deleted: false }))
      .toEqual({ text: 'Ops assistant', deleted: false, id: GUID });
  });

  it('keeps the snapshot name of a deleted agent and flags it', () => {
    expect(describeUsageAgent({ agentId: GUID, agentName: 'lari-demo-tmp-hooks', deleted: true }))
      .toEqual({ text: 'lari-demo-tmp-hooks', deleted: true, id: GUID });
  });

  it('shows "unknown agent" and the short id when nobody knows the name, never the guid', () => {
    const label = describeUsageAgent({ agentId: GUID, agentName: null, deleted: true });
    expect(label.text).toBe('unknown agent 3f2a9c1d');
    expect(label.text).not.toContain(GUID);
    expect(describeUsageAgent({ agentId: GUID, agentName: '  ', deleted: true }).text).toBe('unknown agent 3f2a9c1d');
  });

  it('keeps the unattributed bucket apart', () => {
    expect(describeUsageAgent({ agentId: null })).toEqual({ text: UNATTRIBUTED_AGENT_LABEL, deleted: false });
    expect(describeUsageAgent({ agentId: '' }).text).toBe(UNATTRIBUTED_AGENT_LABEL);
  });

  it('shortens ids to eight characters', () => {
    expect(shortId(GUID)).toBe('3f2a9c1d');
    expect(shortId('abc')).toBe('abc');
  });
});

describe('UsageAgentCell', () => {
  it('renders a deleted agent muted with a (deleted) suffix and an existing one plain', () => {
    render(
      <div>
        <UsageAgentCell agent={{ agentId: GUID, agentName: 'Old agent', deleted: true }} />
        <UsageAgentCell agent={{ agentId: 'other', agentName: 'Live agent', deleted: false }} />
      </div>
    );

    const deleted = screen.getByText('Old agent (deleted)');
    expect(deleted.className).toContain('usage-agent--deleted');
    const live = screen.getByText('Live agent');
    expect(live.className).not.toContain('usage-agent--deleted');
    expect(live.textContent).not.toContain('(deleted)');
  });
});

describe('budget labels', () => {
  const agents = [{ id: 'agent-1', name: 'Support Bot' }];
  const users = [{ userId: 'u-1', userName: 'ada', displayName: '' }];

  it('names the agent of a budget or shows unknown agent and the short id', () => {
    expect(budgetAgentLabel('agent-1', agents)).toBe('Support Bot');
    expect(budgetAgentLabel(GUID, agents)).toBe('unknown agent 3f2a9c1d');
  });

  it('names the user of a budget, keeps readable ids and hides bare guids', () => {
    expect(budgetUserLabel('u-1', users)).toBe('ada');
    expect(budgetUserLabel('jdoe', users)).toBe('jdoe');
    expect(budgetUserLabel(GUID, users)).toBe('unknown user 3f2a9c1d');
  });

  it('describes a budget by its scope and limit, without the id', () => {
    expect(describeBudgetLabel({ scope: 'Tenant', period: 'Monthly', limit: '1,000,000 tokens' })).toBe('Organization monthly, 1,000,000 tokens');
    expect(describeBudgetLabel({ scope: 'User', target: 'ada', period: 'Weekly', limit: '$5.00' })).toBe('User ada weekly, $5.00');
    expect(describeBudgetLabel({ scope: 'Agent', target: 'Support Bot', period: 'Daily', limit: '5,000 tokens' })).toBe('Agent Support Bot daily, 5,000 tokens');
  });
});
