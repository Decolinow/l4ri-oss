import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { UsersTab } from '../../../../dist/features/admin-users/UsersTab.js';
import { resetAccessCatalogCache } from '../../../../dist/features/admin-access-profiles/useAccessCatalog.js';
import type { UserAccessProfile } from '../../../../dist/types/index.js';
import { catalogue, createApiMock, profileList } from '../admin-access-profiles/fixtures';
import recordedUsers from './usersWire/serviceAccount.json';

const authMocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: authMocks.apiFetch }),
}));

const fixtureUser: UserAccessProfile = {
  userId: 'user-1',
  tenantId: 'tenant-a',
  userName: 'owner',
  email: 'owner@example.com',
  displayName: 'Test User',
  roles: ['Viewer'],
  permissions: ['lari.runs.execute'],
  profileIds: ['viewer'],
  profiles: [{ id: 'viewer', name: 'Viewer', builtIn: true }],
  authenticationProviders: [],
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
    'PUT /api/admin/users/user-1': (call) => ({
      ...fixtureUser,
      isActive: call.body?.isActive,
      profileIds: call.body?.profileIds,
      profiles: (call.body?.profileIds as string[]).map((id) => ({ id, name: id, builtIn: id === 'viewer' })),
    }),
  });
  authMocks.apiFetch.mockImplementation(api.apiFetch);
});

afterEach(() => {
  authMocks.apiFetch.mockReset();
});

function UsersTabHarness({ onUsersChange, currentUserId = 'another-user' }: { onUsersChange?: (users: UserAccessProfile[]) => void; currentUserId?: string }) {
  const [users, setUsers] = React.useState<UserAccessProfile[]>([fixtureUser]);
  const updateUsers = (nextUsers: UserAccessProfile[]) => {
    onUsersChange?.(nextUsers);
    setUsers(nextUsers);
  };
  return <UsersTab users={users} onUsersChange={updateUsers} currentUserId={currentUserId} onNotice={() => undefined} onError={() => undefined} />;
}

async function openEditDialog(currentUserId?: string) {
  render(<UsersTabHarness currentUserId={currentUserId} />);
  const userRow = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  fireEvent.click(within(userRow).getByRole('button', { name: 'Edit Test User' }));
  return screen.findByRole('dialog');
}

test('shows the profiles a user holds as tags in the table', async () => {
  render(<UsersTabHarness />);
  const row = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  expect(within(row).getByText('Viewer')).toBeInTheDocument();
  expect(within(row).getByText('Access profiles')).toBeInTheDocument();
});

test('assigns profiles with a multi-select and saves only isActive and profileIds', async () => {
  const onUsersChange = vi.fn();
  render(<UsersTabHarness onUsersChange={onUsersChange} />);
  const row = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  fireEvent.click(within(row).getByRole('button', { name: 'Edit Test User' }));
  const dialog = await screen.findByRole('dialog');

  fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: 'Access profiles' }));
  fireEvent.click(await screen.findByRole('option', { name: 'Auditor' }));
  fireEvent.click(within(dialog).getByRole('button', { name: /Save user$/i }));

  await waitFor(() => expect(api.calls.some((call) => call.method === 'PUT')).toBe(true));
  const put = api.calls.find((call) => call.method === 'PUT')!;
  expect(put.path).toBe('/api/admin/users/user-1');
  expect(put.body).toEqual({ isActive: true, profileIds: ['viewer', 'apf_auditor'] });
  await waitFor(() => expect(onUsersChange).toHaveBeenCalledWith([expect.objectContaining({ profileIds: ['viewer', 'apf_auditor'] })]));
});

test('labels built-in profiles in the list', async () => {
  const dialog = await openEditDialog();
  fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: 'Access profiles' }));
  expect(await screen.findByRole('option', { name: 'Administrator (built-in)' })).toBeInTheDocument();
  expect(screen.getByRole('option', { name: 'Auditor' })).toBeInTheDocument();
});

