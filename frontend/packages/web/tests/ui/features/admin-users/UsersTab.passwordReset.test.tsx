import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { UsersTab } from '../../../../dist/features/admin-users/UsersTab.js';
import { resetAccessCatalogCache } from '../../../../dist/features/admin-access-profiles/useAccessCatalog.js';
import type { UserAccessProfile } from '../../../../dist/types/index.js';
import { catalogue, createApiMock, profileList } from '../admin-access-profiles/fixtures';

const authMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: authMocks.apiFetch }),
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
  isActive: true,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

let api: ReturnType<typeof createApiMock>;

beforeEach(() => {
  resetAccessCatalogCache();
  api = createApiMock({
    'GET /api/admin/access-profiles': () => profileList,
    'GET /api/admin/permissions': () => catalogue,
    'POST /api/admin/users/user-1/password-reset': () => ({ token: 'a b&c', expiresAt: '2026-01-02T00:00:00Z' }),
  });
  authMocks.apiFetch.mockImplementation(api.apiFetch);
});

afterEach(() => {
  authMocks.apiFetch.mockReset();
});

const show = () => render(<UsersTab users={[user]} onUsersChange={() => undefined} currentUserId="admin" onNotice={() => undefined} onError={() => undefined} />);

test('the administrator confirms and receives a link to hand over, with the token in the fragment', async () => {
  show();
  const row = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  fireEvent.click(within(row).getByRole('button', { name: /reset password.*Test User|Test User.*reset password/i }));
  expect(api.calls.some((call) => call.method === 'POST')).toBe(false);

  fireEvent.click(await screen.findByRole('button', { name: 'Create reset link' }));

  const link = await screen.findByRole('textbox', { name: 'Password reset link' });
  expect(link).toHaveValue(`${window.location.origin}/reset-password#tenant=tenant-a&token=a+b%26c`);
});
