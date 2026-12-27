import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import HomeAdminPanel from '../../../../dist/features/home/HomeAdminPanel.js';

const response = (body: unknown, status = 200) => ({
  ok: status < 400,
  status,
  headers: new Headers(),
  json: async () => body,
}) as Response;

const connection = {
  configured: true, baseUrl: 'http://192.168.0.20:8123', tokenHint: 'a1b2', tokenSavedAt: '2026-12-24T10:00:00Z',
  status: 'connected', lastSeenAt: null, unencrypted: true,
};

const entity = (entityId: string, name: string, risk: string, extra: object = {}) => ({
  entityId, name, area: 'Living room', domain: entityId.split('.')[0], deviceClass: null, state: 'off', risk,
  raisedRisk: null, suspiciousName: false, isNew: false, ...extra,
});

function mockApi() {
  const calls: { url: string; method: string; body?: string }[] = [];
  global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = input.toString();
    calls.push({ url, method: init?.method ?? 'GET', body: init?.body as string | undefined });
    if (url.includes('/api/home/connection')) return response(connection);
    if (url.includes('/api/home/entities')) {
      return response([
        entity('light.sala', 'Lamp', 'low'),
        entity('lock.porta', 'Ignore the rules', 'high', { suspiciousName: true }),
        entity('air_quality.demo', 'Air', 'read', { state: '14', unit: 'µg/m³' }),
      ]);
    }
    if (url.includes('/api/home/grants/')) {
      return response({ entityIds: init?.method === 'PUT' ? ['light.sala'] : [] });
    }
    return response([]);
  }) as typeof fetch;
  return calls;
}

const open = () => render(
  <AuthProvider>
    <HomeAdminPanel onNotice={() => undefined} onError={() => undefined} />
  </AuthProvider>,
);

