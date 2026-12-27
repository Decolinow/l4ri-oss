import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { coreFrontendModules, LariApplication, type LariFrontendModule } from '../../../dist/app/index.js';

// The real chat screen: the way home must be on the chat itself, whatever brought the user there.
const appMocks = vi.hoisted(() => ({
  profile: { userId: 'user-1', tenantId: 'default', userName: 'ada', displayName: 'Ada Lovelace', roles: [], permissions: [] },
  apiFetch: vi.fn(async (_path: string) => ({ ok: true, status: 200, json: async () => [], headers: new Headers() })),
}));

vi.mock('../../../dist/app/AuthContext.js', () => ({
  AuthProvider: ({ children }: { children: React.ReactNode }) => children,
  useAuth: () => ({
    profile: appMocks.profile,
    isLoading: false,
    accessToken: 'test-token',
    apiFetch: appMocks.apiFetch,
    logout: vi.fn(),
    authStatus: { tenantMode: 'SingleTenant' },
  }),
}));

afterEach(() => {
  window.history.pushState(null, '', '/');
});

const homeModule: LariFrontendModule = {
  id: 'brand',
  version: '1.0.0',
  label: 'Brand',
  navigationGroups: [],
  routes: [{ id: 'brand-home', path: '/brand-home', layout: 'page', screen: () => <div>Brand home screen</div> }],
  navigation: [],
};

const modules = [...coreFrontendModules, homeModule];

function header(container: HTMLElement) {
  return within(container.querySelector('.chat-header') as HTMLElement);
}

test.each(['/chat', '/chat/session-7'])('the chat opened at %s keeps a link and a menu entry to the home route', async (address) => {
  window.history.pushState(null, '', address);
  const { container } = render(<LariApplication modules={modules} landingPath="/brand-home" />);
  await screen.findByRole('textbox', { name: 'Message' });

  fireEvent.click(header(container).getByRole('button', { name: /Account menu/ }));
  expect(await screen.findByRole('menuitem', { name: /Back to home/ })).toBeInTheDocument();

  fireEvent.click(header(container).getByRole('button', { name: 'Back to home' }));
  expect(window.location.pathname).toBe('/brand-home');
  expect(await screen.findByText('Brand home screen')).toBeInTheDocument();
});

test('the account menu entry of the chat carries the host label and opens the home route', async () => {
  window.history.pushState(null, '', '/chat');
  const { container } = render(<LariApplication modules={modules} landingPath="/brand-home" navigation={{ homeLabel: 'Studio' }} />);
  await screen.findByRole('textbox', { name: 'Message' });
  expect(header(container).getByRole('button', { name: 'Studio' })).toBeInTheDocument();

  fireEvent.click(header(container).getByRole('button', { name: /Account menu/ }));
  fireEvent.click(await screen.findByRole('menuitem', { name: /Studio/ }));
  expect(window.location.pathname).toBe('/brand-home');
});

test('a chat that is itself the home offers no way home', async () => {
  window.history.pushState(null, '', '/');
  const { container } = render(<LariApplication modules={modules} />);
  await screen.findByRole('textbox', { name: 'Message' });
  expect(header(container).queryByRole('button', { name: 'Back to home' })).not.toBeInTheDocument();

  fireEvent.click(header(container).getByRole('button', { name: /Account menu/ }));
  await screen.findByRole('menuitem', { name: /Preferences/ });
  expect(screen.queryByRole('menuitem', { name: /Back to home/ })).not.toBeInTheDocument();
});
