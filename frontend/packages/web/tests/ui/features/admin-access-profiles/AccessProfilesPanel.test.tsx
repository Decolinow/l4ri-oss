import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import AccessProfilesPanel from '../../../../dist/features/admin-access-profiles/AccessProfilesPanel.js';
import { resetAccessCatalogCache } from '../../../../dist/features/admin-access-profiles/useAccessCatalog.js';
import { administrator, auditor, catalogue, createApiMock, profileList, viewer } from './fixtures';
import { testsVisibility } from '../../../../dist/utils/showTests.js';

const authMocks = vi.hoisted(() => ({ apiFetch: vi.fn(), profile: null as any }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: authMocks.apiFetch, profile: authMocks.profile }),
}));

let api: ReturnType<typeof createApiMock>;
let handlers: Record<string, (call: any) => unknown>;
const onNotice = vi.fn();
const onError = vi.fn();

function install(extra: Record<string, (call: any) => unknown> = {}) {
  handlers = {
    'GET /api/admin/access-profiles': () => profileList,
    'GET /api/admin/permissions': () => catalogue,
    'GET /api/admin/access-profiles/apf_auditor/usage': () => ({
      users: [{ userId: 'u1', displayName: 'Ada', email: 'ada@example.com', isActive: true }], userCount: 2, agents: [], agentCount: 0, registrationDefault: false,
    }),
    ...extra,
  };
  api = createApiMock(handlers);
  authMocks.apiFetch.mockImplementation(api.apiFetch);
}

beforeEach(() => {
  resetAccessCatalogCache();
  authMocks.profile = null;
  onNotice.mockReset();
  onError.mockReset();
  install();
});

afterEach(() => authMocks.apiFetch.mockReset());

const renderPanel = () => render(<AccessProfilesPanel onNotice={onNotice} onError={onError} />);
const rowOf = async (name: string) => (await screen.findByText(name)).closest('tr') as HTMLElement;

describe('list', () => {
  test('lists built-in profiles first with a Built-in badge and user counts', async () => {
    renderPanel();
    const adminRow = await rowOf('Administrator');
    expect(within(adminRow).getByText('Built-in')).toBeInTheDocument();
    const names = screen.getAllByRole('row').slice(1).map((row) => within(row).queryByText(/^(Administrator|Viewer|Auditor)$/)?.textContent);
    expect(names.slice(0, 3)).toEqual(['Administrator', 'Viewer', 'Auditor']);
    expect(within(await rowOf('Auditor')).queryByText('Built-in')).toBeNull();
    expect(within(await rowOf('Viewer')).getByText('3')).toBeInTheDocument();
  });

  test('searches by name and description', async () => {
    // The search box appears from ten rows on.
    const filler = Array.from({ length: 7 }, (_, i) => ({ ...auditor, id: `apf_filler${i}`, name: `Filler ${i}`, description: '' }));
    install({ 'GET /api/admin/access-profiles': () => ({ ...profileList, items: [...profileList.items, ...filler] }) });
    renderPanel();
    await screen.findByText('Auditor');
    fireEvent.change(screen.getByRole('searchbox', { name: /search access profiles/i }), { target: { value: 'audit log' } });
    await waitFor(() => expect(screen.queryByText('Viewer')).toBeNull());
    expect(screen.getByText('Auditor')).toBeInTheDocument();
  });

  test('invites the first custom profile when there is none', async () => {
    install({ 'GET /api/admin/access-profiles': () => ({ ...profileList, items: [administrator, viewer] }) });
    renderPanel();
    expect(await screen.findByText('No custom access profiles yet')).toBeInTheDocument();
    expect(screen.getAllByRole('button', { name: /New access profile$/ })).toHaveLength(1);
  });

  test('shows a load failure with Retry instead of an empty table', async () => {
    let attempts = 0;
    install({ 'GET /api/admin/access-profiles': () => (++attempts === 1 ? [500, { message: 'boom' }] : profileList) });
    renderPanel();
    fireEvent.click(await screen.findByRole('button', { name: 'Retry' }));
    expect(await screen.findByText('Auditor')).toBeInTheDocument();
  });

  test('shows the permission-denied state when the list answers 403 permission_required', async () => {
    install({ 'GET /api/admin/access-profiles': () => [403, { message: 'no', code: 'permission_required', permission: 'lari.profiles.manage' }] });
    renderPanel();
    expect(await screen.findByText('You do not have access')).toBeInTheDocument();
    expect(screen.queryByText('Auditor')).toBeNull();
  });
});

