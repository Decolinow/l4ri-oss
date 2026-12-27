import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { Layout } from 'antd';
import { expect, test, vi } from 'vitest';
import { declaredBy } from '../../design-system/cascade';
import { LariThemeProvider } from '../../../../dist/design-system/theme/LariThemeProvider.js';
import {
  FrontendNavigationSidebar,
} from '../../../../dist/app/frontend/FrontendNavigationSidebar.js';
import {
  FrontendHostProvider,
} from '../../../../dist/app/frontend/frontendHostContext.js';
import {
  FrontendModuleRegistry,
} from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import type {
  FrontendContext,
  LariFrontendModule,
} from '../../../../dist/app/frontend/frontendContracts.js';

const EmptyScreen = () => null;

const modules: readonly LariFrontendModule[] = [
  {
    id: 'alpha',
    version: '1.0.0',
    label: 'Alpha',
    navigationGroups: [{ id: 'alpha', label: 'Alpha', order: 10 }],
    navigation: [
      { id: 'alpha-home-nav', label: 'Home', group: 'alpha', routeId: 'alpha-home' },
      { id: 'alpha-tasks-nav', label: 'Runs', group: 'alpha', routeId: 'alpha-tasks' },
    ],
    routes: [
      { id: 'alpha-home', path: '/alpha', screen: EmptyScreen },
      { id: 'alpha-tasks', path: '/alpha/tasks', screen: EmptyScreen },
    ],
  },
  {
    id: 'beta',
    version: '1.0.0',
    label: 'Beta',
    navigationGroups: [{ id: 'beta', label: 'Beta', order: 20 }],
    navigation: [
      { id: 'beta-home-nav', label: 'Home', group: 'beta', routeId: 'beta-home' },
      { id: 'beta-tasks-nav', label: 'Tasks', group: 'beta', routeId: 'beta-tasks' },
    ],
    routes: [
      { id: 'beta-home', path: '/beta', screen: EmptyScreen },
      { id: 'beta-tasks', path: '/beta/tasks', screen: EmptyScreen },
    ],
  },
];

const context: FrontendContext = {
  tenantId: 'test-tenant',
  roles: [],
  permissions: [],
  enabledBackendModules: [],
};

test('expands the active module group and navigates to a selected route', () => {
  const navigate = vi.fn();
  const registry = new FrontendModuleRegistry(modules);

  render(
    <FrontendHostProvider value={{ context, path: '/alpha', registry }}>
      <FrontendNavigationSidebar navigate={navigate} />
    </FrontendHostProvider>,
  );

  expect(screen.getByRole('menuitem', { name: 'Alpha' })).toHaveAttribute('aria-expanded', 'true');
  expect(screen.getByRole('menuitem', { name: 'Beta' })).toHaveAttribute('aria-expanded', 'false');
  expect(screen.getByText('Home')).toHaveAttribute('aria-current', 'page');

  fireEvent.click(screen.getByRole('menuitem', { name: 'Beta' }));
  fireEvent.click(screen.getByRole('menuitem', { name: 'Tasks' }));
  expect(navigate).toHaveBeenCalledWith('/beta/tasks');
});

test('every entry is a real anchor to its route, so it can open in a new tab', () => {
  const registry = new FrontendModuleRegistry(modules);
  render(
    <FrontendHostProvider value={{ context, path: '/alpha', registry }}>
      <FrontendNavigationSidebar navigate={() => undefined} />
    </FrontendHostProvider>,
  );
  const link = screen.getByRole('menuitem', { name: 'Runs' }).querySelector('a');
  expect(link).toHaveAttribute('href', '/alpha/tasks');
  // The menu stays the one keyboard stop.
  expect(link).toHaveAttribute('tabindex', '-1');
  expect(link).toHaveTextContent('Runs');
});

