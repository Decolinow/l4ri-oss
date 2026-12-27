import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn(), refreshProfile: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, refreshProfile: mocks.refreshProfile }),
}));

import { SettingsTab } from '../../../../dist/features/admin-settings/SettingsTab.js';
import { AdminPageContent } from '../../../../dist/pages/AdminPage/AdminPageContent.js';

const settings = {
  tenantId: 'default',
  selfRegistrationEnabled: false,
  passwordRegistrationEnabled: false,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  defaultProfileIds: ['viewer'],
  defaultAgentId: null,
  updatedAt: '2026-01-01T00:00:00Z',
  googleConfigured: false,
  gitHubConfigured: false,
  presentation: { locale: 'en-US', currency: null, timeZone: 'UTC' },
};

function response(body: unknown) {
  return { ok: true, status: 200, headers: new Headers(), json: async () => body } as Response;
}

const noop = () => undefined;

function renderContent(systemSubTab: 'settings' | 'regional' | 'context' | 'images', onSettingsChange = vi.fn()) {
  render(
    <LariThemeProvider>
      <AdminPageContent
        tab="settings"
        systemSubTab={systemSubTab}
        settings={settings as never}
        users={[]}
        agents={[]}
        tools={[]}
        budgets={[]}
        budgetProgressRefreshKey={0}
        ragCollections={[]}
        modules={[]}
        canManageTenants={false}
        onSettingsChange={onSettingsChange}
        onUsersChange={noop}
        onAgentsChange={noop}
        onToolsChange={noop}
        onBudgetsChange={noop}
        onModulesChange={noop}
        onNotice={noop}
        onError={noop}
        onNavigateSystemSubTab={noop}
      />
    </LariThemeProvider>,
  );
  return onSettingsChange;
}

describe('regional settings in their own tab of System', () => {
  beforeEach(() => {
    mocks.apiFetch.mockReset();
    mocks.refreshProfile.mockReset();
    mocks.refreshProfile.mockResolvedValue(undefined);
  });

  it('keeps the regional settings off the Settings tab', async () => {
    render(
      <LariThemeProvider>
        <SettingsTab
          settings={settings as never}
          agents={[]}
          onSettingsChange={vi.fn()}
          onNotice={vi.fn()}
          onError={vi.fn()}
        />
      </LariThemeProvider>,
    );

    expect(await screen.findByText('Registration and identity')).toBeInTheDocument();
    expect(screen.queryByText('Display formats')).toBeNull();
    expect(mocks.apiFetch).not.toHaveBeenCalledWith(expect.stringContaining('presentation-settings'), expect.anything());
  });

  it('offers Settings, Regional, Context, Images, Plans and Status as tabs, without Tenants', async () => {
    renderContent('settings');

    const labels = (await screen.findAllByRole('tab')).map((tab) => tab.textContent?.trim());
    expect(labels).toEqual(['Settings', 'Regional', 'Context', 'Images', 'Plans', 'Status']);
  });

  it('shows the regional card on the Regional tab and keeps the settings copy in step after saving', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT'
        ? response({ locale: 'en-GB', currency: null, timeZone: 'UTC' })
        : response({ locale: 'en-US', currency: null, timeZone: 'UTC' })
    ));
    const onSettingsChange = renderContent('regional');

    expect(await screen.findByText('Display formats')).toBeInTheDocument();
    expect(screen.queryByText('Registration and identity')).toBeNull();
    await waitFor(() => expect(screen.getByLabelText('Locale').closest('.ant-select')).toHaveTextContent('English (United States)'));

    fireEvent.mouseDown(screen.getByLabelText('Locale'));
    fireEvent.click(await screen.findByText('English (United Kingdom)', { selector: '.ant-select-item-option-content' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(onSettingsChange).toHaveBeenCalledWith({
      ...settings,
      presentation: { locale: 'en-GB', currency: null, timeZone: 'UTC' },
    }));
    expect(mocks.refreshProfile).toHaveBeenCalledTimes(1);
  });

  it('gives each tab its own glyph: the gear is Settings only and Status is the dashboard glyph', () => {
    renderContent('settings');

    const iconOf = (name: string) => screen.getAllByRole('tab')
      .find((tab) => tab.textContent?.trim().endsWith(name))
      ?.querySelector('.anticon')?.getAttribute('aria-label');
    const icons = ['Settings', 'Regional', 'Context', 'Images', 'Plans', 'Status'].map(iconOf);
    expect(icons[0]).toBe('setting');
    expect(icons[5]).toBe('dashboard');
    expect(new Set(icons).size).toBe(6);
  });

  it('shows the save bar only after a change, and discards it', () => {
    const Host = () => {
      const [value, setValue] = React.useState<any>(settings);
      return (
        <LariThemeProvider>
          <SettingsTab settings={value} agents={[]} onSettingsChange={setValue} onNotice={vi.fn()} onError={vi.fn()} />
        </LariThemeProvider>
      );
    };
    render(<Host />);
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();

    fireEvent.click(screen.getByText('Allow new registrations'));
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();

    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });

  it('keeps Google and GitHub off and locked without a server credential, and names the changed tab in the save bar', () => {
    const Host = () => {
      const [value, setValue] = React.useState<any>({ ...settings, googleAuthenticationEnabled: true });
      return (
        <LariThemeProvider>
          <SettingsTab settings={value} agents={[]} onSettingsChange={setValue} onNotice={vi.fn()} onError={vi.fn()} />
        </LariThemeProvider>
      );
    };
    render(<Host />);
    for (const name of ['Google', 'GitHub']) {
      expect(screen.getByRole('switch', { name })).toBeDisabled();
      expect(screen.getByRole('switch', { name })).not.toBeChecked();
    }
    expect(screen.getAllByText('Missing setup on the server')).toHaveLength(2);

    fireEvent.click(screen.getByText('Allow new registrations'));
    expect(screen.getByRole('region', { name: 'Unsaved changes' })).toHaveTextContent('Changed: Settings');
  });

  it('does not count a regional change as an edit of the registration form', () => {
    const tab = (value: unknown) => (
      <LariThemeProvider>
        <SettingsTab settings={value as never} agents={[]} onSettingsChange={vi.fn()} onNotice={vi.fn()} onError={vi.fn()} />
      </LariThemeProvider>
    );
    const { rerender } = render(tab(settings));
    rerender(tab({ ...settings, presentation: { locale: 'pt-BR', currency: 'BRL', timeZone: 'UTC' } }));
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });

  it('does not repeat the page title on the Regional tab and explains every field', async () => {
    mocks.apiFetch.mockResolvedValue(response({ locale: 'en-US', currency: null, timeZone: 'UTC' }));
    renderContent('regional');

    expect(await screen.findByText('Display formats')).toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Regional settings' })).toBeNull();
    expect(screen.getByText(/Dates follow this language everywhere/)).toBeInTheDocument();
    expect(screen.getByText(/Used for amounts that do not name their own currency/)).toBeInTheDocument();
    expect(screen.getByText(/Used to show dates and times/)).toBeInTheDocument();
  });
});