test('shows the effective permissions of the chosen profiles, read-only, and updates them as the choice changes', async () => {
  const dialog = await openEditDialog();
  expect(await within(dialog).findByText('Effective permissions: 1')).toBeInTheDocument();

  fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: 'Access profiles' }));
  fireEvent.click(await screen.findByRole('option', { name: 'Auditor' }));
  expect(await within(dialog).findByText('Effective permissions: 2')).toBeInTheDocument();

  fireEvent.click(within(dialog).getByRole('button', { name: 'Show list' }));
  expect(await screen.findByText('Read the audit log')).toBeInTheDocument();
  // The effective list is information: there is no control to edit a permission here.
  expect(within(dialog).queryByRole('combobox', { name: /permissions/i })).toBeNull();
});

test('does not send roles or permissions: the request type is closed', async () => {
  const dialog = await openEditDialog();
  fireEvent.click(within(dialog).getByRole('button', { name: /Save user$/i }));
  await waitFor(() => expect(api.calls.some((call) => call.method === 'PUT')).toBe(true));
  expect(Object.keys(api.calls.find((call) => call.method === 'PUT')!.body!).sort()).toEqual(['isActive', 'profileIds']);
});

test('has no dead "Invite user" action: users come from the identity provider', async () => {
  render(<UsersTabHarness />);
  expect(await screen.findByText('Test User')).toBeInTheDocument();
  expect(screen.getByRole('searchbox', { name: 'Search users' })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /invite user/i })).not.toBeInTheDocument();
});

test('shows the account status as a coloured text tag', async () => {
  render(<UsersTabHarness />);
  const row = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  expect(within(row).getByText('Active').closest('.ant-tag')).toHaveClass('ant-tag-success');
});

test('lists the users as adaptive record rows with no table and no sideways scroller', async () => {
  const { container } = render(<UsersTabHarness />);
  await screen.findByText('Test User');
  expect(container.querySelector('[data-layout="rows"]')).not.toBeNull();
  expect(container.querySelector('.ant-table, .ant-table-content, .ant-table-body')).toBeNull();
  expect(container.querySelector('[style*="overflow-x"]')).toBeNull();
});

test('puts the Active switch in the dialog body: the footer holds Cancel and the primary action only', async () => {
  const dialog = await openEditDialog();
  const toggle = within(dialog).getByRole('switch', { name: 'Active' });
  const footer = dialog.querySelector('.lari-form-footer') as HTMLElement;
  expect(footer).not.toContainElement(toggle);
  expect(dialog.querySelector('.ant-modal-body')).toContainElement(toggle);
  expect(within(footer).getAllByRole('button').map((button) => button.textContent?.trim())).toEqual(['Cancel', 'Save user']);
});

test('keeps the signed-in administrator from deactivating themselves and says why', async () => {
  const dialog = await openEditDialog('user-1');
  expect(within(dialog).getByRole('switch', { name: 'Active' })).toBeDisabled();
  expect(within(dialog).getByText('You cannot deactivate your own account.')).toBeInTheDocument();
});

test('marks the row actions of the users table so the Edit icon can be a 44 px tap target on a phone', async () => {
  const { container } = render(<UsersTabHarness />);
  await screen.findByText('Test User');
  expect(container.querySelector('.users-tab .lari-row-actions__button')).not.toBeNull();
});

test('reads a user whose profiles come as text or as objects without calling a string method on an object', async () => {
  const mixed = { ...fixtureUser, profileIds: undefined, profiles: ['viewer', { id: 'apf_auditor', name: 'Auditor', builtIn: false }] } as unknown as UserAccessProfile;
  render(<UsersTab users={[mixed]} onUsersChange={() => undefined} currentUserId="another-user" onNotice={() => undefined} onError={() => undefined} />);
  const row = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  expect(within(row).getByText('Auditor')).toBeInTheDocument();
  fireEvent.click(within(row).getByRole('button', { name: 'Edit Test User' }));
  const dialog = await screen.findByRole('dialog');
  fireEvent.click(within(dialog).getByRole('button', { name: /Save user$/i }));
  await waitFor(() => expect(api.calls.some((call) => call.method === 'PUT')).toBe(true));
  expect(api.calls.find((call) => call.method === 'PUT')!.body).toEqual({ isActive: true, profileIds: ['viewer', 'apf_auditor'] });
});