test('a plain click navigates once inside the app; a modified click is left to the browser', () => {
  const navigate = vi.fn();
  const registry = new FrontendModuleRegistry(modules);
  render(
    <FrontendHostProvider value={{ context, path: '/alpha', registry }}>
      <FrontendNavigationSidebar navigate={navigate} />
    </FrontendHostProvider>,
  );
  const link = screen.getByRole('menuitem', { name: 'Runs' }).querySelector('a') as HTMLAnchorElement;

  // fireEvent returns false when the default was cancelled (the browser would not follow the link).
  expect(fireEvent.click(link)).toBe(false);
  expect(navigate).toHaveBeenCalledTimes(1);
  expect(navigate).toHaveBeenCalledWith('/alpha/tasks');

  navigate.mockClear();
  expect(fireEvent.click(link, { ctrlKey: true })).toBe(true);
  expect(fireEvent.click(link, { metaKey: true })).toBe(true);
  expect(fireEvent.click(link, { shiftKey: true })).toBe(true);
  expect(fireEvent.click(link, { button: 1 })).toBe(true);
  expect(navigate).not.toHaveBeenCalled();
});

test('keeps the active section open and collapses inactive sections', () => {
  const operations: LariFrontendModule = {
    id: 'operations',
    version: '1.0.0',
    label: 'Operations',
    navigationGroups: [{
      id: 'operations',
      label: 'Operations',
      sections: [
        { id: 'planning', label: 'Planning & close', order: 10 },
        { id: 'insights', label: 'Insights', order: 20 },
      ],
    }],
    navigation: [
      { id: 'dashboard-nav', label: 'Dashboard', group: 'operations', section: 'planning', routeId: 'dashboard' },
      { id: 'reports-nav', label: 'Reports', group: 'operations', section: 'planning', routeId: 'reports' },
      { id: 'overview-nav', label: 'Overview', group: 'operations', section: 'insights', routeId: 'overview' },
      { id: 'metrics-nav', label: 'Metrics', group: 'operations', section: 'insights', routeId: 'metrics' },
    ],
    routes: [
      { id: 'dashboard', path: '/operations/dashboard', screen: EmptyScreen },
      { id: 'reports', path: '/operations/reports', screen: EmptyScreen },
      { id: 'overview', path: '/operations/overview', screen: EmptyScreen },
      { id: 'metrics', path: '/operations/metrics', screen: EmptyScreen },
    ],
  };
  const registry = new FrontendModuleRegistry([operations]);

  render(
    <FrontendHostProvider value={{ context, path: '/operations/reports', registry }}>
      <FrontendNavigationSidebar navigate={() => undefined} />
    </FrontendHostProvider>,
  );

  expect(screen.getByRole('menuitem', { name: 'Operations' })).toHaveAttribute('aria-expanded', 'true');
  expect(screen.getByRole('menuitem', { name: 'Planning & close' })).toHaveAttribute('aria-expanded', 'true');
  expect(screen.getByRole('menuitem', { name: 'Insights' })).toHaveAttribute('aria-expanded', 'false');
  expect(screen.queryByRole('menuitem', { name: 'Overview' })).not.toBeInTheDocument();
  expect(screen.getByRole('menuitem', { name: 'Dashboard' })).toBeInTheDocument();
  expect(screen.getByRole('menuitem', { name: 'Reports' })).toBeInTheDocument();
});

function renderSidebarInTheme(mode: 'light' | 'dark') {
  window.localStorage.setItem('lari.theme-mode', mode);
  const registry = new FrontendModuleRegistry(modules);
  render(
    <LariThemeProvider>
      <FrontendHostProvider value={{ context, path: '/alpha', registry }}>
        <FrontendNavigationSidebar navigate={() => undefined} />
      </FrontendHostProvider>
    </LariThemeProvider>,
  );
  return screen.getByAltText('Lari.AI').getAttribute('src');
}