describe('default access profiles', () => {
  const profiles = {
    items: [
      { id: 'administrator', name: 'Administrator', builtIn: true, permissions: [], version: 0, userCount: 1 },
      { id: 'viewer', name: 'Viewer', builtIn: true, permissions: [], version: 0, userCount: 1 },
      { id: 'apf_support', name: 'Support', builtIn: false, permissions: [], version: 1, userCount: 0 },
    ],
    limits: { maxProfiles: 100, maxPerUser: 10 },
  };

  beforeEach(() => {
    mocks.apiFetch.mockReset();
  });

  it('offers profiles by name without Administrator and saves only the members the API accepts', async () => {
    mocks.apiFetch.mockImplementation(async (path: string, init?: RequestInit) => {
      if (init?.method === 'PUT') return response({ ...settings, defaultProfileIds: ['viewer', 'apf_support'] });
      if (path === '/api/admin/access-profiles') return response(profiles);
      return response({});
    });
    const onSettingsChange = vi.fn();
    const Host = () => {
      const [value, setValue] = React.useState<any>(settings);
      return (
        <LariThemeProvider>
          <SettingsTab settings={value} agents={[]} onSettingsChange={(next) => { onSettingsChange(next); setValue(next); }} onNotice={vi.fn()} onError={vi.fn()} />
        </LariThemeProvider>
      );
    };
    render(<Host />);

    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Default access profiles' }));
    expect(screen.queryByRole('option', { name: /Administrator/ })).toBeNull();
    fireEvent.click(await screen.findByRole('option', { name: 'Support' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(mocks.apiFetch.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(true));
    const put = mocks.apiFetch.mock.calls.find(([, init]) => init?.method === 'PUT')!;
    const body = JSON.parse(String(put[1].body));
    expect(Object.keys(body).sort()).toEqual([
      'defaultAgentId', 'defaultProfileIds', 'gitHubAuthenticationEnabled', 'googleAuthenticationEnabled', 'passwordRegistrationEnabled', 'selfRegistrationEnabled',
    ]);
    expect(body.defaultProfileIds).toEqual(['viewer', 'apf_support']);
  });
});
