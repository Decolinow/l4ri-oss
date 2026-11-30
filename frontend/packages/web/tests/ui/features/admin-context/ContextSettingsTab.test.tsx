import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch }),
}));

import { ContextSettingsTab } from '../../../../dist/features/admin-context/ContextSettingsTab.js';

const stored = {
  enabled: true,
  includeRoutingCatalog: true,
  includeRagCollections: true,
  includeWorkspaceInventory: true,
  includeRetrievalGuidance: true,
};

function response(body: unknown) {
  return { ok: true, status: 200, headers: new Headers(), json: async () => body } as Response;
}

function renderTab() {
  const props = { onNotice: vi.fn(), onError: vi.fn() };
  render(<LariThemeProvider><ContextSettingsTab {...props} /></LariThemeProvider>);
  return props;
}

describe('ContextSettingsTab', () => {
  beforeEach(() => {
    mocks.apiFetch.mockReset();
  });

  it('shows every option as a switch next to its own words', async () => {
    mocks.apiFetch.mockResolvedValue(response(stored));
    renderTab();

    const toggle = await screen.findByRole('switch', { name: 'Include workspace inventory' });
    expect(toggle.closest('.lari-setting-toggle')).toHaveTextContent(/file and folder counts/);
    expect(screen.getAllByRole('switch')).toHaveLength(5);
  });

  it('ends with a Save right under the options that is off until something changes', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT' ? response(JSON.parse(String(init.body))) : response(stored)
    ));
    const props = renderTab();
    await screen.findByRole('switch', { name: 'Enable intelligent context' });

    const save = screen.getByRole('button', { name: /Save context settings/ });
    expect(save).toBeDisabled();
    expect(screen.getByText('No changes to save.')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('switch', { name: 'Include retrieval guidance' }));
    expect(screen.getByRole('button', { name: /Save context settings/ })).toBeEnabled();
    fireEvent.click(screen.getByRole('button', { name: /Save context settings/ }));

    await waitFor(() => expect(props.onNotice).toHaveBeenCalledWith('Context settings saved.'));
    const put = mocks.apiFetch.mock.calls.find(([, init]) => init?.method === 'PUT');
    expect(JSON.parse(String(put?.[1].body)).includeRetrievalGuidance).toBe(false);
    expect(screen.getByRole('button', { name: /Save context settings/ })).toBeDisabled();
  });

  it('turns the sub-options off while the feature is off', async () => {
    mocks.apiFetch.mockResolvedValue(response({ ...stored, enabled: false }));
    renderTab();

    expect(await screen.findByRole('switch', { name: 'Include first-level agent catalog' })).toBeDisabled();
    expect(screen.getByRole('switch', { name: 'Enable intelligent context' })).toBeEnabled();
  });
});