test('uses the light-theme wordmark in light mode and the white wordmark in dark mode', () => {
  const lightSrc = renderSidebarInTheme('light');
  cleanup();
  const darkSrc = renderSidebarInTheme('dark');
  window.localStorage.removeItem('lari.theme-mode');

  // The asset is inlined as a data URI by the test bundler; compare the markup.
  const decode = (src: string | null) => (src?.startsWith('data:')
    ? atob(src.split(',')[1])
    : src ?? '');
  const lightSvg = decode(lightSrc);
  const darkSvg = decode(darkSrc);
  expect(lightSvg).not.toEqual(darkSvg);
  // logo-light.svg carries the dark wordmark (#171c33); the dark theme must not use it.
  expect(lightSvg).toContain('#171c33');
  expect(darkSvg).not.toContain('#171c33');
});

test('keeps the parent entry selected on a detail route that declares it', () => {
  const detail: LariFrontendModule = {
    id: 'gamma',
    version: '1.0.0',
    label: 'Gamma',
    navigationGroups: [{ id: 'gamma', label: 'Gamma' }],
    navigation: [{ id: 'gamma-runs-nav', label: 'Runs', group: 'gamma', routeId: 'gamma-runs' }],
    routes: [
      { id: 'gamma-runs', path: '/gamma/runs', screen: EmptyScreen },
      { id: 'gamma-run', path: '/gamma/runs/:runId', screen: EmptyScreen, navigationRouteId: 'gamma-runs' },
    ],
  };
  const registry = new FrontendModuleRegistry([detail]);

  render(
    <FrontendHostProvider value={{ context, path: '/gamma/runs/r-1', registry }}>
      <FrontendNavigationSidebar navigate={() => undefined} />
    </FrontendHostProvider>,
  );

  expect(screen.getByRole('menuitem', { name: 'Gamma' })).toHaveAttribute('aria-expanded', 'true');
  expect(screen.getByRole('menuitem', { name: 'Runs' })).toHaveClass('ant-menu-item-selected');
  expect(screen.getByText('Runs')).not.toHaveAttribute('aria-current');
});

test('names every menu item and does not read the icon glyph into the name', () => {
  const admin: LariFrontendModule = {
    id: 'admin-like',
    version: '1.0.0',
    label: 'Admin',
    navigationGroups: [{
      id: 'admin-like',
      label: 'Administration',
      sections: [{ id: 'build', label: 'Build agents' }, { id: 'run', label: 'Run' }],
    }],
    navigation: [
      { id: 'agents-nav', label: 'Agents', group: 'admin-like', section: 'build', routeId: 'agents', icon: 'agent' },
      { id: 'tools-nav', label: 'Tools', group: 'admin-like', section: 'build', routeId: 'tools', icon: 'tool' },
      { id: 'usage-nav', label: 'Usage', group: 'admin-like', section: 'run', routeId: 'usage', icon: 'chart' },
      { id: 'audit-nav', label: 'Audit', group: 'admin-like', section: 'run', routeId: 'audit', icon: 'safety' },
    ],
    routes: [
      { id: 'agents', path: '/admin/agents', screen: EmptyScreen },
      { id: 'tools', path: '/admin/tools', screen: EmptyScreen },
      { id: 'usage', path: '/admin/usage', screen: EmptyScreen },
      { id: 'audit', path: '/admin/audit', screen: EmptyScreen },
    ],
  };
  const registry = new FrontendModuleRegistry([admin]);

  render(
    <FrontendHostProvider value={{ context, path: '/admin/agents', registry }}>
      <FrontendNavigationSidebar navigate={() => undefined} collapseInactiveGroups={false} />
    </FrontendHostProvider>,
  );

  // Entries carry the name on the menuitem itself, and the icon glyph ('robot', 'tool') is not part of it.
  ['Agents', 'Tools', 'Usage', 'Audit'].forEach((label) => {
    expect(screen.getByRole('menuitem', { name: label })).toHaveAttribute('aria-label', label);
  });
  // Groups and sections are named by their text.
  ['Administration', 'Build agents', 'Run'].forEach((label) => {
    expect(screen.getByRole('menuitem', { name: label })).toBeInTheDocument();
  });
  screen.getAllByRole('menuitem').forEach((item) => {
    expect(item.getAttribute('aria-label') ?? item.textContent?.trim()).toBeTruthy();
  });
  // The glyph name of the icon is not part of the name.
  expect(screen.getByRole('menuitem', { name: 'Agents' })).toBeInTheDocument();
});

