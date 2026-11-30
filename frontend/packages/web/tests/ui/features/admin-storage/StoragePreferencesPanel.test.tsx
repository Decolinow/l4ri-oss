import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import StoragePreferencesPanel, { LAYOUT_COLUMN_MIN_WIDTH } from '../../../../dist/features/admin-storage/StoragePreferencesPanel.js';
import type { ModuleStatus } from '../../../../dist/types/index.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { clickRowAction } from '../../rowActionHelper';

function jsonResponse(body: unknown, ok = true, status = 200) {
  return {
    ok,
    status,
    json: async () => body,
  } as Response;
}

const storageModule: ModuleStatus = {
  name: 'storage-other',
  displayName: 'Other Storage',
  category: 'Storage',
  description: null,
  requiredCategory: null,
  isCore: false,
  isEnabled: true,
  updatedAt: new Date().toISOString(),
} as ModuleStatus;

const preference = {
  tenantId: 'default',
  usage: 'custom-usage',
  providerName: 'storage-other',
  updatedAt: new Date().toISOString(),
  updatedBy: 'admin',
};

const registeredUsages = [
  {
    usage: 'channel-media',
    description: 'Media a Channels adapter reads or writes.',
    source: 'known',
    provider: 'storage-local',
    hasPreference: false,
    deprecatedAlias: true,
  },
  {
    usage: 'social-media',
    description: 'Media a Social adapter reads to publish.',
    source: 'known',
    provider: 'storage-other',
    hasPreference: true,
    deprecatedAlias: false,
  },
];

