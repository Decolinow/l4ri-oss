import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { coreFrontendModules, LariApplication, type LariFrontendModule } from '../../../dist/app/index.js';
import { useLariDensity } from '../../../dist/ui.js';

const appMocks = vi.hoisted(() => ({
  apiFetch: vi.fn().mockResolvedValue({ ok: true, json: async () => [] }),
  profile: {
    roles: ['Administrator'],
    permissions: ['lari.system.configure'],
  },
  authStatus: { tenantMode: 'MultiTenant' as 'SingleTenant' | 'MultiTenant' },
}));

vi.mock('../../../dist/app/AuthContext.js', () => ({
  AuthProvider: ({ children }: { children: React.ReactNode }) => children,
  useAuth: () => ({
    profile: appMocks.profile,
    isLoading: false,
    apiFetch: appMocks.apiFetch,
    authStatus: appMocks.authStatus,
  }),
}));

vi.mock('../../../dist/pages/ChatPage/LariChat.js', () => ({ default: ({ onOpenAdmin }: { onOpenAdmin?: () => void }) => (
  <button type="button" onClick={onOpenAdmin}>Open admin</button>
)}));

vi.mock('../../../dist/features/trace/RunTraceView.js', () => ({
  RunTraceView: ({ runId }: { runId: string }) => <div>Trace for {runId}</div>,
}));

vi.mock('../../../dist/pages/AdminPage/AdminPage.js', () => ({ default: ({ onBack }: { onBack: () => void }) => (
  <button type="button" onClick={onBack}>Back to chat</button>
)}));

afterEach(() => {
  window.history.pushState(null, '', '/');
  appMocks.authStatus.tenantMode = 'MultiTenant';
});

function probeModule(): LariFrontendModule {
  return {
    id: 'probe',
    version: '1.0.0',
    label: 'Probe',
    navigationGroups: [{ id: 'probe-nav', label: 'Probe' }],
    routes: [{
      id: 'probe-route',
      path: '/probe',
      layout: 'page',
      screen: ({ context }) => {
        const density = useLariDensity();
        return <div>mode={String(context.tenantMode)} density={density}</div>;
      },
    }],
    navigation: [
      { id: 'probe-single', label: 'Single tenant entry', group: 'probe-nav', routeId: 'probe-route', visibleWhen: (context) => context.tenantMode === 'SingleTenant' },
      { id: 'probe-multi', label: 'Multi tenant entry', group: 'probe-nav', routeId: 'probe-route', visibleWhen: (context) => context.tenantMode === 'MultiTenant' },
    ],
  };
}

test.each(['SingleTenant', 'MultiTenant'] as const)('passes authStatus.tenantMode %s to the module context and gates', async (mode) => {
  appMocks.authStatus.tenantMode = mode;
  window.history.pushState(null, '', '/probe');
  render(<LariApplication modules={[probeModule()]} />);

  expect(await screen.findByText(new RegExp(`mode=${mode}`))).toBeInTheDocument();
  const shown = mode === 'SingleTenant' ? 'Single tenant entry' : 'Multi tenant entry';
  const hidden = mode === 'SingleTenant' ? 'Multi tenant entry' : 'Single tenant entry';
  expect((await screen.findAllByText(shown)).length).toBeGreaterThan(0);
  expect(screen.queryByText(hidden)).not.toBeInTheDocument();
});

test('passes the density prop to the theme provider and defaults to comfortable', async () => {
  window.history.pushState(null, '', '/probe');
  const { unmount } = render(<LariApplication modules={[probeModule()]} />);
  expect(await screen.findByText(/density=comfortable/)).toBeInTheDocument();
  unmount();

  render(<LariApplication modules={[probeModule()]} density="compact" />);
  expect(await screen.findByText(/density=compact/)).toBeInTheDocument();
});

test('deep-links to administration and preserves browser navigation semantics', async () => {
  window.history.pushState(null, '', '/admin');
  render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByRole('button', { name: 'Back to chat' })).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: 'Back to chat' }));
  expect(window.location.pathname).toBe('/');
  expect(await screen.findByRole('button', { name: 'Open admin' })).toBeInTheDocument();

  fireEvent.click(screen.getByRole('button', { name: 'Open admin' }));
  expect(window.location.pathname).toBe('/admin');
  expect(await screen.findByRole('button', { name: 'Back to chat' })).toBeInTheDocument();
});

