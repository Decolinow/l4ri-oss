import React from 'react';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, test, vi } from 'vitest';
import { UserMenu } from '../../../dist/app/UserMenu.js';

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
    fireEvent.click(screen.getByText('Preferences'));
    expect(onOpenPreferences).toHaveBeenCalledTimes(1);
  });

  test('hides Administration when the user may not open it', async () => {
    render(<UserMenu onOpenPreferences={() => undefined} />);

    fireEvent.click(screen.getByRole('button', { name: 'Account menu for Ana Souza' }));

    expect(await screen.findByText('Preferences')).toBeInTheDocument();
    expect(screen.queryByText('Administration')).toBeNull();
  });

  test('Sign out signs the user out', async () => {
    render(<UserMenu onOpenPreferences={() => undefined} />);

    fireEvent.click(screen.getByRole('button', { name: 'Account menu for Ana Souza' }));
    fireEvent.click(await screen.findByText('Sign out'));

    expect(logout).toHaveBeenCalledTimes(1);
  });
});