function badgeModule(badge: LariFrontendModule['navigation'][number]['badge']): LariFrontendModule {
  return {
    id: 'inbox',
    version: '1.0.0',
    label: 'Inbox',
    navigationGroups: [{ id: 'inbox', label: 'Inbox' }],
    navigation: [
      { id: 'inbox-approve-nav', label: 'To approve', group: 'inbox', routeId: 'inbox-approve', badge },
      { id: 'inbox-done-nav', label: 'Done', group: 'inbox', routeId: 'inbox-done' },
    ],
    routes: [
      { id: 'inbox-approve', path: '/inbox/approve', screen: EmptyScreen },
      { id: 'inbox-done', path: '/inbox/done', screen: EmptyScreen },
    ],
  };
}

function renderBadge(badge: LariFrontendModule['navigation'][number]['badge']) {
  const registry = new FrontendModuleRegistry([badgeModule(badge)]);
  return render(
    <FrontendHostProvider value={{ context, path: '/inbox/done', registry }}>
      <FrontendNavigationSidebar navigate={() => undefined} collapseInactiveGroups={false} />
    </FrontendHostProvider>,
  );
}

test('shows the count of an item badge and names the entry with it', () => {
  renderBadge(() => 3);
  const entry = screen.getByRole('menuitem', { name: 'To approve, 3' });
  expect(entry).toHaveAttribute('aria-label', 'To approve, 3');
  expect(entry.querySelector('.lari-nav-badge')?.textContent).toBe('3');
  // The count is decorative for assistive technology: the name already carries it.
  expect(entry.querySelector('.lari-nav-badge')).toHaveAttribute('aria-hidden', 'true');
  // An entry without a badge keeps its plain name.
  expect(screen.getByRole('menuitem', { name: 'Done' })).toBeInTheDocument();
});

test('hides the badge for zero, a missing value, a non-number or a function that throws', () => {
  [() => 0, () => null, () => undefined, () => Number.NaN, () => -2, () => { throw new Error('store unavailable'); }].forEach((badge) => {
    const view = renderBadge(badge);
    expect(screen.getByRole('menuitem', { name: 'To approve' })).toBeInTheDocument();
    expect(view.container.querySelector('.lari-nav-badge')).toBeNull();
    cleanup();
  });
});

test('caps a large count at 99+ and passes the host context to the badge', () => {
  const badge = vi.fn(() => 250);
  renderBadge(badge);
  expect(screen.getByRole('menuitem', { name: 'To approve, 250' }).querySelector('.lari-nav-badge')?.textContent).toBe('99+');
  expect(badge).toHaveBeenCalledWith(context);
});

test('follows the count when the sidebar renders again', () => {
  let count = 1;
  const registry = new FrontendModuleRegistry([badgeModule(() => count)]);
  const tree = () => (
    <FrontendHostProvider value={{ context, path: '/inbox/done', registry }}>
      <FrontendNavigationSidebar navigate={() => undefined} collapseInactiveGroups={false} />
    </FrontendHostProvider>
  );
  const view = render(tree());
  expect(screen.getByRole('menuitem', { name: 'To approve, 1' })).toBeInTheDocument();
  count = 4;
  view.rerender(tree());
  expect(screen.getByRole('menuitem', { name: 'To approve, 4' })).toBeInTheDocument();
});

function soloModule(extra: { leafWhenSingle?: boolean }, _permissions: string[]): LariFrontendModule {
  return {
    id: 'solo',
    version: '1.0.0',
    label: 'Solo',
    navigationGroups: [{ id: 'solo', label: 'Workers group', ...extra }],
    navigation: [
      { id: 'solo-workers-nav', label: 'Workers', group: 'solo', routeId: 'solo-workers', requiredPermissions: ['solo.workers'] },
      { id: 'solo-audit-nav', label: 'Audit trail', group: 'solo', routeId: 'solo-audit', requiredPermissions: ['solo.audit'] },
    ],
    routes: [
      { id: 'solo-workers', path: '/solo/workers', screen: EmptyScreen },
      { id: 'solo-audit', path: '/solo/audit', screen: EmptyScreen },
    ],
  };
}