test('renders the run trace route inside the application shell', async () => {
  window.history.pushState(null, '', '/runs/run-42');
  const { container } = render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByText('Trace for run-42')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).not.toBeInTheDocument();
});

test('keeps the chat route as a full-bleed workspace', async () => {
  window.history.pushState(null, '', '/');
  const { container } = render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByRole('button', { name: 'Open admin' })).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).not.toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).toBeInTheDocument();
});

test('shows a real not-found screen with a link home for an unknown URL', async () => {
  window.history.pushState(null, '', '/does-not-exist');
  const { container } = render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByRole('heading', { level: 1, name: 'Page not found' })).toBeInTheDocument();
  expect(container.querySelector('.lari-page-header')).toBeInTheDocument();
  expect(screen.getByText('/does-not-exist')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Open admin' })).not.toBeInTheDocument();
  // The URL is left alone: the screen must not silently rewrite it to chat.
  expect(window.location.pathname).toBe('/does-not-exist');

  fireEvent.click(screen.getByRole('button', { name: 'Back to chat' }));
  expect(window.location.pathname).toBe('/');
  expect(await screen.findByRole('button', { name: 'Open admin' })).toBeInTheDocument();
});

test('lets the host replace the not-found screen', async () => {
  window.history.pushState(null, '', '/nope');
  render(
    <LariApplication
      modules={coreFrontendModules}
      notFound={({ path }) => <div>Custom missing page {path}</div>}
    />,
  );

  expect(await screen.findByText('Custom missing page /nope')).toBeInTheDocument();
});

test('opens the admin page, not a not-found screen, for /admin?tab=tenants without the tenant-management permission', async () => {
  // The shell hands the URL to the admin page, which sends the user to System with a notice (covered in the AdminPage tests).
  window.history.pushState(null, '', '/admin?tab=tenants');
  render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByRole('button', { name: 'Back to chat' })).toBeInTheDocument();
  expect(screen.queryByRole('heading', { name: 'Page not found' })).not.toBeInTheDocument();

});

test('marks the sidebar entry of the tab named in the admin query form as current', async () => {
  window.history.pushState(null, '', '/admin?tab=users');
  const { container } = render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByRole('button', { name: 'Back to chat' })).toBeInTheDocument();
  const current = Array.from(container.querySelectorAll('[aria-current="page"]')).map((node) => node.textContent);
  expect(current).toEqual(['Users']);
});

function landingModule(): LariFrontendModule {
  return {
    id: 'landing-probe',
    version: '1.0.0',
    label: 'Landing probe',
    navigationGroups: [{ id: 'landing-probe', label: 'Landing probe' }],
    routes: [{ id: 'brand-home', path: '/brand-home', layout: 'page', screen: () => <div>Brand home screen</div> }],
    navigation: [{ id: 'brand-home-nav', label: 'Brand home', group: 'landing-probe', routeId: 'brand-home' }],
  };
}

test('opens the landing route the host names instead of the chat when the address is the root', async () => {
  window.history.pushState(null, '', '/');
  render(<LariApplication modules={[...coreFrontendModules, landingModule()]} landingPath="/brand-home" />);

  expect(await screen.findByText('Brand home screen')).toBeInTheDocument();
  // The root address is replaced, not pushed: Back does not return to a root that only redirects.
  expect(window.location.pathname).toBe('/brand-home');
  expect(screen.queryByRole('button', { name: 'Open admin' })).not.toBeInTheDocument();
});

test('keeps the chat reachable at /chat and sends "Back to home" to the landing route', async () => {
  window.history.pushState(null, '', '/chat');
  render(<LariApplication modules={[...coreFrontendModules, landingModule()]} landingPath="/brand-home" />);

  expect(await screen.findByRole('button', { name: 'Open admin' })).toBeInTheDocument();
  expect(window.location.pathname).toBe('/chat');

  window.history.pushState(null, '', '/approvals');
  window.dispatchEvent(new PopStateEvent('popstate'));
  fireEvent.click(await screen.findByRole('button', { name: 'Back to home' }));
  expect(window.location.pathname).toBe('/brand-home');
});

