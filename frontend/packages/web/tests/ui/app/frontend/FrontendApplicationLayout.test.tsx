import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendApplicationLayout } from '../../../../dist/app/frontend/FrontendApplicationLayout.js';

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: { displayName: 'Test User', userName: 'testuser', email: 'test@example.com' },
    logout: vi.fn(),
  }),
}));

vi.mock('../../../../dist/design-system/theme/index.js', () => ({
  useLariTheme: () => ({ mode: 'light', toggleMode: vi.fn(), setMode: vi.fn() }),
}));

test('keeps core workspace routes outside the admin navigation shell', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="core" navigate={() => undefined}>
      <div>Chat content</div>
    </FrontendApplicationLayout>,
  );

  expect(screen.getByText('Chat content')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).not.toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).not.toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).toBeInTheDocument();
});

test('shows the navigation sidebar and signed-in user header for business module routes', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="reports" navigate={() => undefined}>
      <div>Module content</div>
    </FrontendApplicationLayout>,
  );

  expect(screen.getByText('Module content')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).toBeInTheDocument();
  expect(screen.getByText('Test User')).toBeInTheDocument();
});

test('renders a core route inside the shell when the route asks for the page layout', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="core" layout="page" navigate={() => undefined}>
      <div>Trace content</div>
    </FrontendApplicationLayout>,
  );

  expect(screen.getByText('Trace content')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).not.toBeInTheDocument();
});

test('lets a module route opt into the workspace layout', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="reports" layout="workspace" navigate={() => undefined}>
      <div>Canvas</div>
    </FrontendApplicationLayout>,
  );

  expect(container.querySelector('.frontend-app-shell__sidebar')).not.toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).toBeInTheDocument();
});

test('provides an accessible mobile navigation drawer trigger', () => {
  render(
    <FrontendApplicationLayout moduleId="reports" navigate={() => undefined}>
      <div>Module content</div>
    </FrontendApplicationLayout>,
  );

  fireEvent.click(screen.getByRole('button', { name: 'Open application navigation' }));
  expect(screen.getByRole('dialog', { name: 'Application navigation' })).toBeInTheDocument();
});

test('returns to the top of the page when the route changes, not on the first render and not in a workspace', async () => {
  const { FrontendHostProvider } = await import('../../../../dist/app/frontend/frontendHostContext.js');
  const context = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };
  const scrollTo = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined);
  const page = (path: string, layout: 'page' | 'workspace' = 'page') => (
    <FrontendHostProvider value={{ context, path }}>
      <FrontendApplicationLayout moduleId="reports" layout={layout} navigate={() => undefined}>
        <div>Module content</div>
      </FrontendApplicationLayout>
    </FrontendHostProvider>
  );

  const view = render(page('/reports'));
  expect(scrollTo).not.toHaveBeenCalled();
  view.rerender(page('/reports'));
  expect(scrollTo).not.toHaveBeenCalled();
  view.rerender(page('/billing'));
  expect(scrollTo).toHaveBeenCalledTimes(1);
  expect(scrollTo).toHaveBeenLastCalledWith(0, 0);

  scrollTo.mockClear();
  view.rerender(page('/chat/abc', 'workspace'));
  expect(scrollTo).not.toHaveBeenCalled();
});

test('keeps a `#` anchor of the new page in view instead of jumping to the top', async () => {
  const { FrontendHostProvider } = await import('../../../../dist/app/frontend/frontendHostContext.js');
  const context = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };
  const scrollTo = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined);
  const scrollIntoView = vi.fn();
  const page = (path: string) => (
    <FrontendHostProvider value={{ context, path }}>
      <FrontendApplicationLayout moduleId="reports" navigate={() => undefined}>
        <h2 id="totals of June" ref={(node) => { if (node) node.scrollIntoView = scrollIntoView; }}>Totals</h2>
      </FrontendApplicationLayout>
    </FrontendHostProvider>
  );

  const view = render(page('/reports'));
  scrollTo.mockClear();
  window.history.replaceState(null, '', '/billing#totals%20of%20June');
  view.rerender(page('/billing'));
  expect(scrollIntoView).toHaveBeenCalledTimes(1);
  expect(scrollTo).not.toHaveBeenCalled();

  // An anchor the page does not have (or a malformed one) leaves it at the top.
  for (const [path, hash] of [['/usage', '#missing'], ['/costs', '#%E0%A4%A']]) {
    scrollTo.mockClear();
    window.history.replaceState(null, '', `${path}${hash}`);
    view.rerender(page(path));
    expect(scrollTo).toHaveBeenLastCalledWith(0, 0);
  }
  window.history.replaceState(null, '', '/');
});

test('gives only the workspace layout the fixed window height, so a core page keeps the room of the bottom bar', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="core" layout="page" navigate={() => undefined}>
      <div>Run history</div>
    </FrontendApplicationLayout>,
  );

  expect(container.querySelector('.frontend-app-shell')).toHaveAttribute('data-layout', 'page');
});

test('draws the sidebar at its full width from the first render, without waiting to measure the window', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="reports" navigate={() => undefined}>
      <div>Module content</div>
    </FrontendApplicationLayout>,
  );

  const sidebar = container.querySelector<HTMLElement>('.frontend-app-shell__sidebar')!;
  expect(sidebar).not.toHaveClass('ant-layout-sider-collapsed');
  expect(sidebar.style.width).toBe('264px');
});

const chatBarRegistry = new FrontendModuleRegistry([{
  id: 'work',
  version: '1.0.0',
  label: 'Work',
  navigationGroups: [{ id: 'work', label: 'Work', order: 1 }],
  navigation: [{ id: 'home-nav', label: 'Home', group: 'work', routeId: 'home' }],
  routes: [{ id: 'home', path: '/home', screen: () => null }],
}]);

test('the chat keeps the main navigation when the host asks for a phone bar', () => {
  const { container } = render(
    <FrontendHostProvider value={{ context: { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] }, path: '/', registry: chatBarRegistry, navigation: { mobileBar: ['home-nav'] } }}>
      <FrontendApplicationLayout moduleId="core" navigate={() => undefined}>
        <div>Chat content</div>
      </FrontendApplicationLayout>
    </FrontendHostProvider>,
  );

  expect(container.querySelector('.frontend-app-shell')).toHaveClass('frontend-app-shell--chat-nav');
  expect(screen.getByRole('navigation', { name: 'Main shortcuts' })).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).not.toBeInTheDocument();
});