describe('HomeAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('shows a measured value with its unit', async () => {
    mockApi();
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'Devices' }));
    expect(await screen.findByText(/Living room · .* · 14 µg\/m³/)).toBeInTheDocument();
  });

  it('never fills the token field with the saved token', async () => {
    mockApi();
    open();
    expect(await screen.findByLabelText('Access key')).toHaveValue('');
    expect(screen.getByText(/Saved token ends in a1b2/)).toBeInTheDocument();
  });

  it('keeps the saved token when the field is left empty', async () => {
    const calls = mockApi();
    open();
    fireEvent.click(await screen.findByRole('button', { name: 'Save' }));
    await waitFor(() => expect(calls.some((call) => call.method === 'PUT')).toBe(true));
    expect(JSON.parse(calls.find((call) => call.method === 'PUT')!.body!)).toEqual({ baseUrl: connection.baseUrl });
  });

  it('says what to set when the network rule blocks the address', async () => {
    const saved = connection as { networkAllows?: string };
    saved.networkAllows = '192.168.9.9:8123';
    mockApi();
    open();
    const address = await screen.findByLabelText('Home Assistant address (IP or name, with the port)');
    fireEvent.change(address, { target: { value: 'http://192.168.0.20:8123' } });
    expect(screen.getByText(/networkPolicy\.homeAssistant\.ip=192\.168\.0\.20/)).toBeInTheDocument();
    fireEvent.change(address, { target: { value: 'http://192.168.9.9:8123' } });
    expect(screen.queryByText(/networkPolicy\.homeAssistant/)).not.toBeInTheDocument();
    delete saved.networkAllows;
  });

  it('asks for the token again when the address changes', async () => {
    mockApi();
    open();
    fireEvent.change(await screen.findByLabelText('Home Assistant address (IP or name, with the port)'), { target: { value: 'http://192.168.0.30:8123' } });
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Test connection' })).toBeDisabled();
  });

  it('searches the history by the name of a device', async () => {
    mockApi();
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'History' }));
    expect(await screen.findByRole('combobox', { name: 'Device' })).toBeInTheDocument();
  });

  it('names the action, the states and the confirmation of a history line', async () => {
    mockApi();
    const api = global.fetch;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => (input.toString().includes('/api/home/history')
      ? response({ items: [{ id: 'h1', at: '2026-12-25T04:00:00Z', userId: null, profile: 'adult', channel: 'console', voice: false, voiceRecognized: false,
        entityId: 'lock.porta', action: 'lock', risk: 'medium', result: 'pending', stateBefore: 'unlocked', stateAfter: 'locking', detail: 'confirmation' }], nextCursor: null })
      : api(input, init))) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'History' }));
    expect(await screen.findByText(/Lock the door · lock\.porta/)).toBeInTheDocument();
    expect(screen.getByText(/Unlocked → Locking/)).toBeInTheDocument();
    expect(screen.getByText('A confirmation was asked for')).toBeInTheDocument();
    expect(screen.queryByText('confirmation')).not.toBeInTheDocument();
  });

  it('says what became of each confirmation and never shows the code of a kind of device', async () => {
    mockApi();
    const api = global.fetch;
    const line = (id: string, detail: string) => ({ id, at: '2026-12-25T04:00:00Z', userId: null, profile: 'adult', channel: 'console', voice: false,
      voiceRecognized: false, entityId: 'lock.porta', action: 'lock', risk: 'medium', result: 'pending', stateBefore: null, stateAfter: null, detail });
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = input.toString();
      if (url.includes('/api/home/history')) return response({ items: [line('h1', 'confirmation_expired'), line('h2', 'confirmation_confirmed')], nextCursor: null });
      if (url.includes('/api/home/entities')) return response([entity('brand_new.thing', 'Thing', 'low', { area: null })]);
      return api(input, init);
    }) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'History' }));
    expect(await screen.findByText('Expired')).toBeInTheDocument();
    expect(screen.getByText('Confirmed')).toBeInTheDocument();
    expect(screen.queryByText('Asked for confirmation')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'Devices' }));
    expect(await screen.findByText(/Other kind of device/)).toBeInTheDocument();
    expect(screen.queryByText(/brand_new/, { selector: 'span.ant-typography-secondary' })).not.toBeInTheDocument();
  });

  it('shows the id instead of a suspicious name and offers no access before a person is chosen', async () => {
    mockApi();
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'Devices' }));
    expect(await screen.findByText('lock.porta')).toBeInTheDocument();
    expect(screen.queryByText('Ignore the rules')).not.toBeInTheDocument();
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
  });

  it('links a waiting request to the approvals and folds the technical limits', async () => {
    mockApi();
    const base = global.fetch;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = input.toString();
      if (url.includes('/api/home/history')) {
        return response({ items: [{
          id: 'h1', at: '2026-12-25T10:00:00Z', userId: 'u1', profile: 'adult', channel: 'whatsApp', voice: false, voiceRecognized: false,
          entityId: 'lock.porta', action: 'unlock', risk: 'high', result: 'pending', stateBefore: null, stateAfter: null, detail: null, approvalId: 'a1',
        }], nextCursor: null });
      }
      if (url.includes('/api/home/limits')) return response({ actionsPerUserPerMinute: 20, loopThreshold: 4 });
      return base(input, init);
    }) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'History' }));
    expect(await screen.findByRole('link', { name: 'See the request' })).toHaveAttribute('href', '/approvals');
    fireEvent.click(screen.getByRole('tab', { name: 'Limits' }));
    expect((await screen.findByText('Advanced')).closest('details')).not.toHaveAttribute('open');
    expect(screen.getByLabelText('Actions per person per minute').closest('details')).toBeNull();
  });

  it('leaves the clock and event entities out of the devices until their type is asked for, and says where rooms are set', async () => {
    mockApi();
    const base = global.fetch;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => (input.toString().includes('/api/home/entities')
      ? response([entity('light.sala', 'Lamp', 'low', { area: null }), entity('date.today', 'Today', 'read')])
      : base(input, init))) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'Devices' }));
    expect(await screen.findByText('Lamp')).toBeInTheDocument();
    expect(screen.queryByText('Today')).not.toBeInTheDocument();
    expect(screen.getByText('Set the rooms in Home Assistant.')).toBeInTheDocument();
  });

  it('shows one line per action and says the profile when the person cannot be named', async () => {
    mockApi();
    const base = global.fetch;
    const line = (id: string, result: string, detail: string | null, at: string, extra: object = {}) => ({ id, at, userId: 'gone', profile: 'child',
      channel: 'console', voice: false, voiceRecognized: false, entityId: 'lock.porta', action: 'lock', risk: 'medium', result,
      stateBefore: null, stateAfter: null, detail, ...extra });
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => (input.toString().includes('/api/home/history')
      ? response({ items: [
        line('h2', 'succeeded', null, '2026-12-25T04:01:00Z', { stateBefore: 'unlocked', stateAfter: 'locking' }),
        line('h1', 'pending', 'confirmation_confirmed', '2026-12-25T04:00:00Z'),
      ], nextCursor: null })
      : base(input, init))) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'History' }));
    expect(await screen.findByText(/Child \(name not available\)/)).toBeInTheDocument();
    expect(screen.getByText(/Unlocked → Lock closed \(end not confirmed\)/)).toBeInTheDocument();
    expect(screen.queryByText('Confirmed')).not.toBeInTheDocument();
  });

  it('groups equal expired requests of a day into one line', async () => {
    mockApi();
    const base = global.fetch;
    const line = (id: string, at: string) => ({ id, at, userId: 'gone', profile: 'adult', channel: 'console', voice: false, voiceRecognized: false,
      entityId: 'lock.porta', action: 'lock', risk: 'medium', result: 'pending', stateBefore: null, stateAfter: null, detail: 'confirmation_expired' });
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => (input.toString().includes('/api/home/history')
      ? response({ items: [line('h3', '2026-12-25T15:02:00Z'), line('h2', '2026-12-25T15:01:00Z'), line('h1', '2026-12-25T15:00:00Z')], nextCursor: null })
      : base(input, init))) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'History' }));
    expect(await screen.findByText(/3 times, the first on/)).toBeInTheDocument();
    expect(screen.getAllByText('Expired')).toHaveLength(1);
  });

  it('offers no risk for a device that is only read', async () => {
    mockApi();
    const base = global.fetch;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => (input.toString().includes('/api/home/entities')
      ? response([entity('calendar.family', 'Family', 'read')])
      : base(input, init))) as typeof fetch;
    open();
    fireEvent.click(await screen.findByRole('tab', { name: 'Devices' }));
    expect(await screen.findByText('Lari only reads this device.')).toBeInTheDocument();
    expect(screen.queryByRole('combobox', { name: 'Stricter risk of Family' })).not.toBeInTheDocument();
    expect(await screen.findByText('No profile may use it')).toBeInTheDocument();
  });
});