describe('StoragePreferencesPanel', () => {
  const originalFetch = global.fetch;
  let usagesResponse: unknown[] | 'unavailable' = 'unavailable';
  let layoutResponse: unknown[] | 'unavailable' = 'unavailable';

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
    usagesResponse = 'unavailable';
    layoutResponse = 'unavailable';
  });

  function mockFetch(
    preferences: unknown[],
    record: (method: string, url: string, body?: unknown) => void
  ) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';

      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false,
          registrationEnabled: false,
          passwordRegistrationEnabled: true,
          googleAuthenticationEnabled: false,
          gitHubAuthenticationEnabled: false,
          googleConfigured: false,
          gitHubConfigured: false,
        });
      }

      if (method === 'GET' && url.endsWith('/api/admin/storage/preferences/layout')) {
        if (layoutResponse === 'unavailable') return jsonResponse({ message: 'Not found.' }, false, 404);
        return jsonResponse(layoutResponse);
      }

      if (method === 'GET' && url.endsWith('/api/admin/storage/preferences/usages')) {
        if (usagesResponse === 'unavailable') return jsonResponse({ message: 'Not found.' }, false, 404);
        return jsonResponse(usagesResponse);
      }

      if (method === 'GET' && url.endsWith('/api/admin/storage/preferences')) {
        return jsonResponse(preferences);
      }

      if (method === 'PUT' && url.includes('/api/admin/storage/preferences/')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...preference, ...body });
      }

      if (method === 'DELETE' && url.includes('/api/admin/storage/preferences/')) {
        record(method, url);
        return jsonResponse({});
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('shows the empty state when there are no preferences', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/No storage preferences set/)).toBeInTheDocument();
  });

  it('shows the operator-managed hint', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/configured by the operator in the host/)).toBeInTheDocument();
    expect(screen.getByText(/Here you choose which enabled provider serves each usage/)).toBeInTheDocument();
  });

  it('lists existing preferences', async () => {
    global.fetch = mockFetch([preference], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('custom-usage')).toBeInTheDocument();
    expect(screen.getByText('storage-other')).toBeInTheDocument();
  });

  it('saves a new preference', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch([], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No storage preferences set/)).toBeInTheDocument());

    fireEvent.change(screen.getByLabelText('Usage'), { target: { value: 'custom-usage' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'New storage provider' }));
    fireEvent.click(await screen.findByText('Other Storage'));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save preference/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].url).toContain('/api/admin/storage/preferences/custom-usage');
    expect(calls[0].body).toMatchObject({ providerName: 'storage-other' });
    expect(onNotice).toHaveBeenCalledWith("Storage preference for 'custom-usage' saved.");
  });

  it('offers the usages the host registers and explains the chosen one', async () => {
    usagesResponse = registeredUsages;
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No storage preferences set/)).toBeInTheDocument());
    expect(await screen.findByText(/Choose a usage the host registers, or type another name/)).toBeInTheDocument();

    fireEvent.mouseDown(screen.getByLabelText('Usage'));
    const options = (await screen.findAllByRole('option')).map((option) => option.textContent);
    expect(options).toEqual(['channel-media', 'social-media (preference set)']);
    fireEvent.click(await screen.findByRole('option', { name: 'channel-media' }));

    expect(await screen.findByText(/Media a Channels adapter reads or writes\. The host resolves it to storage-local/)).toBeInTheDocument();
  });

  it('saves a usage picked from the list', async () => {
    usagesResponse = registeredUsages;
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch([], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No storage preferences set/)).toBeInTheDocument());
    await screen.findByText(/Choose a usage the host registers/);
    fireEvent.mouseDown(screen.getByLabelText('Usage'));
    fireEvent.click(await screen.findByRole('option', { name: 'channel-media' }));
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'New storage provider' }));
    fireEvent.click(await screen.findByText('Other Storage'));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save preference/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].url).toContain('/api/admin/storage/preferences/channel-media');
    expect(calls[0].body).toMatchObject({ providerName: 'storage-other' });
  });

  it('keeps the usage a free-text field when the host has no usage list', async () => {
    usagesResponse = 'unavailable';
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch([], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No storage preferences set/)).toBeInTheDocument());
    expect(screen.getByText(/The name of the feature that stores files/)).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Usage'), { target: { value: 'my-own-usage' } });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'New storage provider' }));
    fireEvent.click(await screen.findByText('Other Storage'));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save preference/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].url).toContain('/api/admin/storage/preferences/my-own-usage');
  });

  it('lists every usage with its description and provider, and keeps local areas read-only', async () => {
    usagesResponse = [
      {
        usage: 'generated-media', displayName: 'Generated media', description: 'Speech, images and video a host keeps.',
        source: 'known', writtenBy: 'Host code', defaultBehavior: 'Host default.', configurable: true, reason: null,
        provider: 'storage-local', hasPreference: false, deprecatedAlias: false,
      },
      {
        usage: 'social-media', displayName: 'Social media', description: 'Media that social adapters read to publish.',
        source: 'known', writtenBy: 'Publishing adapters', defaultBehavior: 'Host default.', configurable: true, reason: null,
        provider: 'storage-local', hasPreference: true, deprecatedAlias: false,
      },
      {
        usage: 'agent-files', displayName: 'Agent files', description: 'Files uploaded to an agent run.',
        source: 'known', writtenBy: 'LocalAgentFileStore', defaultBehavior: 'The agent workspace directory.', configurable: false,
        reason: 'Tools read these files by path.', provider: null, hasPreference: false, deprecatedAlias: false,
      },
    ];
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    const socialPreference = { ...preference, usage: 'social-media', providerName: 'storage-other' };
    global.fetch = mockFetch([socialPreference], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;

    render(
      <LariThemeProvider>
        <AuthProvider>
          <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
        </AuthProvider>
      </LariThemeProvider>
    );

    expect(await screen.findByText('Speech, images and video a host keeps.')).toBeInTheDocument();
    expect(screen.getByText('Local, not configurable')).toBeInTheDocument();
    expect(screen.getByText('Tools read these files by path.')).toBeInTheDocument();
    expect(screen.queryByLabelText('Provider for agent-files')).not.toBeInTheDocument();

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Provider for generated-media' }));
    const choices = await screen.findAllByText('Other Storage');
    fireEvent.click(choices[choices.length - 1]);
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('PUT');
    expect(calls[0].url).toContain('/api/admin/storage/preferences/generated-media');
    expect(calls[0].body).toMatchObject({ providerName: 'storage-other' });
  });

  it('shows the base path and the tenant folder of each provider, read-only', async () => {
    layoutResponse = [
      { provider: 'aws-s3', basePath: 'lari/prod', tenantPrefixSetting: 'auto', tenantPrefix: true, state: 'verified', message: null },
      { provider: 'storage-local', basePath: '', tenantPrefixSetting: 'false', tenantPrefix: false, state: 'mismatch', message: 'The store was initialised with another layout.' },
    ];
    usagesResponse = [
      {
        usage: 'social-media', displayName: 'Social media', description: 'Media that social adapters read to publish.',
        source: 'known', writtenBy: 'Publishing adapters', defaultBehavior: 'Host default.', configurable: true, reason: null,
        provider: 'aws-s3', hasPreference: false, deprecatedAlias: false,
        layout: { provider: 'aws-s3', basePath: 'lari/prod', tenantPrefixSetting: 'auto', tenantPrefix: true, state: 'verified', message: null },
      },
    ];
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <LariThemeProvider>
        <AuthProvider>
          <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
        </AuthProvider>
      </LariThemeProvider>
    );

    expect(await screen.findByText('Provider layout')).toBeInTheDocument();
    expect(screen.getByText('Base path lari/prod, one folder per tenant')).toBeInTheDocument();
    expect(screen.getByText('Provider root')).toBeInTheDocument();
    expect(screen.getByText('Verified')).toBeInTheDocument();
    expect(screen.getByText('Does not match the store')).toBeInTheDocument();
    expect(screen.getByText('The store was initialised with another layout.')).toBeInTheDocument();
    expect(screen.queryByRole('textbox', { name: /base path/i })).not.toBeInTheDocument();
  });

  it('keeps a minimum width for the Layout column so its line is not clipped', async () => {
    usagesResponse = [
      {
        usage: 'social-media', displayName: 'Social media', description: 'Media that social adapters read to publish.',
        source: 'known', writtenBy: 'Publishing adapters', defaultBehavior: 'Host default.', configurable: true, reason: null,
        provider: 'aws-s3', hasPreference: false, deprecatedAlias: false,
        layout: { provider: 'aws-s3', basePath: 'lari/prod', tenantPrefixSetting: 'auto', tenantPrefix: true, state: 'verified', message: null },
      },
    ];
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    const { container } = render(
      <LariThemeProvider>
        <AuthProvider>
          <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
        </AuthProvider>
      </LariThemeProvider>
    );

    const line = await screen.findByText('Base path lari/prod, one folder per tenant');
    // The line sits in a bounded block (it wraps inside the column) and the column keeps its width.
    expect(line.parentElement).toHaveClass('storage-panel__cell');
    const headers = Array.from(container.querySelectorAll('th')).map((cell) => cell.textContent);
    const layoutIndex = headers.indexOf('Layout');
    expect(layoutIndex).toBeGreaterThanOrEqual(0);
    const cols = container.querySelectorAll('colgroup')[0].querySelectorAll('col');
    expect(cols[layoutIndex].style.width).toBe(`${LAYOUT_COLUMN_MIN_WIDTH}px`);
    expect(LAYOUT_COLUMN_MIN_WIDTH).toBeGreaterThanOrEqual(280);
  });

  it('hides the layout table when the host has no layout endpoint', async () => {
    layoutResponse = 'unavailable';
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No storage preferences set/)).toBeInTheDocument());
    expect(screen.queryByText('Provider layout')).not.toBeInTheDocument();
  });

  it('deletes a preference', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch([preference], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    // Wrapped in LariThemeProvider: deletePreference now confirms via
    // useLariConfirm (bug fix: this panel previously deleted with
    // no confirmation at all), which resolves through antd's App context.
    render(
      <LariThemeProvider>
        <AuthProvider>
          <StoragePreferencesPanel modules={[storageModule]} onNotice={onNotice} onError={() => undefined} />
        </AuthProvider>
      </LariThemeProvider>
    );

    await screen.findByText('custom-usage');

    await clickRowAction('Remove', 'custom-usage');

    const confirmDeleteButton = await screen.findByRole('button', { name: 'Delete' });
    await act(async () => {
      fireEvent.click(confirmDeleteButton);
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'DELETE')).toBe(true));
    expect(onNotice).toHaveBeenCalledWith("Storage preference for 'custom-usage' removed.");
  });

  it('titles the form "Set a preference" and keeps Save off until both fields are filled, saying what is missing', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText(/No storage preferences set/);
    expect(screen.getByRole('heading', { name: 'Set a preference' })).toBeInTheDocument();
    expect(screen.queryByText(/Add \/ replace/)).toBeNull();
    expect(screen.getByRole('button', { name: /Save preference/i })).toBeDisabled();
    expect(screen.getByText('Required: Usage, Provider')).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText('Usage'), { target: { value: 'custom-usage' } });
    expect(screen.getByText('Required: Provider')).toBeInTheDocument();
  });

  it('shows nine usages on one page without a pager', async () => {
    usagesResponse = Array.from({ length: 9 }, (_, index) => ({
      usage: `usage-${index}`,
      description: 'Files of a feature.',
      source: 'known',
      provider: 'storage-local',
      hasPreference: false,
      deprecatedAlias: false,
    }));
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <StoragePreferencesPanel modules={[storageModule]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findAllByText('usage-8');
    expect(document.querySelector('.ant-pagination')).toBeNull();
  });
});
