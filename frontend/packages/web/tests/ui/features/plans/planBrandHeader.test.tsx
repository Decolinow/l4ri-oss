import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { PlanListPage } from '../../../../dist/features/plans/PlanListPage.js';

const auth = vi.hoisted(() => ({ apiFetch: vi.fn(), profile: { permissions: ['lari.plans.manage'], roles: ['Administrator'] }, accessToken: 'token' }));
vi.mock('../../../../dist/app/AuthContext.js', () => ({ useAuth: () => auth }));
vi.mock('../../../../dist/app/frontend/frontendHostContext.js', async (original) => ({
  ...(await original<Record<string, unknown>>()),
  useFrontendHost: () => ({ path: '/plans', context: {}, chat: { getRunHeaders: () => ({ 'X-Lari-Brand-Id': 'brand-1' }) } }),
}));

afterEach(cleanup);

test('creating a plan sends the brand of the host with it', async () => {
  auth.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => new Response(
    JSON.stringify(init?.method === 'POST' ? { id: 'plan-1', status: 'Draft', tasks: [] } : { items: [], total: 0 }),
    { status: 200, headers: { 'Content-Type': 'application/json' } },
  ));
  const onOpen = vi.fn();
  render(<PlanListPage onOpenPlan={onOpen} />);
  fireEvent.click((await screen.findAllByRole('button', { name: 'New plan' }))[0]);
  fireEvent.change(screen.getByRole('textbox', { name: 'Goal' }), { target: { value: 'Launch the campaign' } });
  fireEvent.click(screen.getByRole('button', { name: 'Create plan' }));

  await waitFor(() => expect(onOpen).toHaveBeenCalledWith('plan-1'));
  const [, init] = auth.apiFetch.mock.calls.find(([, options]) => options?.method === 'POST')!;
  expect(init.headers).toMatchObject({ 'X-Lari-Brand-Id': 'brand-1', 'Content-Type': 'application/json' });
});
