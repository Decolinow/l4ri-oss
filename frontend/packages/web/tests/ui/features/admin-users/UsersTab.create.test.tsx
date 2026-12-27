import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { UsersTab } from '../../../../dist/features/admin-users/UsersTab.js';
import { registerNewPersonExtension } from '../../../../dist/features/admin-users/newPersonExtension.js';
import { resetAccessCatalogCache } from '../../../../dist/features/admin-access-profiles/useAccessCatalog.js';
import { catalogue, createApiMock, profileList } from '../admin-access-profiles/fixtures';

const authMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: authMocks.apiFetch }),
}));

const created = {
  userId: 'user-2', tenantId: 'tenant-a', userName: 'ana', email: 'ana@example.com', displayName: 'Ana', roles: [],
  permissions: [], profileIds: ['viewer'], authenticationProviders: ['Password'], isActive: true,
  createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z',
};

let api: ReturnType<typeof createApiMock>;

beforeEach(() => {
  resetAccessCatalogCache();
  api = createApiMock({
    'GET /api/admin/access-profiles': () => profileList,
    'GET /api/admin/permissions': () => catalogue,
    'POST /api/auth/profiles': () => created,
    'GET /api/admin/users': () => [created],
    'POST /api/admin/users/user-2/password-reset': () => ({ token: 'tok', expiresAt: '2026-01-02T00:00:00Z' }),
  });
  authMocks.apiFetch.mockReset();
  authMocks.apiFetch.mockImplementation(api.apiFetch);
});

test('a person is created without the administrator choosing a password, and gets a link to set it', async () => {
  const onUsersChange = vi.fn();
  render(<UsersTab users={[]} onUsersChange={onUsersChange} currentUserId="admin" onNotice={() => undefined} onError={() => undefined} />);

  fireEvent.click(screen.getByRole('button', { name: 'New user' }));
  expect(screen.queryByLabelText(/password/i)).toBeNull();
  expect(screen.getByText('To create the user, fill in: Name, Email, User name.')).toBeInTheDocument();
  fireEvent.change(screen.getByRole('textbox', { name: 'Name' }), { target: { value: 'Ana' } });
  fireEvent.change(screen.getByRole('textbox', { name: 'Email' }), { target: { value: 'ana@example.com' } });
  fireEvent.click(screen.getByRole('button', { name: 'Next' }));
  fireEvent.click(screen.getByRole('button', { name: 'Create user' }));

  const link = await screen.findByRole('textbox', { name: 'Set password link' });
  expect(link).toHaveValue(`${window.location.origin}/reset-password#tenant=tenant-a&token=tok`);
  const call = authMocks.apiFetch.mock.calls.find(([url]) => url === '/api/auth/profiles')!;
  const body = JSON.parse(call[1].body);
  expect(body).toMatchObject({ displayName: 'Ana', email: 'ana@example.com' });
  expect(body.password.length).toBeGreaterThanOrEqual(32);
  await waitFor(() => expect(onUsersChange).toHaveBeenCalledWith([created]));
});

afterEach(() => registerNewPersonExtension(undefined));

function openStepTwo(handlers: Record<string, () => unknown> = {}) {
  const extended = createApiMock({
    'GET /api/admin/access-profiles': () => profileList,
    'GET /api/admin/permissions': () => catalogue,
    'POST /api/auth/profiles': () => created,
    'GET /api/admin/users': () => [created],
    'POST /api/admin/users/user-2/password-reset': () => ({ token: 'tok', expiresAt: '2026-01-02T00:00:00Z' }),
    ...handlers,
  });
  authMocks.apiFetch.mockImplementation(extended.apiFetch);
  render(<UsersTab users={[]} onUsersChange={() => undefined} currentUserId="admin" onNotice={() => undefined} onError={() => undefined} />);
  fireEvent.click(screen.getByRole('button', { name: 'New user' }));
  fireEvent.change(screen.getByRole('textbox', { name: 'Name' }), { target: { value: 'Ana' } });
  fireEvent.change(screen.getByRole('textbox', { name: 'Email' }), { target: { value: 'ana@example.com' } });
  fireEvent.click(screen.getByRole('button', { name: 'Next' }));
  return extended;
}

test('without a host extension or a WhatsApp account the second step asks only for the profiles', () => {
  openStepTwo();
  expect(screen.getByText('2 of 2: what the person does')).toBeInTheDocument();
  expect(screen.queryByLabelText('WhatsApp number (optional)')).toBeNull();
  expect(screen.queryByLabelText('Role at home')).toBeNull();
});

test('the number and the host fields are saved with the person, and a failure says what is missing', async () => {
  const save = vi.fn(async () => ['Role at home: not saved']);
  registerNewPersonExtension<string>({
    initial: '',
    render: (value, onChange) => <input aria-label="Role at home" value={value} onChange={(event) => onChange(event.target.value)} />,
    save,
  });
  const mock = openStepTwo({
    'GET /api/admin/channels/whatsapp/settings': () => ({ mode: 'live', phoneNumberId: '123' }),
    'POST /api/admin/channels/sender-links': () => ({ id: 'link-1' }),
  });
  fireEvent.change(await screen.findByLabelText('WhatsApp number (optional)'), { target: { value: '+55 11 99999-0000' } });
  expect(screen.getByText(/It works at once, without confirmation/)).toBeInTheDocument();
  fireEvent.change(screen.getByLabelText('Role at home'), { target: { value: 'Adult' } });
  fireEvent.click(screen.getByRole('button', { name: 'Create user' }));

  expect(await screen.findByText('Role at home: not saved')).toBeInTheDocument();
  expect(save).toHaveBeenCalledWith('user-2', 'Adult', expect.any(Function));
  expect(mock.calls.find((call) => call.path === '/api/admin/channels/sender-links')?.body)
    .toEqual({ channel: 'whatsapp', channelAccountId: '123', senderId: '5511999990000', userId: 'user-2' });
});