test('marks the service account of the recorded user list of the API, and only that one', async () => {
  render(<UsersTab users={recordedUsers as UserAccessProfile[]} onUsersChange={() => undefined} currentUserId="another-user" onNotice={() => undefined} onError={() => undefined} />);
  const serviceRow = (await screen.findByText('Stage runner')).closest('li') as HTMLElement;
  expect(within(serviceRow).getByText('Service account')).toBeInTheDocument();
  expect(within(serviceRow).queryByRole('button', { name: /Edit/ })).not.toBeInTheDocument();

  const personRow = screen.getByRole('button', { name: 'Edit admin' }).closest('li') as HTMLElement;
  expect(within(personRow).queryByText('Service account')).not.toBeInTheDocument();
});

test('marks a service account and offers no Edit for it, while a person keeps the Edit action', async () => {
  const serviceUser: UserAccessProfile = {
    ...fixtureUser,
    userId: 'svc-1',
    userName: 'stage-runner',
    email: 'stage-runner@example.com',
    displayName: 'Stage runner',
    isServiceAccount: true,
  };
  render(
    <UsersTab users={[fixtureUser, serviceUser]} onUsersChange={() => undefined} currentUserId="another-user" onNotice={() => undefined} onError={() => undefined} />,
  );
  const personRow = (await screen.findByText('Test User')).closest('li') as HTMLElement;
  expect(within(personRow).getByRole('button', { name: 'Edit Test User' })).toBeInTheDocument();
  expect(within(personRow).queryByText('Service account')).not.toBeInTheDocument();

  const serviceRow = screen.getByText('Stage runner').closest('li') as HTMLElement;
  expect(within(serviceRow).getByText('Service account')).toBeInTheDocument();
  expect(within(serviceRow).queryByRole('button', { name: /Edit/ })).not.toBeInTheDocument();
});

test('shows the refusal for the last holder of a restricted permission inside the dialog, with the permission in words', async () => {
  api = createApiMock({
    'GET /api/admin/access-profiles': () => profileList,
    'GET /api/admin/permissions': () => catalogue,
    'PUT /api/admin/users/user-1': () => [409, {
      message: "The permission 'lari.secrets.manage' is grant-restricted and this user is its last active holder: assign it to another user first.",
      code: 'last_restricted_holder',
      permission: 'lari.secrets.manage',
    }],
  });
  authMocks.apiFetch.mockImplementation(api.apiFetch);
  const dialog = await openEditDialog();
  fireEvent.click(within(dialog).getByRole('button', { name: /Save user/ }));

  const alert = await within(dialog).findByRole('alert');
  expect(alert).toHaveTextContent('This change would leave a restricted permission without a holder');
  expect(alert).toHaveTextContent('"Manage secrets" can be granted only by a person who holds it');
  // The dialog stays open so the person can change the profiles and try again.
  expect(within(dialog).getByRole('button', { name: /Save user/ })).toBeInTheDocument();
});

test('opens on the active users, and a press of Inactive shows the rest', async () => {
  const inactive = { ...fixtureUser, userId: 'user-2', userName: 'gone', email: 'gone@example.com', displayName: 'Gone User', isActive: false };
  render(<UsersTab users={[fixtureUser, inactive]} onUsersChange={() => undefined} onNotice={() => undefined} onError={() => undefined} />);

  expect(await screen.findByText('Test User')).toBeInTheDocument();
  expect(screen.queryByText('Gone User')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /^Active/ }));
  expect(await screen.findByText('Gone User')).toBeInTheDocument();
});

test('opening a row opens the editor of that user', async () => {
  render(<UsersTab users={[fixtureUser]} onUsersChange={() => undefined} onNotice={() => undefined} onError={() => undefined} />);
  fireEvent.click(await screen.findByText('Test User'));
  expect(await screen.findByRole('dialog')).toHaveTextContent('Test User');
});
