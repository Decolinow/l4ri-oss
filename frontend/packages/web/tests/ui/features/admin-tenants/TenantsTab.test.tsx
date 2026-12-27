import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { TenantsTab, formatUserCount, validateTenantForm } from '../../../../dist/features/admin-tenants/TenantsTab.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { readTenantsAccessTenant, readTenantsView, tenantsViewPath } from '../../../../dist/pages/AdminPage/adminNavigation.js';
import { clickRowAction, menuItemName } from '../../rowActionHelper';

function jsonResponse(body: unknown, ok = true, status = 200) {
  return { ok, status, json: async () => body, text: async () => JSON.stringify(body) } as Response;
}

const now = new Date().toISOString();
const baseTenant = { status: 'Active' as const, isFirst: false, createdAt: now, updatedAt: now };
const defaultTenant = { ...baseTenant, id: 'default', displayName: 'Default organization', isFirst: true, userCount: 3 };
const acme = { ...baseTenant, id: 'acme', displayName: 'Acme Corp', userCount: 12 };
const globex = { ...baseTenant, id: 'globex', displayName: 'Globex', status: 'Suspended' as const, userCount: 1 };

const accessUsers = [
  { userId: 'u1', email: 'ada@example.test', userName: 'ada', displayName: 'Ada', profileIds: ['viewer'], profiles: [{ id: 'viewer', name: 'Viewer', builtIn: true }], permissions: [], isActive: true, hasAccess: true },
];

interface Calls { method: string; url: string; body?: any }

function authStatus(tenantMode: string) {
  return {
    requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true,
    googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false, tenantMode,
  };
}

function mockFetch(options: {
  calls?: Calls[];
  tenants?: unknown[];
  tenantMode?: string;
  create?: (body: any) => Response;
} = {}) {
  const calls = options.calls ?? [];
  let tenants = options.tenants ?? [defaultTenant, acme];
  const tenantMode = options.tenantMode ?? 'MultiTenant';
  return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const method = init?.method || 'GET';
    const body = init?.body ? JSON.parse(String(init.body)) : undefined;
    if (url.includes('/api/auth/status')) return jsonResponse(authStatus(tenantMode));
    calls.push({ method, url, body });
    if (method === 'GET' && url.endsWith('/api/admin/tenants')) {
      return jsonResponse({ tenantMode, firstTenantId: 'default', tenants });
    }
    if (method === 'POST' && url.endsWith('/api/admin/tenants')) {
      if (options.create) return options.create(body);
      tenants = [...tenants, { ...baseTenant, id: body.tenantId, displayName: body.displayName, userCount: 1 }];
      return jsonResponse({ id: body.tenantId, displayName: body.displayName, signInAvailable: true });
    }
    if (method === 'GET' && /\/api\/admin\/tenants\/[^/]+\/access$/.test(url)) {
      return jsonResponse({ tenantId: 'x', tenantDisplayName: 'X', users: accessUsers });
    }
    if (method === 'PUT' && url.endsWith('/api/admin/tenants/mode')) return jsonResponse({});
    if (method === 'DELETE') return jsonResponse({});
    return jsonResponse({});
  });
}

function renderTab(props: Partial<React.ComponentProps<typeof TenantsTab>> = {}) {
  const onNotice = vi.fn();
  const onError = vi.fn();
  const view = render(
    <LariThemeProvider>
      <AuthProvider>
        <TenantsTab onNotice={onNotice} onError={onError} {...props} />
      </AuthProvider>
    </LariThemeProvider>
  );
  return { ...view, onNotice, onError };
}

// The test setup gives every antd id the same value, so a dialog's aria-labelledby does not resolve to its own title:
// the dialog is found by the text of its title instead of by its accessible name.
const addDialogs = () => screen.queryAllByRole('dialog').filter((dialog) => dialog.querySelector('.ant-modal-title')?.textContent === 'Add organization');

async function openAddModal() {
  fireEvent.click(await screen.findByRole('button', { name: /Add organization/ }));
  return waitFor(() => {
    const [dialog] = addDialogs();
    if (!dialog) throw new Error('The Add organization dialog is not open.');
    return dialog;
  });
}

function fillAddForm(dialog: HTMLElement, tenantId: string, displayName: string) {
  fireEvent.change(within(dialog).getByLabelText(/Organization ID/), { target: { value: tenantId } });
  fireEvent.change(within(dialog).getByLabelText(/Display name/), { target: { value: displayName } });
}