describe('editor', () => {
  const openAuditor = async () => {
    renderPanel();
    fireEvent.click(within(await rowOf('Auditor')).getByRole('button', { name: /Edit Auditor/ }));
    return screen.findByRole('dialog');
  };

  test('groups permissions by area from the catalogue with labels and descriptions', async () => {
    const dialog = await openAuditor();
    expect(within(dialog).getByRole('group', { name: /Agents and runs/ })).toBeInTheDocument();
    expect(within(dialog).getByRole('group', { name: /Governance/ })).toBeInTheDocument();
    expect(within(dialog).getByRole('checkbox', { name: /Read the audit log/ })).toBeChecked();
    expect(within(dialog).getByText('Start runs and chat with agents.')).toBeInTheDocument();
    expect(within(dialog).getByText('tool')).toBeInTheDocument();
  });

  test('does not offer the host-level permissions as checkboxes', async () => {
    const dialog = await openAuditor();
    expect(within(dialog).queryByRole('checkbox', { name: /Manage organizations/ })).toBeNull();
    expect(within(dialog).queryByRole('checkbox', { name: /View platform status/ })).toBeNull();
  });

  test('disables a permission the caller does not hold and says why', async () => {
    const dialog = await openAuditor();
    expect(within(dialog).getByRole('checkbox', { name: /Manage secrets/ })).toBeDisabled();
    expect(within(dialog).getByText('You do not hold this permission.')).toBeInTheDocument();
  });

  test('says that a grant-restricted permission can only be granted by a holder, even an Administrator', async () => {
    const restricted = {
      id: 'sample.module.privileged', label: 'Privileged sample operations', description: 'Declared by the sample module.', source: 'module',
      hostLevel: false, grantable: false, restrictedGrant: true, grantReason: 'restricted_grant', declaredBy: [],
    };
    install({
      'GET /api/admin/permissions': () => ({
        ...catalogue,
        areas: [...catalogue.areas, { id: 'sample', label: 'Sample', order: 3, permissions: [restricted] }],
      }),
    });
    const dialog = await openAuditor();
    const box = within(dialog).getByRole('checkbox', { name: /Privileged sample operations/ });
    expect(box).toBeDisabled();
    expect(within(dialog).getByText('Only someone who holds this permission can grant it, even an Administrator.')).toBeInTheDocument();
    // A permission that is merely not held keeps its own sentence.
    expect(within(dialog).getByText('You do not hold this permission.')).toBeInTheDocument();
  });

  test('a restricted permission the caller holds is an ordinary, enabled checkbox', async () => {
    const held = {
      id: 'sample.module.privileged', label: 'Privileged sample operations', description: 'Declared by the sample module.', source: 'module',
      hostLevel: false, grantable: true, restrictedGrant: true, grantReason: null, declaredBy: [],
    };
    install({
      'GET /api/admin/permissions': () => ({
        ...catalogue,
        areas: [...catalogue.areas, { id: 'sample', label: 'Sample', order: 3, permissions: [held] }],
      }),
    });
    const dialog = await openAuditor();
    expect(within(dialog).getByRole('checkbox', { name: /Privileged sample operations/ })).toBeEnabled();
    expect(within(dialog).queryByText('Only someone who holds this permission can grant it, even an Administrator.')).toBeNull();
  });

  test('select all in an area is tri-state and skips what cannot be granted', async () => {
    const dialog = await openAuditor();
    const selectAll = within(dialog).getByRole('checkbox', { name: 'Select all in Governance' });
    expect(selectAll).toHaveAttribute('aria-checked', 'mixed');
    fireEvent.click(selectAll);
    expect(within(dialog).getByRole('checkbox', { name: /Read the CRM/ })).toBeChecked();
    expect(within(dialog).getByRole('checkbox', { name: /Manage secrets/ })).not.toBeChecked();
  });

  test('search narrows the checklist and announces the count', async () => {
    const dialog = await openAuditor();
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Search permissions' }), { target: { value: 'secrets' } });
    expect(within(dialog).getByText('1 of 5 shown')).toBeInTheDocument();
    expect(within(dialog).queryByRole('checkbox', { name: /Run agents/ })).toBeNull();
  });

  test('keeps a permission the host does not list and marks it unknown', async () => {
    install({ 'GET /api/admin/access-profiles': () => ({ ...profileList, items: [administrator, viewer, { ...auditor, permissions: ['lari.audit.read', 'lari.old.thing'] }] }) });
    const dialog = await openAuditor();
    expect(within(dialog).getByText('Unknown to this server')).toBeInTheDocument();
  });

  test('shows who uses the profile', async () => {
    const dialog = await openAuditor();
    expect(await within(dialog).findByText(/2 users/)).toBeInTheDocument();
  });

  test('opens a built-in profile read-only with a Clone action and no Save', async () => {
    renderPanel();
    fireEvent.click(within(await rowOf('Viewer')).getByRole('button', { name: /View Viewer/ }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('checkbox', { name: /Run agents/ })).toBeDisabled();
    expect(within(dialog).getByRole('button', { name: /Clone as custom profile$/ })).toBeInTheDocument();
    expect(within(dialog).queryByRole('button', { name: /Save|Review changes/ })).toBeNull();
  });

  test('creates a profile', async () => {
    install({ 'POST /api/admin/access-profiles': (call) => ({ id: 'apf_new', builtIn: false, version: 1, ...call.body }) });
    renderPanel();
    fireEvent.click(await screen.findAllByRole('button', { name: /New access profile$/ }).then((buttons) => buttons[0]));
    const dialog = await screen.findByRole('dialog');
    const create = within(dialog).getByRole('button', { name: /Create profile$/ });
    expect(create).toBeDisabled();
    fireEvent.change(within(dialog).getByRole('textbox', { name: /Name/ }), { target: { value: 'Support' } });
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Run agents/ }));
    fireEvent.click(create);
    await waitFor(() => expect(api.calls.some((call) => call.method === 'POST')).toBe(true));
    expect(api.calls.find((call) => call.method === 'POST')!.body).toEqual({ name: 'Support', description: '', permissions: ['lari.runs.execute'] });
    await waitFor(() => expect(onNotice).toHaveBeenCalledWith('Access profile “Support” created.'));
  });

  test('reviews the changes before saving and sends the version', async () => {
    install({ 'PUT /api/admin/access-profiles/apf_auditor': (call) => ({ ...auditor, ...call.body, version: 5 }) });
    const dialog = await openAuditor();
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Run agents/ }));
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Read the audit log/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Review changes$/ }));

    expect(within(dialog).getByText('Added (1)')).toBeInTheDocument();
    expect(within(dialog).getByText('Removed (1)')).toBeInTheDocument();
    expect(within(dialog).getByText('Applies to 2 users on their next request.')).toBeInTheDocument();
    expect(api.calls.some((call) => call.method === 'PUT')).toBe(false);

    fireEvent.click(within(dialog).getByRole('button', { name: /Save changes$/ }));
    await waitFor(() => expect(api.calls.some((call) => call.method === 'PUT')).toBe(true));
    expect(api.calls.find((call) => call.method === 'PUT')!.body).toMatchObject({ permissions: ['lari.runs.execute'], version: 4 });
  });

  test('warns when the review would take access from the signed-in person', async () => {
    authMocks.profile = { userId: 'me', roles: ['Viewer'], permissions: ['lari.profiles.manage'], profileIds: ['apf_auditor'], tenantId: 't' };
    const dialog = await openAuditor();
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Read the audit log/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Review changes$/ }));
    expect(within(dialog).getByText('This takes access from you.')).toBeInTheDocument();
  });

  test('marks the name field when the name is taken', async () => {
    install({ 'PUT /api/admin/access-profiles/apf_auditor': () => [409, { message: 'taken', code: 'name_taken' }] });
    const dialog = await openAuditor();
    fireEvent.change(within(dialog).getByRole('textbox', { name: /Name/ }), { target: { value: 'Viewer' } });
    fireEvent.click(within(dialog).getByRole('button', { name: /Review changes$/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Save changes$/ }));
    expect(await within(dialog).findByText('An access profile named “Viewer” already exists.')).toBeInTheDocument();
  });

  test('on a version conflict keeps the selection and offers Reload', async () => {
    const current = { ...auditor, permissions: ['lari.audit.read', 'lari.agents.manage'], version: 5 };
    install({ 'PUT /api/admin/access-profiles/apf_auditor': () => [409, { message: 'changed', code: 'version_conflict', current }] });
    const dialog = await openAuditor();
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Run agents/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Review changes$/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Save changes$/ }));

    expect(await within(dialog).findByText('Someone else changed this profile.')).toBeInTheDocument();
    expect(within(dialog).getByRole('checkbox', { name: /Run agents/ })).toBeChecked();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Reload' }));
    expect(await within(dialog).findByText(/They added Manage agents/)).toBeInTheDocument();
    expect(within(dialog).getByRole('checkbox', { name: /Run agents/ })).toBeChecked();
  });

  test('names the permission in words when the edit would take it from its last holder', async () => {
    install({
      'PUT /api/admin/access-profiles/apf_auditor': () => [409, {
        message: "The permission 'lari.secrets.manage' is grant-restricted and this profile carries its last active holder: assign it to another user first.",
        code: 'last_restricted_holder',
        permission: 'lari.secrets.manage',
      }],
    });
    const dialog = await openAuditor();
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Run agents/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Review changes$/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Save changes$/ }));
    expect(await within(dialog).findByText(/"Manage secrets" can be granted only by a person who holds it.*Assign it to another user first\./)).toBeInTheDocument();
  });

  test.each([
    ['grant_not_allowed', 'You may not grant this.'],
    ['profile_more_powerful', 'This profile is more powerful than you.'],
  ])('shows the %s answer in the dialog', async (code, message) => {
    install({ 'PUT /api/admin/access-profiles/apf_auditor': () => [403, { message, code, permission: 'lari.secrets.manage' }] });
    const dialog = await openAuditor();
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /Run agents/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Review changes$/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /Save changes$/ }));
    expect(await within(dialog).findByText(message)).toBeInTheDocument();
  });
});

