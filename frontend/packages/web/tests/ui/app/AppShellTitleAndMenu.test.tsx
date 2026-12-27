import React from 'react';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import axe from 'axe-core';
import { LariTabs } from '../../../dist/design-system/components/LariTabs.js';
import { coreFrontendModules, LariApplication, type LariFrontendModule } from '../../../dist/app/index.js';
import { useDocumentTitleSegment } from '../../../dist/sdk.js';

const appMocks = vi.hoisted(() => ({
  apiFetch: vi.fn().mockResolvedValue({ ok: true, json: async () => [] }),
  profile: { roles: ['Administrator'], permissions: ['lari.system.configure'] } as { roles: string[]; permissions: string[] } | null,
}));

vi.mock('../../../dist/app/AuthContext.js', () => ({
  AuthProvider: ({ children }: { children: React.ReactNode }) => children,
  useAuth: () => ({
    profile: appMocks.profile,
    isLoading: false,
    apiFetch: appMocks.apiFetch,
    authStatus: { tenantMode: 'MultiTenant' },
  }),
}));

vi.mock('../../../dist/pages/LoginPage/LoginPage.js', () => ({ default: () => <div>Login form</div> }));
vi.mock('../../../dist/pages/ChatPage/LariChat.js', () => ({ default: () => <div>Chat screen</div> }));

function BrandSegment() {
  useDocumentTitleSegment('Northwind');
  return <div>Brand screen</div>;
}

function hostModule(): LariFrontendModule {
  return {
    id: 'host',
    version: '1.0.0',
    label: 'Host',
    navigationGroups: [
      { id: 'brand', label: 'Brand', order: 10 },
      { id: 'workspace', label: 'Workspace', order: 20 },
    ],
    routes: [
      { id: 'brand-home', path: '/brand-home', screen: BrandSegment, layout: 'page' },
      { id: 'jobs', path: '/jobs', screen: () => <div>Jobs screen</div>, layout: 'page' },
    ],
    navigation: [
      { id: 'brand-home-nav', label: 'Brand home', group: 'brand', routeId: 'brand-home' },
      { id: 'jobs-nav', label: 'Jobs', group: 'workspace', routeId: 'jobs' },
    ],
  };
}

function go(path: string) {
  window.history.pushState(null, '', path);
  window.dispatchEvent(new PopStateEvent('popstate'));
}

beforeEach(() => {
  document.title = 'Original';
  appMocks.profile = { roles: ['Administrator'], permissions: ['lari.system.configure'] };
});

afterEach(() => {
  cleanup();
  window.history.pushState(null, '', '/');
  window.localStorage.clear();
});

test('the tab title names the screen, the part the host adds, and the base name', async () => {
  window.history.pushState(null, '', '/jobs');
  render(<LariApplication modules={[...coreFrontendModules, hostModule()]} />);
  expect(await screen.findByText('Jobs screen')).toBeInTheDocument();
  expect(document.title).toBe('Jobs · Lari');

  go('/brand-home');
  expect(await screen.findByText('Brand screen')).toBeInTheDocument();
  expect(document.title).toBe('Brand home · Northwind · Lari');

  go('/jobs');
  expect(await screen.findByText('Jobs screen')).toBeInTheDocument();
  expect(document.title).toBe('Jobs · Lari');
});

test('core screens have a title, a host can replace the base name, and unknown or signed-out pages have one too', async () => {
  window.history.pushState(null, '', '/chat');
  const view = render(<LariApplication modules={coreFrontendModules} documentTitleBase="Acme" />);
  expect(await screen.findByText('Chat screen')).toBeInTheDocument();
  expect(document.title).toBe('Chat · Acme');

  go('/preferences');
  await screen.findByRole('heading', { name: /preferences/i });
  expect(document.title).toBe('Preferences · Acme');

  go('/nothing-here');
  await screen.findByRole('heading', { level: 1, name: 'Page not found' });
  expect(document.title).toBe('Page not found · Acme');
  view.unmount();

  appMocks.profile = null;
  render(<LariApplication modules={coreFrontendModules} />);
  expect(await screen.findByText('Login form')).toBeInTheDocument();
  expect(document.title).toBe('Sign in · Lari');
});