function renderSolo(extra: Parameters<typeof soloModule>[0], permissions: string[]) {
  const navigate = vi.fn();
  const registry = new FrontendModuleRegistry([soloModule(extra, permissions)]);
  render(
    <FrontendHostProvider value={{ context: { ...context, permissions }, path: '/', registry }}>
      <FrontendNavigationSidebar navigate={navigate} />
    </FrontendHostProvider>,
  );
  return navigate;
}

test('shows the only visible item of a leafWhenSingle group at the top level', () => {
  const navigate = renderSolo({ leafWhenSingle: true }, ['solo.workers']);
  expect(screen.queryByRole('menuitem', { name: 'Workers group' })).not.toBeInTheDocument();
  const leaf = screen.getByRole('menuitem', { name: 'Workers' });
  expect(leaf).not.toHaveAttribute('aria-expanded');
  fireEvent.click(leaf);
  expect(navigate).toHaveBeenCalledWith('/solo/workers');
});

test('keeps the group heading when a leafWhenSingle group has two visible items or the flag is off', () => {
  renderSolo({ leafWhenSingle: true }, ['solo.workers', 'solo.audit']);
  expect(screen.getByRole('menuitem', { name: 'Workers group' })).toBeInTheDocument();
  cleanup();
  renderSolo({}, ['solo.workers']);
  expect(screen.getByRole('menuitem', { name: 'Workers group' })).toBeInTheDocument();
});

test('honours leafWhenSingle when a later module of a shared group declares it', () => {
  const base = soloModule({}, []);
  const second: LariFrontendModule = {
    id: 'solo-extra',
    version: '1.0.0',
    label: 'Solo extra',
    navigationGroups: [{ id: 'solo', label: 'Workers group', leafWhenSingle: true }],
    navigation: [],
    routes: [],
  };
  const registry = new FrontendModuleRegistry([base, second]);
  expect(registry.errors).toEqual([]);
  render(
    <FrontendHostProvider value={{ context: { ...context, permissions: ['solo.audit'] }, path: '/', registry }}>
      <FrontendNavigationSidebar navigate={vi.fn()} />
    </FrontendHostProvider>,
  );
  expect(screen.queryByRole('menuitem', { name: 'Workers group' })).not.toBeInTheDocument();
  expect(screen.getByRole('menuitem', { name: 'Audit trail' })).toBeInTheDocument();
});

test('styles the count the same in the flyout of a collapsed menu, which is drawn outside the menu', async () => {
  const registry = new FrontendModuleRegistry([badgeModule(() => 3)]);
  const declared = declaredBy('dist/app/App.css', 'dist/app/chat.css');
  render(
    <FrontendHostProvider value={{ context, path: '/inbox/done', registry }}>
      <Layout>
        <Layout.Sider collapsed>
          <FrontendNavigationSidebar navigate={() => undefined} collapseInactiveGroups={false} />
        </Layout.Sider>
      </Layout>
    </FrontendHostProvider>,
  );
  // A collapsed group shows only its icon, so its title is found by structure.
  fireEvent.mouseEnter(document.querySelector('.ant-menu-submenu-title')!);

  const badge = await waitFor(() => {
    const found = document.querySelector('.ant-menu-submenu-popup .lari-nav-badge');
    expect(found).not.toBeNull();
    return found!;
  });
  expect(badge.closest('.lari-nav-menu.ant-menu-root')).toBeNull();
  expect(declared(badge, 'border-radius')).toBe('var(--lari-radius-md)');
  expect(declared(badge, 'height')).toBe('20px');
  expect(declared(badge.parentElement!, 'display')).toBe('inline-flex');
  expect(declared(badge.parentElement!, 'gap')).toBe('8px');
});
