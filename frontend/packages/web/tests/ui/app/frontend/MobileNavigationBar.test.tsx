import React from 'react';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { FrontendNavigationSidebar } from '../../../../dist/app/frontend/FrontendNavigationSidebar.js';
import { MobileNavigationBar, useMobileBarEntries } from '../../../../dist/app/frontend/MobileNavigationBar.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import { agentDisplayName, registerAgentNames } from '../../../../dist/sdk.js';
import type { FrontendContext, LariFrontendModule } from '../../../../dist/app/frontend/frontendContracts.js';

const EmptyScreen = () => null;
const work: LariFrontendModule = {
  id: 'work',
  version: '1.0.0',
  label: 'Work',
  navigationGroups: [{ id: 'work', label: 'Work', order: 1 }],
  navigation: [
    { id: 'home-nav', label: 'Home', group: 'work', routeId: 'home' },
    { id: 'queue-nav', label: 'To approve', group: 'work', routeId: 'queue', badge: () => 4 },
  ],
  routes: [
    { id: 'home', path: '/home', screen: EmptyScreen },
    { id: 'queue', path: '/queue', screen: EmptyScreen },
  ],
};
const registry = new FrontendModuleRegistry([work]);
const context: FrontendContext = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };

function Bar({ navigate, onOpenMenu }: { navigate: (path: string) => void; onOpenMenu: () => void }) {
  const entries = useMobileBarEntries();
  return <MobileNavigationBar entries={entries} navigate={navigate} menuOpen={false} onOpenMenu={onOpenMenu} />;
}

afterEach(cleanup);

test('the phone bar shows the entries the host asked for, in its order, with their count and the menu', () => {
  const navigate = vi.fn();
  const onOpenMenu = vi.fn();
  render(
    <FrontendHostProvider value={{ context, path: '/queue', registry, navigation: { mobileBar: ['queue-nav', 'missing-nav', 'home-nav'] } }}>
      <Bar navigate={navigate} onOpenMenu={onOpenMenu} />
    </FrontendHostProvider>,
  );
  const bar = screen.getByRole('navigation', { name: 'Main shortcuts' });
  expect(within(bar).getAllByRole('link').map((link) => link.getAttribute('aria-label'))).toEqual(['To approve, 4', 'Home']);
  expect(within(bar).getByRole('link', { name: 'To approve, 4' }).getAttribute('aria-current')).toBe('page');
  fireEvent.click(within(bar).getByRole('link', { name: 'Home' }));
  expect(navigate).toHaveBeenCalledWith('/home');
  fireEvent.click(within(bar).getByRole('button', { name: 'Menu' }));
  expect(onOpenMenu).toHaveBeenCalled();
});

test('a host can leave out the button at the foot of the menu', () => {
  render(
    <FrontendHostProvider value={{ context, path: '/home', registry, navigation: { hideHomeButton: true } }}>
      <FrontendNavigationSidebar navigate={vi.fn()} />
    </FrontendHostProvider>,
  );
  expect(screen.queryByRole('button', { name: /Back to home/ })).toBeNull();
});

test('a registered agent name is shown instead of the stored one', () => {
  registerAgentNames({ 'Trend Researcher': 'Trend researcher (readable)' });
  expect(agentDisplayName('Trend Researcher')).toBe('Trend researcher (readable)');
  expect(agentDisplayName('Someone else')).toBe('Someone else');
});