test('the menu remembers the groups the user opened when the host names a storage key', async () => {
  window.history.pushState(null, '', '/jobs');
  const options = { persistOpenGroups: 'test.menu', alwaysOpenGroups: ['brand'] };
  const { container } = render(<LariApplication modules={[...coreFrontendModules, hostModule()]} navigation={options} />);
  await screen.findByText('Jobs screen');
  const sidebar = container.querySelector('.frontend-app-shell__sidebar') as HTMLElement;
  const group = (name: string) => within(sidebar).getByRole('menuitem', { name });

  expect(group('Brand')).toHaveAttribute('aria-expanded', 'true');
  expect(group('Workspace')).toHaveAttribute('aria-expanded', 'true');
  expect(group('Knowledge & AI')).toHaveAttribute('aria-expanded', 'false');
  fireEvent.click(group('Knowledge & AI'));
  expect(group('Knowledge & AI')).toHaveAttribute('aria-expanded', 'true');

  go('/brand-home');
  await screen.findByText('Brand screen');
  expect(group('Workspace')).toHaveAttribute('aria-expanded', 'true');
  expect(group('Knowledge & AI')).toHaveAttribute('aria-expanded', 'true');
});

test('the host names the home button of the menu', async () => {
  window.history.pushState(null, '', '/jobs');
  const { container } = render(<LariApplication modules={[...coreFrontendModules, hostModule()]} navigation={{ homeLabel: 'Chat' }} />);
  await screen.findByText('Jobs screen');
  const sidebar = container.querySelector('.frontend-app-shell__sidebar') as HTMLElement;
  expect(within(sidebar).getByRole('button', { name: 'Chat' })).toBeInTheDocument();
  expect(within(sidebar).queryByRole('button', { name: 'Back to home' })).not.toBeInTheDocument();
  fireEvent.click(within(sidebar).getByRole('button', { name: 'Chat' }));
  expect(window.location.pathname).toBe('/');
});

test('the mobile drawer shows every group open, whatever the route and the stored state', async () => {
  window.history.pushState(null, '', '/jobs');
  window.localStorage.setItem('test.menu', JSON.stringify(['workspace']));
  render(<LariApplication modules={[...coreFrontendModules, hostModule()]} navigation={{ persistOpenGroups: 'test.menu' }} />);
  await screen.findByText('Jobs screen');
  fireEvent.click(screen.getByRole('button', { name: 'Open application navigation' }));
  const drawer = await screen.findByRole('dialog', { name: 'Application navigation' });
  for (const name of ['Brand', 'Workspace', 'Knowledge & AI']) {
    expect(within(drawer).getByRole('menuitem', { name })).toHaveAttribute('aria-expanded', 'true');
  }
});

test('every button of the shell header, the menu and a tab bar has an accessible name (no axe button-name violation)', async () => {
  window.history.pushState(null, '', '/jobs');
  const tabbedModule: LariFrontendModule = {
    ...hostModule(),
    id: 'tabbed',
    navigationGroups: [{ id: 'tabbed', label: 'Tabbed' }],
    routes: [{
      id: 'tabbed-route',
      path: '/tabbed',
      layout: 'page',
      screen: () => (
        <LariTabs
          ariaLabel="Brand sections"
          activeId="a"
          onChange={() => undefined}
          tabs={[{ id: 'a', label: 'Overview' }, { id: 'b', label: 'Accounts & channels' }, { id: 'c', label: 'Characters' }]}
        />
      ),
    }],
    navigation: [{ id: 'tabbed-nav', label: 'Tabbed screen', group: 'tabbed', routeId: 'tabbed-route' }],
  };
  const { container } = render(<LariApplication modules={[...coreFrontendModules, tabbedModule]} />);
  go('/tabbed');
  await screen.findByRole('tablist', { name: 'Brand sections' });
  const results = await axe.run(container, { runOnly: ['button-name', 'aria-allowed-attr', 'aria-valid-attr-value'] });
  expect(results.violations.map((violation) => `${violation.id}: ${violation.nodes.map((node) => node.html).join(' | ')}`)).toEqual([]);
});
