import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

const mocks = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  refreshProfile: vi.fn(),
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    apiFetch: mocks.apiFetch,
    refreshProfile: mocks.refreshProfile,
  }),
}));

import { RegionalSettingsCard } from '../../../../dist/features/admin-settings/RegionalSettingsCard.js';

function jsonResponse(body: unknown, status = 200) {
  return { ok: status >= 200 && status < 300, status, headers: new Headers(), json: async () => body } as Response;
}

function renderCard(overrides: Partial<React.ComponentProps<typeof RegionalSettingsCard>> = {}) {
  const props = {
    onNotice: vi.fn(),
    onError: vi.fn(),
    onSaved: vi.fn(),
    ...overrides,
  };
  render(<LariThemeProvider><RegionalSettingsCard {...props} /></LariThemeProvider>);
  return props;
}

async function choose(label: string, optionText: string) {
  fireEvent.mouseDown(screen.getByLabelText(label));
  const option = await screen.findByText(optionText, { selector: '.ant-select-item-option-content' });
  fireEvent.click(option);
}

describe('RegionalSettingsCard', () => {
  beforeEach(() => {
    mocks.apiFetch.mockReset();
    mocks.refreshProfile.mockReset();
    mocks.refreshProfile.mockResolvedValue(undefined);
  });

  it('loads the current regional settings', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ locale: 'pt-BR', currency: 'BRL', timeZone: 'America/Sao_Paulo' }));
    renderCard();

    expect(mocks.apiFetch.mock.calls[0][0]).toBe('/api/admin/presentation-settings');
    await waitFor(() => {
      expect(screen.getByLabelText('Locale').closest('.ant-select')).toHaveTextContent('Portuguese (Brazil)');
    });
    expect(screen.getByLabelText('Currency').closest('.ant-select')).toHaveTextContent('BRL');
    expect(screen.getByLabelText('Time zone').closest('.ant-select')).toHaveTextContent('America/Sao_Paulo');
  });

  it('starts a tenant that never chose with the time zone of the browser, not UTC', async () => {
    const real = Intl.DateTimeFormat().resolvedOptions();
    const spy = vi.spyOn(Intl.DateTimeFormat.prototype, 'resolvedOptions').mockReturnValue({ ...real, timeZone: 'America/Sao_Paulo' });
    try {
      mocks.apiFetch.mockResolvedValue(jsonResponse({ locale: 'en-US', currency: null, timeZone: 'UTC' }));
      renderCard();

      await waitFor(() => {
        expect(screen.getByLabelText('Time zone').closest('.ant-select')).toHaveTextContent('America/Sao_Paulo');
      });
      expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();
    } finally {
      spy.mockRestore();
    }
  });

  it('shows a locale the list does not offer instead of dropping it', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ locale: 'it-IT', currency: null, timeZone: 'UTC' }));
    renderCard();

    await waitFor(() => {
      expect(screen.getByLabelText('Locale').closest('.ant-select')).toHaveTextContent('it-IT');
    });
    expect(screen.getByLabelText('Currency').closest('.ant-select')).toHaveTextContent('None');
  });

  it('saves the chosen values, refreshes the profile and reports success', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT'
        ? jsonResponse(JSON.parse(String(init.body)))
        : jsonResponse({ locale: 'en-US', currency: 'USD', timeZone: 'UTC' })
    ));
    const props = renderCard();
    await waitFor(() => expect(screen.getByLabelText('Locale').closest('.ant-select')).toHaveTextContent('English (United States)'));

    await choose('Locale', 'Portuguese (Brazil)');
    await choose('Currency', 'BRL');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(props.onNotice).toHaveBeenCalledWith('Regional settings saved.'));
    const put = mocks.apiFetch.mock.calls.find(([, init]) => init?.method === 'PUT');
    expect(put?.[0]).toBe('/api/admin/presentation-settings');
    expect(JSON.parse(String(put?.[1].body))).toEqual({ locale: 'pt-BR', currency: 'BRL', timeZone: 'UTC' });
    expect(mocks.refreshProfile).toHaveBeenCalledTimes(1);
    expect(props.onSaved).toHaveBeenCalledWith({ locale: 'pt-BR', currency: 'BRL', timeZone: 'UTC' });
  });

  it('sends a null currency when None is chosen', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT'
        ? jsonResponse(JSON.parse(String(init.body)))
        : jsonResponse({ locale: 'en-US', currency: 'USD', timeZone: 'UTC' })
    ));
    renderCard();
    await waitFor(() => expect(screen.getByLabelText('Currency').closest('.ant-select')).toHaveTextContent('USD'));

    await choose('Currency', 'None');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => {
      const put = mocks.apiFetch.mock.calls.find(([, init]) => init?.method === 'PUT');
      expect(JSON.parse(String(put?.[1].body)).currency).toBeNull();
    });
  });

  it('shows the validation message of a rejected save and keeps the profile unchanged', async () => {
    mocks.apiFetch.mockImplementation(async (_path: string, init?: RequestInit) => (
      init?.method === 'PUT'
        ? jsonResponse({ title: 'Invalid presentation settings', message: 'Time zone \'Mars/Olympus\' is not a valid IANA time zone.' }, 400)
        : jsonResponse({ locale: 'en-US', currency: null, timeZone: 'UTC' })
    ));
    const props = renderCard();
    await waitFor(() => expect(screen.getByLabelText('Locale').closest('.ant-select')).toHaveTextContent('English (United States)'));

    await choose('Locale', 'Portuguese (Brazil)');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText(/not a valid IANA time zone/)).toBeInTheDocument();
    expect(mocks.refreshProfile).not.toHaveBeenCalled();
    expect(props.onNotice).not.toHaveBeenCalled();
  });

  it('shows the save bar only while a value differs, and discards it', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ locale: 'en-US', currency: 'USD', timeZone: 'UTC' }));
    renderCard();
    await waitFor(() => expect(screen.getByLabelText('Locale').closest('.ant-select')).toHaveTextContent('English (United States)'));
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();

    await choose('Currency', 'BRL');
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();

    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(screen.getByLabelText('Currency').closest('.ant-select')).toHaveTextContent('USD');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });

  it('shows a load failure', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ message: 'Administrator access is required.' }, 403));
    renderCard();

    expect(await screen.findByText('Administrator access is required.')).toBeInTheDocument();
  });

  it('previews the draft values', async () => {
    mocks.apiFetch.mockResolvedValue(jsonResponse({ locale: 'pt-BR', currency: 'BRL', timeZone: 'UTC' }));
    renderCard();

    const preview = await screen.findByText(/^Preview:/);
    expect(preview.textContent?.replace(/[  ]/g, ' ')).toContain('R$ 1.234,56');
  });
});
