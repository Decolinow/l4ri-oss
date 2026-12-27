import React from 'react';
import { act, render, screen, waitFor } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import BudgetProgressPanel from '../../../../dist/features/admin-budgets/BudgetProgressPanel.js';

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const baseReport = {
  generatedAtUtc: '2026-08-04T12:00:00Z',
  budgets: [
    {
      budgetId: 'budget-1',
      scope: 'Tenant',
      userId: null,
      agentId: null,
      limitType: 'Currency',
      limit: 100,
      currentSpend: 45.5,
      remaining: 54.5,
      usagePercentage: 0.455,
      period: 'Monthly',
      periodLabel: 'Monthly · August 2026',
      isBreached: false,
      isApproaching: false,
      currency: 'USD',
    },
    {
      budgetId: 'budget-2',
      scope: 'User',
      userId: 'user-1',
      agentId: 'agent-1',
      limitType: 'Tokens',
      limit: 2000,
      currentSpend: 1800,
      remaining: 200,
      usagePercentage: 0.9,
      period: 'Weekly',
      periodLabel: 'Weekly · from Aug 3',
      isBreached: false,
      isApproaching: true,
      currency: 'TOKENS',
    },
  ],
};

function mockFetchFor(report: unknown) {
  return vi.fn(async (input: RequestInfo | URL) => {
    const url = typeof input === 'string' ? input : input.toString();

    if (url.includes('/api/auth/status')) {
      return jsonResponse({
        requiresBootstrap: false,
        registrationEnabled: false,
        passwordRegistrationEnabled: true,
        googleAuthenticationEnabled: false,
        gitHubAuthenticationEnabled: false,
        googleConfigured: false,
        gitHubConfigured: false,
      });
    }

    if (url.includes('/api/admin/budgets/progress')) {
      return jsonResponse(report);
    }

    throw new Error(`Unexpected fetch call: ${url}`);
  });
}

