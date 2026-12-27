import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SystemStatusPanel from '../../../../dist/features/admin-status/SystemStatusPanel.js';
import { statusReport } from './statusReportFixture.js';

function jsonResponse(body: unknown) {
  return { ok: true, status: 200, headers: new Headers(), json: async () => body } as Response;
}

describe('Status with no budget', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function renderWith(report: unknown, onOpenBudgets?: () => void) {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false, registrationEnabled: false });
      if (url.endsWith('/api/admin/system/status')) return jsonResponse(report);
      return jsonResponse([]);
    }) as unknown as typeof fetch;
    return render(
      <AuthProvider>
        <SystemStatusPanel
          agents={[]}
          budgets={[]}
          modules={[]}
          ragCollections={[]}
          users={[]}
          onModulesChange={() => undefined}
          onError={() => undefined}
          onOpenBudgets={onOpenBudgets}
        />
      </AuthProvider>,
    );
  }

  it('warns that agent runs have no limit instead of saying all is fine, with a way to create a budget', async () => {
    const onOpenBudgets = vi.fn();
    renderWith({ ...statusReport, attention: [], budgets: { active: 0, breached: 0 } }, onOpenBudgets);

    expect(await screen.findByText(/No limit for agent runs\./)).toBeInTheDocument();
    expect(screen.queryByText('Everything is working')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Create a budget' }));
    expect(onOpenBudgets).toHaveBeenCalledTimes(1);
  });

  it('keeps the all-clear message when a budget is active', async () => {
    renderWith({ ...statusReport, attention: [], budgets: { active: 2, breached: 0 } });

    expect(await screen.findByText('Everything is working')).toBeInTheDocument();
    expect(screen.queryByText(/No limit for agent runs\./)).not.toBeInTheDocument();
  });
});