describe('clone', () => {
  test('clones through the clone route and tells what was left out', async () => {
    install({
      'POST /api/admin/access-profiles/administrator/clone': (call) => ({ ...administrator, id: 'apf_copy', name: call.body.name, builtIn: false, version: 1, permissions: ['lari.runs.execute'], droppedPermissions: ['lari.secrets.manage'] }),
    });
    renderPanel();
    fireEvent.click(within(await rowOf('Administrator')).getByRole('button', { name: /Clone Administrator/ }));
    const dialog = await screen.findByRole('dialog');
    const input = within(dialog).getByRole('textbox', { name: /Name of the copy/ });
    expect(input).toHaveValue('Copy of Administrator');
    fireEvent.click(within(dialog).getByRole('button', { name: /Clone profile$/ }));
    await waitFor(() => expect(api.calls.find((call) => call.path.endsWith('/clone'))!.body).toEqual({ name: 'Copy of Administrator' }));
    expect(await screen.findByText('Copied with fewer permissions.')).toBeInTheDocument();
    expect(screen.getByText(/You do not hold Manage secrets, so it was left out of the copy/)).toBeInTheDocument();
  });
});

describe('delete', () => {
  test('blocks deleting a profile that is in use and lists who uses it', async () => {
    renderPanel();
    fireEvent.click(within(await rowOf('Auditor')).getByRole('button', { name: /More actions for Auditor/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: /Delete/ }));
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByText(/Remove the profile from these users and agents first/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: /Delete profile$/ })).toBeDisabled();
  });

  test('deletes an unused profile', async () => {
    install({
      'GET /api/admin/access-profiles/apf_auditor/usage': () => ({ users: [], userCount: 0, agents: [], agentCount: 0, registrationDefault: false }),
      'DELETE /api/admin/access-profiles/apf_auditor': () => [204, null],
    });
    renderPanel();
    fireEvent.click(within(await rowOf('Auditor')).getByRole('button', { name: /More actions for Auditor/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: /Delete/ }));
    const dialog = await screen.findByRole('dialog');
    const confirm = await within(dialog).findByRole('button', { name: /Delete profile$/ });
    await waitFor(() => expect(confirm).toBeEnabled());
    fireEvent.click(confirm);
    await waitFor(() => expect(onNotice).toHaveBeenCalledWith('Access profile “Auditor” deleted.'));
  });
});

test('profiles of tests are listed only on request', async () => {
  testsVisibility.set(false);
  install({ 'GET /api/admin/access-profiles': () => ({ ...profileList, items: [...profileList.items, { ...auditor, id: 'apf_qa', name: 'qa_profile' }] }) });
  renderPanel();

  await screen.findByText('Auditor');
  expect(screen.queryByText('qa_profile')).toBeNull();
  fireEvent.click(screen.getByRole('switch', { name: /Show tests/ }));
  expect(await screen.findByText('qa_profile')).toBeInTheDocument();
  testsVisibility.set(false);
});
