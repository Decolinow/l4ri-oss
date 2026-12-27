import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { BudgetsTab } from '../../../../dist/features/admin-budgets/BudgetsTab.js';

function jsonResponse(body: unknown) {
  return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as Response;
}

const authStatus = {
  requiresBootstrap: false,
  registrationEnabled: false,
  passwordRegistrationEnabled: true,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  googleConfigured: false,
  gitHubConfigured: false,
};

const moneyBudget = {
  id: 'budget-money', tenantId: 'default', userId: null, agentId: null, limitType: 'Currency' as const, limit: 100,
  period: 'Monthly' as const, alertThreshold: 0.7, isActive: true, currency: 'USD',
};
const tokenBudget = {
  id: 'budget-tokens', tenantId: 'default', userId: null, agentId: null, limitType: 'Tokens' as const, limit: 5000,
  period: 'Daily' as const, alertThreshold: 0.8, isActive: false, currency: 'TOKENS', maxTokensTotal: 5000,
};

function renderTab(budgets: unknown[] = []) {
  global.fetch = vi.fn(async (input: RequestInfo | URL) => {
    const url = typeof input === 'string' ? input : input.toString();
    if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
    throw new Error(`Unexpected fetch call: ${url}`);
  }) as unknown as typeof fetch;
  return render(
    <AuthProvider>
      <BudgetsTab
        budgets={budgets as never}
        onBudgetsChange={() => undefined}
        users={[]}
        agents={[]}
        onNotice={() => undefined}
        onError={() => undefined}
      />
    </AuthProvider>,
  );
}

describe('BudgetsTab dialog', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('puts "Budget active" in the body next to the consumption alert, not in the footer', async () => {
    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /New budget/i }));
    const dialog = await screen.findByRole('dialog');

    const toggle = within(dialog).getByRole('switch', { name: 'Budget active' });
    const footer = dialog.querySelector('.lari-form-footer') as HTMLElement;
    expect(footer).not.toContainElement(toggle);
    expect(within(footer).getAllByRole('button').map((button) => button.textContent?.trim())).toEqual(['Cancel', 'Save budget']);
    // The consumption alert and the status share one grid row, so no column is left orphaned.
    const alert = within(dialog).getByLabelText('Consumption alert');
    expect(alert.closest('.lari-form-grid')).toContainElement(toggle);
  });

  it('blocks Save and shows an inline error for a limit that is not a number, instead of sending 0, NaN or null', async () => {
    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /New budget/i }));
    const dialog = await screen.findByRole('dialog');
    const limit = within(dialog).getByRole('textbox', { name: /Limit/ });

    fireEvent.change(limit, { target: { value: '.' } });
    fireEvent.blur(limit);

    expect(await within(dialog).findByText(/Enter a number such as 1500/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Save budget/ })).toBeDisabled();
    expect(limit).toHaveAttribute('aria-invalid', 'true');

    fireEvent.change(limit, { target: { value: '1,500.5' } });
    expect(within(dialog).queryByText(/Enter a number such as 1500/)).not.toBeInTheDocument();
    expect(limit).not.toHaveAttribute('aria-invalid', 'true');
  });

  it('keeps Delete on the left of the footer and Cancel then the primary action on the right', async () => {
    renderTab([moneyBudget]);
    fireEvent.click(await screen.findByRole('button', { name: /^Edit / }));
    const dialog = await screen.findByRole('dialog');

    const footer = dialog.querySelector('.lari-form-footer') as HTMLElement;
    expect(footer.querySelector('.lari-form-footer__start')).toContainElement(within(footer).getByRole('button', { name: 'Delete budget' }));
    const actions = footer.querySelector('.lari-form-footer__actions') as HTMLElement;
    expect(within(actions).getAllByRole('button').map((button) => button.textContent?.trim())).toEqual(['Cancel', 'Save budget']);
    expect(within(dialog).getByRole('switch', { name: 'Budget active' })).toBeChecked();
  });

  it('shows the consumption alert as a percentage with a "%" suffix and a short hint', async () => {
    renderTab([moneyBudget]);
    fireEvent.click(await screen.findByRole('button', { name: /^Edit / }));
    const dialog = await screen.findByRole('dialog');

    const alert = within(dialog).getByLabelText('Consumption alert');
    expect(alert).toHaveValue(70);
    expect(alert.closest('.ant-input-affix-wrapper')).toHaveTextContent('%');
    expect(alert).toHaveAccessibleDescription('Warn at this share of the limit.');
  });

  it('explains the execution policy in the quiet note callout, not in a coloured block', async () => {
    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /New budget/i }));
    const dialog = await screen.findByRole('dialog');

    const note = within(dialog).getByText('Execution policy').closest('.lari-alert');
    expect(note).toHaveClass('lari-alert--note');
  });

  it('shows the tokens icon on token budgets and the money icon on cost budgets', async () => {
    const { container } = renderTab([moneyBudget, tokenBudget]);
    await screen.findByText('Monthly');

    const rows = Array.from(container.querySelectorAll('.lari-dt-row'));
    const moneyRow = rows.find((row) => row.textContent?.includes('Monthly'))!;
    const tokenRow = rows.find((row) => row.textContent?.includes('Daily'))!;
    expect(moneyRow.querySelector('.entity-card__icon .anticon-dollar')).not.toBeNull();
    expect(moneyRow.querySelector('.entity-card__icon .anticon-field-number')).toBeNull();
    expect(tokenRow.querySelector('.entity-card__icon .anticon-field-number')).not.toBeNull();
    expect(tokenRow.querySelector('.entity-card__icon .anticon-dollar')).toBeNull();
  });
});

describe('BudgetsTab with no budget', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('shows one warning with the monthly preset and saves US$50 a month only after the form is confirmed', async () => {
    const posted: unknown[] = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      if (url.endsWith('/api/admin/budgets') && init?.method === 'POST') {
        posted.push(JSON.parse(String(init.body)));
        return jsonResponse({ ...moneyBudget, id: 'created', limit: 50 });
      }
      throw new Error(`Unexpected fetch call: ${url}`);
    }) as unknown as typeof fetch;
    const onBudgetsChange = vi.fn();
    render(
      <AuthProvider>
        <BudgetsTab budgets={[]} onBudgetsChange={onBudgetsChange} users={[]} agents={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>,
    );

    expect(await screen.findByText(/No limit for agent runs\./)).toBeInTheDocument();
    expect(screen.queryByText(/No limit configured/)).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Set a monthly limit' }));
    expect(await screen.findByRole('dialog')).toBeInTheDocument();
    expect(posted).toHaveLength(0);
    fireEvent.click(screen.getByRole('button', { name: /Save budget/ }));

    await vi.waitFor(() => expect(onBudgetsChange).toHaveBeenCalled());
    expect(posted[0]).toMatchObject({ limitType: 'Currency', limit: 50, period: 'Monthly', currency: 'USD', isActive: true, userId: null, agentId: null });
  });

  it('shows no warning once a budget exists', async () => {
    global.fetch = vi.fn(async () => jsonResponse(authStatus)) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <BudgetsTab budgets={[moneyBudget] as never} onBudgetsChange={() => undefined} users={[]} agents={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>,
    );
    await screen.findByText('Monthly');
    expect(screen.queryByText(/No limit for agent runs\./)).not.toBeInTheDocument();
  });
});
