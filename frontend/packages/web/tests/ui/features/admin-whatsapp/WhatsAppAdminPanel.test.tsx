import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import WhatsAppAdminPanel from '../../../../dist/features/admin-whatsapp/WhatsAppAdminPanel.js';
import { formatPhoneInput, isValidPhone, maskPhone } from '../../../../dist/features/admin-whatsapp/phone.js';

const granted = vi.hoisted(() => ({ profiles: true }));
vi.mock('../../../../dist/features/admin/useCanUse.js', () => ({
  useCanUse: () => (permission: string) => permission !== 'lari.profiles.manage' || granted.profiles,
}));

const settings = {
  mode: 'simulator',
  phoneNumberId: '100000000000001',
  accessToken: { key: null, set: false },
  appSecret: { key: null, set: false },
  verifyToken: { key: null, set: false },
  fromHost: false,
};

const response = (body: unknown, status = 200) => ({
  ok: status < 400,
  status,
  headers: new Headers(),
  json: async () => body,
}) as Response;

function mockApi(links: unknown[] = [], settingsStatus = 200) {
  const calls: string[] = [];
  global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = input.toString();
    calls.push(`${init?.method ?? 'GET'} ${url}`);
    if (url.includes('/whatsapp/settings')) {
      return response(settingsStatus < 400 ? settings : { message: 'Broken.' }, settingsStatus);
    }
    if (url.includes('/sender-links')) return response(links);
    if (url.includes('/api/admin/users')) {
      return response([{ userId: 'u1', displayName: 'Ana Souza', email: 'ana@example.com', isActive: true }]);
    }
    return response({});
  }) as typeof fetch;
  return calls;
}

const open = () => render(
  <AuthProvider>
    <WhatsAppAdminPanel onNotice={() => undefined} onError={() => undefined} />
  </AuthProvider>,
);

const openNumbers = async () => fireEvent.click(await screen.findByRole('tab', { name: /Numbers/ }));

describe('WhatsAppAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    granted.profiles = true;
    sessionStorage.clear();
  });

  it('says that nothing is authorized yet', async () => {
    mockApi();
    open();
    await openNumbers();
    expect(await screen.findByText('No number is authorized')).toBeInTheDocument();
  });

  it('shows the person and the masked number, never the whole number or an id', async () => {
    mockApi([{
      id: 'l1', channel: 'whatsapp', channelAccountId: '100000000000001', senderId: '5511987654321', userId: 'u1',
      createdBy: 'u1', createdAt: '2026-12-24T10:00:00Z', revoked: false, state: 'Active',
    }]);
    const { container } = open();
    await openNumbers();
    expect(await screen.findByText('Ana Souza')).toBeInTheDocument();
    expect(screen.getByText('+55 11 •••• 4321')).toBeInTheDocument();
    expect(container.textContent).not.toContain('5511987654321');
    expect(container.textContent).not.toContain('u1');
  });

  it('lets the monthly ceiling be edited', async () => {
    mockApi();
    const calls: string[] = [];
    const inner = global.fetch;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (!input.toString().includes('/whatsapp/rules')) return inner(input, init);
      calls.push(init?.method ?? 'GET');
      return response({
        rules: { monthlyCap: 50, warningPercent: 80, freeServiceMessages: 1000, messagesPerMinute: 20, messagesPerDay: 300, toolChoices: {} },
        tools: [],
        spend: { spent: 0, committed: 0, cap: 50, currency: 'BRL', freeServiceUsed: 0 },
      });
    }) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: /Limits/ }));
    const ceiling = await screen.findByLabelText('Monthly ceiling (R$)');
    expect(ceiling).toBeEnabled();
    // Meta's prices are folded away; the ceiling, the warning and the free replies stay in view.
    const prices = screen.getByLabelText('Price of a utility message template (R$)').closest('details') as HTMLDetailsElement;
    expect(prices.open).toBe(false);
    expect(ceiling.closest('details')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    fireEvent.change(ceiling, { target: { value: '40' } });
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    fireEvent.change(ceiling, { target: { value: '40' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(calls).toContain('PUT'));
  });

  it('warns that a registered number works without confirmation', async () => {
    mockApi();
    open();
    await openNumbers();
    fireEvent.click(await screen.findByRole('button', { name: 'Authorize number' }));
    expect(await screen.findByText(/It works at once, without confirmation/)).toBeInTheDocument();
  });

  it('offers a retry when the settings do not load', async () => {
    mockApi([], 500);
    open();
    expect(await screen.findByRole('button', { name: /again|retry/i })).toBeInTheDocument();
  });

  it('says so when the installation has no WhatsApp channel', async () => {
    mockApi([], 404);
    open();
    expect(await screen.findByText('WhatsApp is not installed here')).toBeInTheDocument();
  });

  it('does not read the numbers without the permission to manage users', async () => {
    granted.profiles = false;
    const calls = mockApi();
    open();
    await openNumbers();
    expect(await screen.findByText('You cannot manage numbers')).toBeInTheDocument();
    await waitFor(() => expect(calls.some((call) => call.includes('sender-links'))).toBe(false));
  });
});

describe('phone numbers', () => {
  it('masks, formats and validates Brazilian numbers', () => {
    expect(maskPhone('5511987654321')).toBe('+55 11 •••• 4321');
    expect(formatPhoneInput('5511987654321')).toBe('+55 (11) 98765-4321');
    expect(isValidPhone('+55 (11) 98765-4321')).toBe(true);
    expect(isValidPhone('+55 (11) 9876')).toBe(false);
  });
});
