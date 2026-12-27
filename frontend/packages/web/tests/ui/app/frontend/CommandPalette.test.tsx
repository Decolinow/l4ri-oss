import React from 'react';
import { afterEach, expect, test, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { CommandPalette } from '../../../../dist/app/frontend/CommandPalette.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';

const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch, profile: { roles: ['Administrator'], permissions: [] } }),
}));

const Screen = () => null;
const registry = new FrontendModuleRegistry([{
  id: 'm', version: '1.0.0', label: 'M',
  navigationGroups: [{ id: 'g', label: 'Group' }],
  navigation: [{ id: 'budgets-nav', label: 'Budgets', group: 'g', routeId: 'budgets' }],
  routes: [{ id: 'budgets', path: '/budgets', screen: Screen }],
}]);
const context = { tenantId: 't', roles: ['Administrator'], permissions: [], enabledBackendModules: [] };

const json = (body: unknown) => ({ ok: true, json: async () => body }) as Response;

afterEach(() => { cleanup(); apiFetch.mockReset(); });

test('Ctrl+K opens the palette, finds a page and agent, and Enter goes there', async () => {
  apiFetch.mockImplementation(async (url: string) => {
    if (url === '/api/lari/agents') return json([{ id: 'a1', name: 'Support Bot' }]);
    if (url.startsWith('/api/lari/runs')) return json({ items: [{ runId: 'r1', agentName: 'Support Bot', state: 'Completed' }] });
    return json([]);
  });
  const navigate = vi.fn();
  render(
    <FrontendHostProvider value={{ context, path: '/', registry }}>
      <CommandPalette navigate={navigate} />
    </FrontendHostProvider>,
  );
  expect(screen.queryByRole('combobox')).toBeNull();

  fireEvent.keyDown(document, { key: 'k', ctrlKey: true });
  const box = await screen.findByRole('combobox', { name: /Search pages/ });
  expect(await screen.findByRole('option', { name: /Support Bot run/ })).toBeInTheDocument();

  fireEvent.change(box, { target: { value: 'budg' } });
  expect(screen.getAllByRole('option')).toHaveLength(1);
  fireEvent.keyDown(box, { key: 'Enter' });
  expect(navigate).toHaveBeenCalledWith('/budgets');
  await waitFor(() => expect(screen.queryByRole('combobox')).toBeNull());
});