test('falls back to the chat when the landing route is not registered or not visible to the user', async () => {
  window.history.pushState(null, '', '/');
  const { unmount } = render(<LariApplication modules={coreFrontendModules} landingPath="/nowhere" />);
  expect(await screen.findByRole('button', { name: 'Open admin' })).toBeInTheDocument();
  expect(window.location.pathname).toBe('/');
  unmount();

  // Only same-origin absolute paths count: a protocol-relative address is ignored.
  render(<LariApplication modules={[...coreFrontendModules, landingModule()]} landingPath="//evil.example/x" />);
  expect(await screen.findByRole('button', { name: 'Open admin' })).toBeInTheDocument();
  expect(window.location.pathname).toBe('/');
});

test('does not change the root address when the host sets no landing route', async () => {
  window.history.pushState(null, '', '/');
  render(<LariApplication modules={[...coreFrontendModules, landingModule()]} />);
  expect(await screen.findByRole('button', { name: 'Open admin' })).toBeInTheDocument();
  expect(window.location.pathname).toBe('/');
});

test('the not-found screen offers the landing route as home when the host names one', async () => {
  window.history.pushState(null, '', '/missing');
  const { container } = render(<LariApplication modules={[...coreFrontendModules, landingModule()]} landingPath="/brand-home" />);
  await screen.findByRole('heading', { level: 1, name: 'Page not found' });
  // The sidebar has a "Back to home" button too; this is the one in the page header.
  fireEvent.click(within(container.querySelector('.lari-page-header') as HTMLElement).getByRole('button', { name: 'Back to home' }));
  expect(window.location.pathname).toBe('/brand-home');
  expect(await screen.findByText('Brand home screen')).toBeInTheDocument();
});

function gatedModule(gate: { requiredBackendModule?: string; visibleWhen?: () => boolean }): LariFrontendModule {
  return {
    id: 'sales',
    version: '1.0.0',
    label: 'Sales',
    ...gate,
    navigationGroups: [{ id: 'sales-nav', label: 'Sales' }],
    routes: [{ id: 'sales-home', path: '/sales', layout: 'page', screen: () => <div>Sales home</div> }],
    navigation: [{ id: 'sales-entry', label: 'Sales', group: 'sales-nav', routeId: 'sales-home' }],
  };
}

test('says a module is not turned on when its address is switched off for the workspace', async () => {
  window.history.pushState(null, '', '/sales');
  render(<LariApplication modules={[...coreFrontendModules, gatedModule({ requiredBackendModule: 'Sales' })]} />);

  // The screen is headed by the module's own name.
  expect(await screen.findByRole('heading', { level: 1, name: 'Sales' })).toBeInTheDocument();
  expect(screen.getByText(/Sales is not turned on for this workspace\./)).toBeInTheDocument();
  expect(screen.queryByText(/There is nothing at/)).not.toBeInTheDocument();
  expect(document.title).toBe('Page not found · Lari');
});

test('does not claim a module is off when something else hides it (a gate), or when nothing is installed there', async () => {
  window.history.pushState(null, '', '/sales');
  const { unmount } = render(<LariApplication modules={[...coreFrontendModules, gatedModule({ visibleWhen: () => false })]} />);
  // A gate hides the page from this person: the screen says their role does not reach it, not that a module is off.
  expect(await screen.findByText('Your access profile does not open this page.')).toBeInTheDocument();
  expect(screen.queryByText(/is not turned on/)).not.toBeInTheDocument();
  expect(screen.queryByText('Page not found')).not.toBeInTheDocument();
  unmount();

  window.history.pushState(null, '', '/nothing-here');
  render(<LariApplication modules={coreFrontendModules} />);
  expect(await screen.findByText('/nothing-here')).toBeInTheDocument();
  expect(screen.queryByText(/is not turned on/)).not.toBeInTheDocument();
});

test('leaves /login once someone is signed in, instead of showing the not-found screen', async () => {
  window.history.pushState(null, '', '/login');
  render(<LariApplication modules={coreFrontendModules} />);

  await vi.waitFor(() => expect(window.location.pathname).toBe('/'));
  expect(screen.queryByText('Page not found')).not.toBeInTheDocument();
});
