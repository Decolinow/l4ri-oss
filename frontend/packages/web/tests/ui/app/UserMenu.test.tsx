import React from 'react';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import { UserMenu } from '../../../dist/app/UserMenu.js';
import { FrontendHostProvider } from '../../../dist/app/frontend/frontendHostContext.js';

const logout = vi.fn();

vi.mock('../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: { displayName: 'Ana Souza', userName: 'ana', email: 'ana@example.com', tenantId: 'default', roles: ['Administrator'] },
    logout,
  }),
}));

afterEach(() => {
  cleanup();
  logout.mockClear();
});

describe('UserMenu', () => {
  test('opens without a deprecation warning from antd', async () => {
    const warnings: string[] = [];
    const record = (...args: unknown[]) => { warnings.push(args.join(' ')); };
    vi.spyOn(console, 'warn').mockImplementation(record);
    vi.spyOn(console, 'error').mockImplementation(record);
    render(<UserMenu onOpenPreferences={() => undefined} />);

    fireEvent.click(screen.getByRole('button', { name: 'Account menu for Ana Souza' }));

    expect(await screen.findByText('Preferences')).toBeInTheDocument();
    expect(warnings.filter((warning) => warning.includes('deprecated'))).toEqual([]);
    expect(document.querySelector('.user-menu__dropdown')).not.toBeNull();
  });

  test('shows the user and opens a menu with Preferences, Administration and Sign out', async () => {
    const onOpenPreferences = vi.fn();
    const onOpenAdmin = vi.fn();
    render(<UserMenu onOpenPreferences={onOpenPreferences} onOpenAdmin={onOpenAdmin} />);

    const trigger = screen.getByRole('button', { name: 'Account menu for Ana Souza' });
    expect(trigger.getAttribute('aria-expanded')).toBe('false');
    fireEvent.click(trigger);

    expect(await screen.findByText('Preferences')).toBeInTheDocument();
    expect(screen.getByText('ana@example.com')).toBeInTheDocument();
    expect(screen.getByText('Administration')).toBeInTheDocument();
    // The internal code of the only workspace is not a company name.
    expect(screen.getByText('Administrator')).toBeInTheDocument();
    expect(screen.queryByText(/default/)).toBeNull();
    fireEvent.click(screen.getByText('Preferences'));
    expect(onOpenPreferences).toHaveBeenCalledTimes(1);
  });

  test('hides Administration when the user may not open it', async () => {
    render(<UserMenu onOpenPreferences={() => undefined} />);

    fireEvent.click(screen.getByRole('button', { name: 'Account menu for Ana Souza' }));

    expect(await screen.findByText('Preferences')).toBeInTheDocument();
    expect(screen.queryByText('Administration')).toBeNull();
  });

  test('closes when the route changes', async () => {
    const hostValue = (path: string) => ({
      context: { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] },
      path,
    });
    const { rerender } = render(
      <FrontendHostProvider value={hostValue('/a')}><UserMenu onOpenPreferences={() => undefined} /></FrontendHostProvider>,
    );
    const trigger = screen.getByRole('button', { name: 'Account menu for Ana Souza' });
    fireEvent.click(trigger);
    expect(await screen.findByText('Preferences')).toBeInTheDocument();
    expect(trigger.getAttribute('aria-expanded')).toBe('true');

    rerender(
      <FrontendHostProvider value={hostValue('/b')}><UserMenu onOpenPreferences={() => undefined} /></FrontendHostProvider>,
    );
    await waitFor(() => expect(trigger.getAttribute('aria-expanded')).toBe('false'));
  });

  test('Sign out signs the user out', async () => {
    render(<UserMenu onOpenPreferences={() => undefined} />);

    fireEvent.click(screen.getByRole('button', { name: 'Account menu for Ana Souza' }));
    fireEvent.click(await screen.findByText('Sign out'));

    expect(logout).toHaveBeenCalledTimes(1);
  });
});