describe('TenantsTab', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
    window.history.replaceState(null, '', '/');
  });

  describe('tabs', () => {
    it('shows the tenants and the access views as tabs, the first with the tenant count', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab();

      const tablist = await screen.findByRole('tablist', { name: 'Organization views' });
      expect(within(tablist).getAllByRole('tab').map((tab) => tab.textContent)).toEqual(['Organizations (2)', 'Access']);
      expect(screen.getByRole('tabpanel', { name: /^Organizations/ })).toBeVisible();
      // The access list and the tenant resolution belong to the other tab: they are not on the page until that tab is opened.
      expect(screen.queryByText('Grant access to an organization')).toBeNull();
      expect(screen.queryByText('Organization resolution')).toBeNull();
      expect(screen.queryByRole('combobox', { name: 'Organization resolution mode' })).toBeNull();
      // The creation form is no longer on the page: it lives in the modal.
      expect(screen.queryByText('Create organization')).toBeNull();
      expect(screen.queryByLabelText(/Organization ID/)).toBeNull();
    });

    it('opens the view named by the address and reports changes of the view', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      const onViewChange = vi.fn();
      renderTab({ view: 'access', onViewChange });

      expect(await screen.findByRole('tabpanel', { name: 'Access' })).toBeVisible();
      fireEvent.click(screen.getByRole('tab', { name: /^Organizations/ }));
      expect(onViewChange).toHaveBeenCalledWith('tenants', undefined);
    });

    it('keeps the search of the tenant list while the access view is open', async () => {
      // The search box appears from ten rows on.
      const filler = Array.from({ length: 8 }, (_, i) => ({ ...baseTenant, id: `filler-${i}`, displayName: `Filler ${i}`, userCount: 1 }));
      global.fetch = mockFetch({ tenants: [defaultTenant, acme, ...filler] }) as unknown as typeof fetch;
      renderTab();

      fireEvent.change(await screen.findByLabelText('Search organizations…'), { target: { value: 'acme' } });
      fireEvent.click(screen.getByRole('tab', { name: 'Access' }));
      fireEvent.click(await screen.findByRole('tab', { name: /^Organizations/ }));

      expect(screen.getByLabelText('Search organizations…')).toHaveValue('acme');
      expect(screen.queryByText('Default organization')).toBeNull();
    });

    it('reads and writes the addresses of the views, accepting permissions as an alias of access', () => {
      window.history.replaceState(null, '', '/admin/tenants?view=permissions&tenant=acme');
      expect(readTenantsView()).toBe('access');
      expect(readTenantsAccessTenant()).toBe('acme');
      window.history.replaceState(null, '', '/admin/tenants?view=nonsense');
      expect(readTenantsView()).toBe('tenants');
      expect(readTenantsAccessTenant()).toBe('');
      expect(tenantsViewPath('tenants')).toBe('/admin/tenants');
      expect(tenantsViewPath('access')).toBe('/admin/tenants?view=access');
      expect(tenantsViewPath('access', 'acme corp')).toBe('/admin/tenants?view=access&tenant=acme%20corp');
    });
  });

  describe('tenant resolution', () => {
    it('lives in the Access tab, under its own heading that does not repeat the tab name', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab({ view: 'access' });

      const panel = await screen.findByRole('tabpanel', { name: 'Access' });
      expect(within(panel).getByRole('heading', { name: 'Organization resolution' })).toBeInTheDocument();
      expect(within(panel).getByRole('combobox', { name: 'Organization resolution mode' })).toBeInTheDocument();
      expect(within(panel).queryByRole('heading', { name: 'Access' })).toBeNull();
    });
  });

  describe('tenant rows', () => {
    it('shows the name once when the id says the same word, and the id as a copy chip when it differs', async () => {
      const sameName = { ...baseTenant, id: 'default', displayName: 'default', isFirst: true, userCount: 3 };
      global.fetch = mockFetch({ tenants: [sameName, acme] }) as unknown as typeof fetch;
      renderTab();

      // The first organization that was never named reads as "Main organization", not as its id.
      const defaultRow = (await screen.findByText('Main organization')).closest('li') as HTMLElement;
      expect(within(defaultRow).queryByText('default')).toBeNull();
      expect(within(defaultRow).queryByRole('button', { name: 'Copy organization id' })).toBeNull();
      const acmeRow = screen.getByText('Acme Corp').closest('li') as HTMLElement;
      expect(within(acmeRow).getByText('acme')).toBeInTheDocument();
      expect(within(acmeRow).getByRole('button', { name: 'Copy organization id' })).toBeInTheDocument();
    });

    it('shows the status of the first tenant as a read-only value, not as a disabled select', async () => {
      global.fetch = mockFetch({ tenants: [defaultTenant, acme] }) as unknown as typeof fetch;
      renderTab();

      const firstRow = (await screen.findByText('Default organization')).closest('li') as HTMLElement;
      expect(within(firstRow).queryByRole('combobox')).toBeNull();
      expect(within(firstRow).getByText('Active').closest('.ant-tag')).toHaveClass('ant-tag-success');
      const acmeRow = screen.getByText('Acme Corp').closest('li') as HTMLElement;
      expect(within(acmeRow).getByRole('combobox', { name: 'Status for Acme Corp' })).toBeInTheDocument();
    });
  });

  describe('users per tenant', () => {
    it('shows the number of users of each tenant in a Users column', async () => {
      global.fetch = mockFetch({ tenants: [defaultTenant, acme, globex] }) as unknown as typeof fetch;
      renderTab();

      expect(await screen.findByRole('button', { name: 'Manage access for Acme Corp: 12 users' })).toHaveTextContent('12');
      expect(screen.getByRole('button', { name: 'Manage access for Globex: 1 user' })).toHaveTextContent('1');
      expect(screen.getAllByText('Users').length).toBeGreaterThan(0);
    });

    it('sorts the tenants by user count', async () => {
      global.fetch = mockFetch({ tenants: [defaultTenant, acme, globex] }) as unknown as typeof fetch;
      renderTab();

      await screen.findByRole('button', { name: 'Manage access for Acme Corp: 12 users' });
      const counts = () => screen.getAllByRole('button', { name: /^Manage access for/ }).map((button) => button.textContent);
      fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Sort by' }));
      fireEvent.click(await screen.findByTitle('Users'));
      expect(counts()).toEqual(['1', '3', '12']);
      fireEvent.click(screen.getByRole('button', { name: /Sort direction/ }));
      expect(counts()).toEqual(['12', '3', '1']);
    });

    it('shows a dash when the host does not report a count and still lists suspended tenants', async () => {
      const { userCount: _unused, ...withoutCount } = acme;
      global.fetch = mockFetch({ tenants: [defaultTenant, withoutCount, globex] }) as unknown as typeof fetch;
      renderTab();

      expect(await screen.findByText('Globex')).toBeInTheDocument();
      expect(screen.getByRole('combobox', { name: 'Status for Globex' })).toBeInTheDocument();
      expect(screen.queryByRole('button', { name: /Manage access for Acme Corp/ })).toBeNull();
      expect(formatUserCount(undefined)).toBe('—');
      expect(formatUserCount(0)).toBe('0 users');
      expect(formatUserCount(1)).toBe('1 user');
    });

    it('jumps to the access view filtered on that tenant and shows its user count in the header', async () => {
      const calls: Calls[] = [];
      global.fetch = mockFetch({ calls }) as unknown as typeof fetch;
      const onViewChange = vi.fn();
      renderTab({ onViewChange });

      fireEvent.click(await screen.findByRole('button', { name: 'Manage access for Acme Corp: 12 users' }));

      expect(onViewChange).toHaveBeenCalledWith('access', 'acme');
      expect(await screen.findByRole('heading', { name: 'Acme Corp · 12 users' })).toBeVisible();
      expect(screen.getByRole('tab', { name: 'Access' })).toHaveAttribute('aria-selected', 'true');
      await waitFor(() => expect(calls.some((call) => call.method === 'GET' && call.url.endsWith('/api/admin/tenants/acme/access'))).toBe(true));
      expect(await screen.findByRole('combobox', { name: 'User to grant access' })).toBeInTheDocument();
    });

    it('selects the tenant named by the address (?view=access&tenant=acme)', async () => {
      const calls: Calls[] = [];
      global.fetch = mockFetch({ calls }) as unknown as typeof fetch;
      renderTab({ view: 'access', accessTenantId: 'acme' });

      expect(await screen.findByRole('heading', { name: 'Acme Corp · 12 users' })).toBeVisible();
      await waitFor(() => expect(calls.some((call) => call.url.endsWith('/api/admin/tenants/acme/access'))).toBe(true));
    });

    it('opens the tenant list at its natural width, left aligned, so it cannot cover the navigation', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab({ view: 'access' });

      fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Organization to grant access' }));
      await screen.findByText('Acme Corp · 12 users', { selector: '.ant-select-item-option-content' });
      expect(document.querySelector('.tenant-select-popup')).not.toBeNull();
    });

    it('offers the user count in the tenant selector of the access view', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab({ view: 'access' });

      fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Organization to grant access' }));
      expect(await screen.findByText('Acme Corp · 12 users', { selector: '.ant-select-item-option-content' })).toBeInTheDocument();
      expect(screen.getByText('Default organization · 3 users', { selector: '.ant-select-item-option-content' })).toBeInTheDocument();
    });
  });

  describe('add tenant modal', () => {
    it('opens a modal with the form from the primary button, with required markers and no validation noise at first', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab();

      const dialog = await openAddModal();

      expect(within(dialog).getByLabelText(/Organization ID/)).toHaveAttribute('aria-required', 'true');
      expect(within(dialog).getByLabelText(/Display name/)).toHaveAttribute('aria-required', 'true');
      expect(within(dialog).queryByText('Enter an organization ID.')).toBeNull();
      expect(within(dialog).getByRole('button', { name: /Add organization/ })).toBeDisabled();
      expect(within(dialog).getByText('Required: Organization ID, Display name')).toBeInTheDocument();
    });

    it('shows validation messages inline and keeps submit disabled until the form is valid', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab();
      const dialog = await openAddModal();
      const id = within(dialog).getByLabelText(/Organization ID/);

      fireEvent.change(id, { target: { value: 'bad id!' } });
      fireEvent.blur(id);
      expect(await within(dialog).findByText(/Use letters, digits, hyphens and underscores/)).toBeInTheDocument();
      expect(id).toHaveAttribute('aria-invalid', 'true');

      fireEvent.change(id, { target: { value: 'ACME' } });
      expect(await within(dialog).findByText('An organization with this ID already exists.')).toBeInTheDocument();

      fillAddForm(dialog, 'initech', 'Initech');
      await waitFor(() => expect(within(dialog).getByRole('button', { name: /Add organization/ })).toBeEnabled());
      expect(within(dialog).queryByText(/Use letters/)).toBeNull();
    });

    it('creates the tenant, closes the modal, refreshes the list, notifies and returns the focus to the button', async () => {
      const calls: Calls[] = [];
      global.fetch = mockFetch({ calls }) as unknown as typeof fetch;
      const { onNotice, onError } = renderTab();
      const addButton = await screen.findByRole('button', { name: /Add organization/ });
      const dialog = await openAddModal();

      fillAddForm(dialog, '  initech  ', ' Initech ');
      await act(async () => { fireEvent.click(within(dialog).getByRole('button', { name: /Add organization/ })); });

      await waitFor(() => expect(addDialogs()).toHaveLength(0));
      expect(calls.filter((call) => call.method === 'POST')).toEqual([
        { method: 'POST', url: expect.stringContaining('/api/admin/tenants'), body: { tenantId: 'initech', displayName: 'Initech' } },
      ]);
      expect(calls.filter((call) => call.method === 'GET' && call.url.endsWith('/api/admin/tenants')).length).toBeGreaterThanOrEqual(2);
      expect(await screen.findByText('Initech')).toBeInTheDocument();
      expect(onNotice).toHaveBeenCalledWith('Organization created and administrator access provisioned.');
      expect(onError).not.toHaveBeenCalledWith(expect.any(String));
      await waitFor(() => expect(addButton).toHaveFocus());
    });

    it('shows a server error inside the modal and keeps what was typed', async () => {
      global.fetch = mockFetch({ create: () => jsonResponse({ message: 'The first organization is already configured.' }, false, 409) }) as unknown as typeof fetch;
      const { onNotice } = renderTab();
      const dialog = await openAddModal();

      fillAddForm(dialog, 'initech', 'Initech');
      await act(async () => { fireEvent.click(within(dialog).getByRole('button', { name: /Add organization/ })); });

      expect(await within(dialog).findByText(/already configured/)).toBeInTheDocument();
      expect(addDialogs()).toHaveLength(1);
      expect(within(dialog).getByLabelText(/Organization ID/)).toHaveValue('initech');
      expect(within(dialog).getByRole('button', { name: /Add organization/ })).toBeEnabled();
      expect(onNotice).not.toHaveBeenCalled();
    });

    it('asks before Escape throws away what was typed, and closes at once when nothing was typed', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab();
      let dialog = await openAddModal();

      fireEvent.keyDown(dialog, { key: 'Escape', code: 'Escape' });
      await waitFor(() => expect(addDialogs()).toHaveLength(0));

      dialog = await openAddModal();
      fillAddForm(dialog, 'initech', 'Initech');
      fireEvent.keyDown(dialog, { key: 'Escape', code: 'Escape' });
      expect((await screen.findAllByText('Discard changes?')).length).toBeGreaterThan(0);
      expect(addDialogs()).toHaveLength(1);

      fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
      await waitFor(() => expect(screen.queryByText('Discard changes?')).toBeNull());
      expect(within(addDialogs()[0]).getByLabelText(/Organization ID/)).toHaveValue('initech');
    });

    it('explains in the modal that other tenants cannot sign in while the host is single-tenant', async () => {
      global.fetch = mockFetch({ tenantMode: 'SingleTenant', tenants: [defaultTenant] }) as unknown as typeof fetch;
      renderTab();

      const dialog = await openAddModal();

      expect(within(dialog).getByText(/Single-organization mode/)).toBeInTheDocument();
      expect(within(dialog).getByText(/only the first organization accepts sign-in/i)).toBeInTheDocument();
    });

    it('keeps the single-tenant notice on the page after a tenant was created while the host is single-tenant', async () => {
      global.fetch = mockFetch({
        tenantMode: 'SingleTenant',
        tenants: [defaultTenant],
        create: () => jsonResponse({ id: 'initech', displayName: 'Initech', signInAvailable: false, note: 'single organization' }),
      }) as unknown as typeof fetch;
      const { onNotice } = renderTab();
      const dialog = await openAddModal();

      fillAddForm(dialog, 'initech', 'Initech');
      await act(async () => { fireEvent.click(within(dialog).getByRole('button', { name: /Add organization/ })); });

      await waitFor(() => expect(addDialogs()).toHaveLength(0));
      expect(await screen.findByText(/Initech was created, but nobody can sign in to it yet/)).toBeInTheDocument();
      // The resolution control is on the Access view: the notice points there and offers to open it.
      expect(screen.getByText(/Switch it to multi organization on the Access view/)).toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'Open Access' })).toBeInTheDocument();
      expect(onNotice).toHaveBeenCalledWith(expect.stringMatching(/Nobody can sign in to it until the organization resolution is switched to multi organization/));
    });

    it('validates the form without the server', () => {
      expect(validateTenantForm({ tenantId: '', displayName: '' }, [])).toEqual({ tenantId: 'Enter an organization ID.', displayName: 'Enter a display name.' });
      expect(validateTenantForm({ tenantId: 'acme-2', displayName: 'Acme' }, ['acme'])).toEqual({});
      expect(validateTenantForm({ tenantId: 'Acme', displayName: 'Acme' }, ['acme']).tenantId).toMatch(/already exists/);
      expect(validateTenantForm({ tenantId: '-x', displayName: 'X' }, []).tenantId).toMatch(/Use letters/);
      expect(validateTenantForm({ tenantId: 'a'.repeat(64), displayName: 'X' }, []).tenantId).toMatch(/Use letters/);
    });
  });

  describe('empty and loading states', () => {
    it('shows an empty state with a next step when there are no tenants', async () => {
      global.fetch = mockFetch({ tenants: [] }) as unknown as typeof fetch;
      renderTab();

      expect(await screen.findByText('No organizations yet')).toBeInTheDocument();
      fireEvent.click(screen.getAllByRole('button', { name: /Add organization/ })[1]);
      await waitFor(() => expect(addDialogs()).toHaveLength(1));
    });

    it('shows a loader while the catalog is loading', async () => {
      global.fetch = vi.fn(async (input: RequestInfo | URL) => {
        const url = typeof input === 'string' ? input : input.toString();
        if (url.includes('/api/auth/status')) return jsonResponse(authStatus('MultiTenant'));
        return new Promise<Response>(() => undefined);
      }) as unknown as typeof fetch;
      renderTab();

      expect(await screen.findByRole('status', { name: 'Loading organizations' })).toBeInTheDocument();
    });
  });

  describe('kept behaviour', () => {
    it('deletes a tenant only after the confirmation is accepted (regression: it used to call window.confirm)', async () => {
      const calls: Calls[] = [];
      global.fetch = mockFetch({ calls }) as unknown as typeof fetch;
      const { onNotice } = renderTab();
      const confirmSpy = vi.spyOn(window, 'confirm');

      await clickRowAction('Delete', 'Acme Corp');
      const confirmDeleteButton = await screen.findByRole('button', { name: 'Delete' });
      await act(async () => { fireEvent.click(confirmDeleteButton); });

      await waitFor(() => expect(calls.some((call) => call.method === 'DELETE')).toBe(true));
      expect(onNotice).toHaveBeenCalledWith('Organization deleted.');
      expect(confirmSpy).not.toHaveBeenCalled();
    });

    it('asks before changing the tenant resolution mode and leaves it alone when declined', async () => {
      const calls: Calls[] = [];
      global.fetch = mockFetch({ calls }) as unknown as typeof fetch;
      renderTab({ view: 'access' });

      fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Organization resolution mode' }));
      fireEvent.click(await screen.findByText('Single organization', { selector: '.ant-select-item-option-content' }));
      expect((await screen.findAllByText('Change organization resolution to single organization?')).length).toBeGreaterThan(0);
      fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

      await waitFor(() => expect(screen.queryByText('Change organization resolution to single organization?')).toBeNull());
      expect(calls.filter((call) => call.method === 'PUT')).toHaveLength(0);
    });

    it('applies the tenant resolution mode only after the change is confirmed', async () => {
      const calls: Calls[] = [];
      global.fetch = mockFetch({ calls }) as unknown as typeof fetch;
      renderTab({ view: 'access' });

      fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Organization resolution mode' }));
      fireEvent.click(await screen.findByText('Single organization', { selector: '.ant-select-item-option-content' }));
      await screen.findAllByText('Change organization resolution to single organization?');
      expect(calls.filter((call) => call.method === 'PUT')).toHaveLength(0);
      await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Change mode' })); });

      await waitFor(() => expect(calls.filter((call) => call.method === 'PUT')).toEqual([
        { method: 'PUT', url: expect.stringContaining('/api/admin/tenants/mode'), body: { tenantMode: 'SingleTenant' } },
      ]));
    });

    it('keeps the tenants list inside its card without a scroller', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      const { container } = renderTab();

      await screen.findByRole('button', { name: 'More actions for Acme Corp' });
      expect(container.querySelector('.ant-table-content, .ant-table-body')).toBeNull();
      expect(container.querySelector('.lari-dt-rows')).not.toBeNull();
    });

    it('disables deleting the first tenant and explains why', async () => {
      global.fetch = mockFetch() as unknown as typeof fetch;
      renderTab();

      fireEvent.click(await screen.findByRole('button', { name: 'More actions for Default organization' }));
      const firstDelete = await screen.findByRole('menuitem', { name: menuItemName('Delete') });
      expect(firstDelete).toHaveAttribute('aria-disabled', 'true');
      fireEvent.keyDown(document.body, { key: 'Escape' });
      fireEvent.click(await screen.findByRole('button', { name: 'More actions for Acme Corp' }));
      const secondDelete = (await screen.findAllByRole('menuitem', { name: menuItemName('Delete') })).find((item) => !item.closest('.ant-dropdown-hidden'));
      expect(secondDelete).not.toHaveAttribute('aria-disabled', 'true');
    });
  });
});

