import React from 'react';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { UsersTab } from '../../../../dist/features/admin-users/UsersTab.js';
import { resetAccessCatalogCache } from '../../../../dist/features/admin-access-profiles/useAccessCatalog.js';
import type { UserAccessProfile } from '../../../../dist/types/index.js';
import { catalogue, createApiMock, profileList } from '../admin-access-profiles/fixtures';

const authMocks = vi.hoisted(() => ({ apiFetch: vi.fn(), permissions: [] as string[] }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: authMocks.apiFetch, profile: { permissions: authMocks.permissions } }),
}));

const user: UserAccessProfile = {
  userId: 'user-1',
  tenantId: 'tenant-a',
  userName: 'owner',
  email: 'owner@example.com',
  displayName: 'Test User',
  roles: ['Viewer'],
  permissions: [],
  profileIds: ['viewer'],
  authenticationProviders: ['Password'],
  isActive: false,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

let api: ReturnType<typeof createApiMock>;

beforeEach(() => {
  resetAccessCatalogCache();
  api = createApiMock({
    'GET /api/admin/access-profiles': () => profileList,
    'GET /api/admin/permissions': () => catalogue,
    'DELETE /api/admin/users/user-1': () => ({}),
    'DELETE /api/admin/users/user-1?eraseData=true': () => ({ memoriesDeleted: 0 }),
  });
  authMocks.apiFetch.mockImplementation(api.apiFetch);
});

afterEach(() => {
  authMocks.apiFetch.mockReset();
});

const openDeletion = async (onUsersChange: (users: UserAccessProfile[]) => void) => {
  render(<UsersTab users={[user]} onUsersChange={onUsersChange} currentUserId="admin" onNotice={() => undefined} onError={() => undefined} />);
  fireEvent.click(await screen.findByRole('button', { name: /^Inactive/ }));
  const row = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  fireEvent.click(within(row).getByRole('button', { name: /more actions/i }));
  fireEvent.click(await screen.findByRole('menuitem', { name: /delete user/i }));
  return screen.findByRole('dialog');
};

test('an inactive user is deleted only after the confirmation, keeping their data by default', async () => {
  const onUsersChange = vi.fn();
  const dialog = await openDeletion(onUsersChange);
  expect(api.calls.some((call) => call.method === 'DELETE')).toBe(false);
  expect(within(dialog).getByRole('checkbox', { name: 'Also delete their data' })).not.toBeChecked();

  fireEvent.click(within(dialog).getByRole('button', { name: /Delete user/ }));

  await vi.waitFor(() => expect(onUsersChange).toHaveBeenCalledWith([]));
  expect(api.calls.find((call) => call.method === 'DELETE')?.path).toBe('/api/admin/users/user-1');
});

test('the files of a person are offered only to who holds the permission', async () => {
  const openMenu = async () => {
    render(<UsersTab users={[user]} onUsersChange={() => undefined} currentUserId="admin" onNotice={() => undefined} onError={() => undefined} />);
    fireEvent.click(await screen.findByRole('button', { name: /^Inactive/ }));
    const row = (await screen.findByText('Test User')).closest('li') as HTMLElement;
    fireEvent.click(within(row).getByRole('button', { name: /more actions/i }));
    await screen.findByRole('menuitem', { name: /delete user/i });
  };

  await openMenu();
  expect(screen.queryByRole('menuitem', { name: /files/i })).toBeNull();
  cleanup();

  authMocks.permissions = ['lari.media.manage_all'];
  await openMenu();
  expect(screen.getByRole('menuitem', { name: /files/i })).toBeTruthy();
  authMocks.permissions = [];
});

test('ticking the box asks for the data to be erased too', async () => {
  const onUsersChange = vi.fn();
  const dialog = await openDeletion(onUsersChange);

  fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Also delete their data' }));
  fireEvent.click(within(dialog).getByRole('button', { name: /Delete user/ }));

  await vi.waitFor(() => expect(onUsersChange).toHaveBeenCalledWith([]));
  expect(api.calls.find((call) => call.method === 'DELETE')?.path).toBe('/api/admin/users/user-1?eraseData=true');
});
