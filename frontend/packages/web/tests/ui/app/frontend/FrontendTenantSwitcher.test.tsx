import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { FrontendNavigationSidebar } from '../../../../dist/app/frontend/FrontendNavigationSidebar.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import type { FrontendContext, LariFrontendModule } from '../../../../dist/app/frontend/frontendContracts.js';

const authState = vi.hoisted(() => ({ value: null as unknown }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => {
    if (!authState.value) throw new Error('useAuth must be used inside AuthProvider.');
    return authState.value;
  },
}));

const EmptyScreen = () => null;
const modules: readonly LariFrontendModule[] = [
  {
    id: 'alpha',
    version: '1.0.0',
    label: 'Alpha',
    navigationGroups: [{ id: 'alpha', label: 'Alpha', order: 10 }],
    navigation: [{ id: 'alpha-home-nav', label: 'Home', group: 'alpha', routeId: 'alpha-home' }],
    routes: [{ id: 'alpha-home', path: '/alpha', screen: EmptyScreen }],
  },
];
const context: FrontendContext = { tenantId: 'default', roles: [], permissions: [], enabledBackendModules: [] };

const tenants = [
  { tenantId: 'default', displayName: 'Default tenant', isFirst: true, roles: [], permissions: [] },
  { tenantId: 'northwind', displayName: 'Northwind Outfitters', isFirst: false, roles: [], permissions: [] },
];

function setAuth(options: { tenantMode: 'SingleTenant' | 'MultiTenant'; availableTenants: typeof tenants; switchTenant?: () => Promise<void> }) {
  authState.value = {
    profile: { tenantId: 'default', displayName: 'Test User', userName: 'test' },
    authStatus: { tenantMode: options.tenantMode },
    availableTenants: options.availableTenants,
    switchTenant: options.switchTenant ?? vi.fn().mockResolvedValue(undefined),
  };
}

function renderSidebar() {
  return render(
    <FrontendHostProvider value={{ context, path: '/alpha', registry: new FrontendModuleRegistry(modules) }}>
      <FrontendNavigationSidebar navigate={() => undefined} />
    </FrontendHostProvider>,
  );
}

beforeEach(() => {
  authState.value = null;
});

afterEach(cleanup);

test('the sidebar no longer renders the platform, module and tenant caption lines', () => {
  setAuth({ tenantMode: 'SingleTenant', availableTenants: tenants.slice(0, 1) });
  renderSidebar();

  expect(screen.queryByText('LARI platform')).not.toBeInTheDocument();
  expect(screen.queryByText('Business modules')).not.toBeInTheDocument();
  expect(screen.queryByText('Enabled modules and tools')).not.toBeInTheDocument();
  expect(screen.queryByText('default')).not.toBeInTheDocument();
  // The wordmark and the navigation remain.
  expect(screen.getByAltText('Lari.AI')).toBeInTheDocument();
  expect(screen.getByRole('menuitem', { name: 'Alpha' })).toBeInTheDocument();
});

test('a single-tenant host shows no tenant block, even when several tenants exist', () => {
  setAuth({ tenantMode: 'SingleTenant', availableTenants: tenants });
  const { container } = renderSidebar();

  expect(container.querySelector('.lari-tenant-switcher')).not.toBeInTheDocument();
  expect(screen.queryByRole('combobox', { name: 'Active organization' })).not.toBeInTheDocument();
});

test('a multi-tenant host shows a select for a user who can switch, and switches with the shared call', async () => {
  const switchTenant = vi.fn().mockResolvedValue(undefined);
  setAuth({ tenantMode: 'MultiTenant', availableTenants: tenants, switchTenant });
  renderSidebar();

  const select = screen.getByRole('combobox', { name: 'Active organization' });
  expect(screen.getByText('Default tenant')).toBeInTheDocument();

  fireEvent.mouseDown(select);
  fireEvent.click(await screen.findByTitle('Northwind Outfitters'));

  await waitFor(() => expect(switchTenant).toHaveBeenCalledWith('northwind'));
});

test('a failed switch is announced next to the select', async () => {
  const switchTenant = vi.fn().mockRejectedValue(new Error('Tenant access was removed.'));
  setAuth({ tenantMode: 'MultiTenant', availableTenants: tenants, switchTenant });
  renderSidebar();

  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Active organization' }));
  fireEvent.click(await screen.findByTitle('Northwind Outfitters'));

  expect(await screen.findByRole('alert')).toHaveTextContent('Tenant access was removed.');
});

test('a multi-tenant host with one reachable tenant shows its name as read-only text', () => {
  setAuth({ tenantMode: 'MultiTenant', availableTenants: tenants.slice(0, 1) });
  renderSidebar();

  expect(screen.getByRole('group', { name: 'Current organization' })).toHaveTextContent('Default tenant');
  expect(screen.queryByRole('combobox')).not.toBeInTheDocument();
});

test('outside an auth provider the sidebar renders without a tenant block', () => {
  const { container } = renderSidebar();

  expect(container.querySelector('.lari-tenant-switcher')).not.toBeInTheDocument();
  expect(screen.getByRole('menuitem', { name: 'Alpha' })).toBeInTheDocument();
});
