import React from 'react';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { FrontendNavigationSidebar } from '../../../../dist/app/frontend/FrontendNavigationSidebar.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import type { FrontendContext, LariFrontendModule } from '../../../../dist/app/frontend/frontendContracts.js';

const EmptyScreen = () => null;
const STORAGE_KEY = 'test.nav.open-groups';

function moduleOf(id: string, label: string, order: number): LariFrontendModule {
  return {
    id,
    version: '1.0.0',
    label,
    navigationGroups: [{ id, label, order }],
    navigation: [
      { id: `${id}-a-nav`, label: `${label} one`, group: id, routeId: `${id}-a` },
      { id: `${id}-b-nav`, label: `${label} two`, group: id, routeId: `${id}-b` },
    ],
    routes: [
      { id: `${id}-a`, path: `/${id}`, screen: EmptyScreen },
      { id: `${id}-b`, path: `/${id}/two`, screen: EmptyScreen },
    ],
  };
}

const registry = new FrontendModuleRegistry([moduleOf('brand', 'Brand', 10), moduleOf('work', 'Workspace', 20), moduleOf('admin', 'Admin', 30)]);
const context: FrontendContext = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };

function renderSidebar(path: string, options: Parameters<typeof FrontendNavigationSidebar>[0] extends infer P ? Partial<P> : never = {}, host: { navigation?: object } = {}) {
  const navigate = vi.fn();
  const view = render(
    <FrontendHostProvider value={{ context, path, registry, ...host }}>
      <FrontendNavigationSidebar navigate={navigate} {...options} />
    </FrontendHostProvider>,
  );
  const rerenderAt = (next: string) => view.rerender(
    <FrontendHostProvider value={{ context, path: next, registry, ...host }}>
      <FrontendNavigationSidebar navigate={navigate} {...options} />
    </FrontendHostProvider>,
  );
  return { navigate, rerenderAt };
}

const expanded = (name: string) => screen.getByRole('menuitem', { name }).getAttribute('aria-expanded');

afterEach(() => {
  cleanup();
  window.localStorage.clear();
});

test('without a storage key only the active group is open and it follows the route', () => {
  const { rerenderAt } = renderSidebar('/work');
  expect([expanded('Brand'), expanded('Workspace'), expanded('Admin')]).toEqual(['false', 'true', 'false']);
  rerenderAt('/admin');
  expect([expanded('Brand'), expanded('Workspace'), expanded('Admin')]).toEqual(['false', 'false', 'true']);
});

test('remembers the groups the user opened across route changes and across a remount', () => {
  const first = renderSidebar('/work', { persistOpenGroups: STORAGE_KEY });
  fireEvent.click(screen.getByRole('menuitem', { name: 'Admin' }));
  expect(expanded('Admin')).toBe('true');
  first.rerenderAt('/brand');
  // The route moved to Brand: Brand opens, what the user opened before stays open.
  expect([expanded('Brand'), expanded('Workspace'), expanded('Admin')]).toEqual(['true', 'true', 'true']);
  expect(JSON.parse(window.localStorage.getItem(STORAGE_KEY) ?? '[]')).toEqual(expect.arrayContaining(['brand', 'work', 'admin']));

  cleanup();
  renderSidebar('/work', { persistOpenGroups: STORAGE_KEY });
  expect([expanded('Brand'), expanded('Workspace'), expanded('Admin')]).toEqual(['true', 'true', 'true']);
});

test('a group the user closed stays closed after navigating inside another group', () => {
  window.localStorage.setItem(STORAGE_KEY, JSON.stringify(['brand', 'work']));
  const { rerenderAt } = renderSidebar('/work', { persistOpenGroups: STORAGE_KEY });
  fireEvent.click(screen.getByRole('menuitem', { name: 'Brand' }));
  expect(expanded('Brand')).toBe('false');
  rerenderAt('/work/two');
  expect(expanded('Brand')).toBe('false');
  expect(JSON.parse(window.localStorage.getItem(STORAGE_KEY) ?? '[]')).not.toContain('brand');
});

test('ignores unknown, malformed and non-string stored values', () => {
  window.localStorage.setItem(STORAGE_KEY, JSON.stringify(['gone', 7, null, 'admin', 'gone:section']));
  renderSidebar('/work', { persistOpenGroups: STORAGE_KEY });
  expect([expanded('Brand'), expanded('Workspace'), expanded('Admin')]).toEqual(['false', 'true', 'true']);
  cleanup();
  window.localStorage.setItem(STORAGE_KEY, '{not json');
  renderSidebar('/brand', { persistOpenGroups: STORAGE_KEY });
  expect([expanded('Brand'), expanded('Workspace'), expanded('Admin')]).toEqual(['true', 'false', 'false']);
});

test('an always-open group is open from the start and cannot be collapsed', () => {
  renderSidebar('/work', { persistOpenGroups: STORAGE_KEY, alwaysOpenGroups: ['brand'] });
  expect(expanded('Brand')).toBe('true');
  fireEvent.click(screen.getByRole('menuitem', { name: 'Brand' }));
  expect(expanded('Brand')).toBe('true');
  expect(expanded('Admin')).toBe('false');
});

test('takes the options from the host when the sidebar has no props of its own', () => {
  renderSidebar('/work', {}, { navigation: { persistOpenGroups: STORAGE_KEY, alwaysOpenGroups: ['admin'], homeLabel: 'Chat' } });
  expect(expanded('Admin')).toBe('true');
  expect(screen.getByRole('button', { name: 'Chat' })).toBeInTheDocument();
  expect(window.localStorage.getItem(STORAGE_KEY)).not.toBeNull();
});

test('persistOpenGroups={false} opts out of the host storage (the mobile drawer)', () => {
  renderSidebar('/work', { persistOpenGroups: false }, { navigation: { persistOpenGroups: STORAGE_KEY } });
  expect(window.localStorage.getItem(STORAGE_KEY)).toBeNull();
});

test('collapseInactiveGroups={false} shows the whole tree open', () => {
  renderSidebar('/work', { collapseInactiveGroups: false });
  expect([expanded('Brand'), expanded('Workspace'), expanded('Admin')]).toEqual(['true', 'true', 'true']);
});

test('the home button says "Back to home" by default and the host label when set, and goes to the root', () => {
  const { navigate } = renderSidebar('/work');
  fireEvent.click(screen.getByRole('button', { name: 'Back to home' }));
  expect(navigate).toHaveBeenCalledWith('/');
  cleanup();
  renderSidebar('/work', { homeLabel: 'Chat' });
  expect(screen.getByRole('button', { name: 'Chat' })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Back to home' })).not.toBeInTheDocument();
});