describe('BudgetProgressPanel', () => {
  const originalFetch = global.fetch;
  const agents = [
    { id: 'agent-1', name: 'Support Bot', versionId: 'v1', description: '', systemPrompt: '', chatClientName: '', modelId: '', temperature: null, topP: null, topK: null, maxOutputTokens: null, isEnabled: true, toolNames: [], delegationTargetIds: [], knowledgeBases: [], tags: [], tenantId: 'default', createdAt: '', isShared: false, risk: 'ReadOnly', requiresApproval: false, requiredRoles: [], requiredProfiles: [] },
  ];

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('renders spend, remaining, period label, and agent names grouped by scope', async () => {
    global.fetch = mockFetchFor(baseReport) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel agents={agents} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Live budget progress')).toBeInTheDocument();
    expect(screen.getByText('Organization')).toBeInTheDocument();
    expect(screen.getByText('user-1')).toBeInTheDocument();
    expect(screen.getByText('Monthly · August 2026')).toBeInTheDocument();
    expect(screen.getByText('Weekly · from Aug 3')).toBeInTheDocument();
    expect(screen.getByText('agent: Support Bot')).toBeInTheDocument();
    expect(screen.getByText('46% used')).toBeInTheDocument();
    expect(screen.getAllByText(/remaining/)).toHaveLength(2);
    expect(screen.getByText('Within limit')).toBeInTheDocument();
  });

  it('groups an agent-scoped budget under its agent and explains a next call that is blocked before the limit', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [
        {
          budgetId: 'budget-agent',
          scope: 'Agent',
          scopeTarget: 'agent-1',
          userId: null,
          agentId: 'agent-1',
          limitType: 'Tokens',
          limit: 1000,
          currentSpend: 800,
          remaining: 200,
          usagePercentage: 0.8,
          period: 'Daily',
          periodLabel: 'Daily · Aug 4',
          isBreached: false,
          isApproaching: true,
          currency: 'TOKENS',
          estimatedNextCallTokens: 1200,
          heldTokens: 0,
          wouldBlockNextCall: true,
          blockingReason: 'Next call blocked: estimated 1,200 tokens > remaining 200 (used 800, held 0, limit 1000).',
        },
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel agents={agents} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Agent: Support Bot')).toBeInTheDocument();
    expect(screen.queryByText('Organization')).not.toBeInTheDocument();
    expect(screen.getByText('Next call blocked')).toBeInTheDocument();
    expect(screen.getByText(/Next call blocked: estimated 1,200 tokens > remaining 200/)).toBeInTheDocument();
    expect(screen.getByText('200 tokens remaining')).toBeInTheDocument();
    expect(screen.queryByText('Breached')).not.toBeInTheDocument();
  });

  const tokenBudget = (overrides: Record<string, unknown>) => ({
    budgetId: 'budget-estimate',
    scope: 'Tenant',
    userId: null,
    agentId: null,
    limitType: 'Tokens',
    limit: 10000,
    currentSpend: 2000,
    remaining: 8000,
    usagePercentage: 0.2,
    period: 'Monthly',
    periodLabel: 'Monthly · August 2026',
    isBreached: false,
    isApproaching: false,
    currency: 'TOKENS',
    ...overrides,
  });

  it('shows the estimated next call, the blocked agents and the held tokens of a token budget', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [
        tokenBudget({
          estimatedNextCallTokens: 2500,
          largestAgentEstimateTokens: 9000,
          agentsInScope: 12,
          agentsBlockedCount: 3,
          heldTokens: 400,
        }),
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/next call ≈ 2,500 tokens \(up to 9,000\)/)).toBeInTheDocument();
    expect(screen.getByText(/3 of 12 agents blocked/)).toBeInTheDocument();
    expect(screen.getByText(/400 tokens held by calls in flight/)).toBeInTheDocument();
    // The long explanation is written once, under the groups, not under every row.
    expect(screen.getAllByText(/Next-call figures are estimates/)).toHaveLength(1);
    expect(screen.getByText(/They are not measured/)).toBeInTheDocument();
    expect(screen.queryByText('Next call blocked')).not.toBeInTheDocument();
  });

  it('shows the estimated cost of the next call of a currency budget', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [
        {
          ...tokenBudget({ limitType: 'Currency', currency: 'USD', limit: 100, currentSpend: 10, remaining: 90 }),
          estimatedNextCallUsd: 0.4,
          agentsInScope: 2,
          agentsBlockedCount: 0,
        },
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/next call ≈ .*0\.40/)).toBeInTheDocument();
    expect(screen.getByText(/0 of 2 agents blocked/)).toBeInTheDocument();
    expect(screen.getByText(/the cheapest one for a cost budget/)).toBeInTheDocument();
  });

  it('shows no estimate line when no agent in scope has an estimate', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [tokenBudget({ estimatedNextCallTokens: null, agentsInScope: 0 })],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Within limit')).toBeInTheDocument();
    expect(screen.queryByText(/next call ≈/)).not.toBeInTheDocument();
    expect(screen.queryByText(/Next-call figures are estimates/)).not.toBeInTheDocument();
  });

  it('writes the estimate note once however many budgets have an estimate', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [
        tokenBudget({ budgetId: 'a', estimatedNextCallTokens: 100, agentsInScope: 1, agentsBlockedCount: 0 }),
        tokenBudget({ budgetId: 'b', scope: 'User', userId: 'user-1', estimatedNextCallTokens: 200, agentsInScope: 1, agentsBlockedCount: 0 }),
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/next call ≈ 100 tokens/)).toBeInTheDocument();
    expect(screen.getByText(/next call ≈ 200 tokens/)).toBeInTheDocument();
    expect(screen.getAllByText(/Next-call figures are estimates/)).toHaveLength(1);
  });

  it('shows the tokens icon on a token budget and the money icon on a cost budget, with the threshold class on the bar', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [
        tokenBudget({ budgetId: 'tokens-1', isApproaching: true, usagePercentage: 0.9 }),
        tokenBudget({ budgetId: 'money-1', limitType: 'Currency', currency: 'USD', limit: 100, currentSpend: 10, remaining: 90 }),
      ],
    }) as unknown as typeof fetch;

    const { container } = render(
      <AuthProvider>
        <BudgetProgressPanel onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Approaching limit');
    const rows = Array.from(container.querySelectorAll('.budget-progress__row'));
    expect(rows).toHaveLength(2);
    expect(rows[0].querySelector('.budget-progress__icon.anticon-field-number')).not.toBeNull();
    expect(rows[0].querySelector('.budget-progress__icon.anticon-dollar')).toBeNull();
    expect(rows[1].querySelector('.budget-progress__icon.anticon-dollar')).not.toBeNull();
    // The bar takes its colour from the threshold (brand, warning, error), never from antd's info colour.
    expect(rows[0].querySelector('.budget-progress__bar--approaching')).not.toBeNull();
    expect(rows[1].querySelector('.budget-progress__bar--healthy')).not.toBeNull();
  });

  it('marks breached and approaching budgets with distinct badges', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [
        {
          budgetId: 'budget-b',
          scope: 'Tenant',
          userId: null,
          agentId: null,
          limitType: 'Currency',
          limit: 100,
          currentSpend: 140,
          remaining: 0,
          usagePercentage: 1.4,
          period: 'Monthly',
          periodLabel: 'Monthly · August 2026',
          isBreached: true,
          isApproaching: false,
          currency: 'USD',
        },
        {
          budgetId: 'budget-a',
          scope: 'Tenant',
          userId: null,
          agentId: null,
          limitType: 'Currency',
          limit: 100,
          currentSpend: 90,
          remaining: 10,
          usagePercentage: 0.9,
          period: 'Monthly',
          periodLabel: 'Monthly · August 2026',
          isBreached: false,
          isApproaching: true,
          currency: 'USD',
        },
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Breached')).toBeInTheDocument();
    expect(screen.getByText('Approaching limit')).toBeInTheDocument();
  });

  it('shows an empty state when there are no active budgets', async () => {
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/No active budgets/)).toBeInTheDocument();
  });

  it('describes each budget by its scope and limit and never shows a raw guid as a label', async () => {
    const goneAgent = '3f2a9c1d-5b7e-4f10-8a2c-9d4e6b1a7c30';
    const bareUser = '8c4e1b7a-2d9f-4a63-b5e0-1f7a3c9d2e48';
    global.fetch = mockFetchFor({
      generatedAtUtc: '2026-08-04T12:00:00Z',
      budgets: [
        {
          budgetId: 'budget-tenant', scope: 'Tenant', userId: null, agentId: null, limitType: 'Tokens', limit: 1000000, currentSpend: 10,
          remaining: 999990, usagePercentage: 0.01, period: 'Monthly', periodLabel: 'Monthly · August 2026', isBreached: false, isApproaching: false, currency: 'TOKENS',
        },
        {
          budgetId: 'budget-user', scope: 'User', scopeTarget: 'ada-id', userId: 'ada-id', agentId: null, limitType: 'Currency', limit: 5, currentSpend: 1,
          remaining: 4, usagePercentage: 0.2, period: 'Weekly', periodLabel: 'Weekly · from Aug 3', isBreached: false, isApproaching: false, currency: 'USD',
        },
        {
          budgetId: 'budget-agent', scope: 'Agent', scopeTarget: goneAgent, userId: null, agentId: goneAgent, limitType: 'Tokens', limit: 5000, currentSpend: 10,
          remaining: 4990, usagePercentage: 0.002, period: 'Daily', periodLabel: 'Daily · Aug 4', isBreached: false, isApproaching: false, currency: 'TOKENS',
        },
        {
          budgetId: 'budget-ghost-user', scope: 'User', scopeTarget: bareUser, userId: bareUser, agentId: null, limitType: 'Tokens', limit: 100, currentSpend: 1,
          remaining: 99, usagePercentage: 0.01, period: 'Daily', periodLabel: 'Daily · Aug 4', isBreached: false, isApproaching: false, currency: 'TOKENS',
        },
      ],
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <BudgetProgressPanel
          agents={agents}
          users={[{ userId: 'ada-id', userName: 'ada', displayName: '' } as never]}
          onError={() => undefined}
        />
      </AuthProvider>
    );

    expect(await screen.findByText('Organization monthly, 1,000,000 tokens')).toBeInTheDocument();
    expect(screen.getByText('User ada weekly, US$ 5.00')).toBeInTheDocument();
    expect(screen.getByText('Agent unknown agent 3f2a9c1d daily, 5,000 tokens')).toBeInTheDocument();
    expect(screen.getByText('Agent: unknown agent 3f2a9c1d')).toBeInTheDocument();
    expect(screen.getByText('unknown user 8c4e1b7a')).toBeInTheDocument();
    expect(document.body.textContent).not.toContain(goneAgent);
    expect(document.body.textContent).not.toContain(bareUser);
  });

  it('reads the report again when the budgets change, with no refresh button', async () => {
    const fetchMock = mockFetchFor(baseReport);
    global.fetch = fetchMock as unknown as typeof fetch;
    const panel = (signal: number) => (
      <AuthProvider>
        <BudgetProgressPanel refreshSignal={signal} onError={() => undefined} />
      </AuthProvider>
    );

    const view = render(panel(0));

    await screen.findByText('Live budget progress');
    const progressCalls = () => fetchMock.mock.calls.filter(
      ([input]) => String(input).includes('/api/admin/budgets/progress')
    );
    expect(progressCalls()).toHaveLength(1);
    expect(screen.queryByRole('button', { name: /Refresh/i })).toBeNull();

    await act(async () => {
      view.rerender(panel(1));
    });

    await waitFor(() => expect(progressCalls()).toHaveLength(2));
  });
});