describe('TenantsTab access dialog with profiles', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
    window.history.replaceState(null, '', '/');
  });

  it('saves the profile ids and only the two host-level permissions, never roles', async () => {
    const calls: Array<{ method: string; url: string; body?: any }> = [];
    global.fetch = mockFetch({ calls }) as unknown as typeof fetch;
    renderTab({ view: 'access', accessTenantId: 'acme' });

    fireEvent.click(await screen.findByRole('checkbox', { name: 'Manage organizations' }));
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Organization access profiles' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Developer (built-in)' }));
    fireEvent.click(screen.getByRole('button', { name: /Save access$/ }));

    await waitFor(() => expect(calls.some((call) => call.method === 'PUT' && call.url.includes('/access/'))).toBe(true));
    const put = calls.find((call) => call.method === 'PUT' && call.url.includes('/access/'))!;
    expect(put.body).toEqual({ isActive: true, profileIds: ['viewer', 'developer'], permissions: ['lari.tenants.manage'] });
  });

  it('puts the host-level permissions under one field', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab({ view: 'access', accessTenantId: 'acme' });

    expect(await screen.findByText('Server-level permissions')).toBeInTheDocument();
    expect(screen.getByRole('checkbox', { name: 'View platform status' })).not.toBeChecked();
  });
});
