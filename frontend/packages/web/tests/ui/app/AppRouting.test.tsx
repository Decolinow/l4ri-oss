import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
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
  expect(screen.getByRole('button', { name: 'Open admin' })).toBeInTheDocument();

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
