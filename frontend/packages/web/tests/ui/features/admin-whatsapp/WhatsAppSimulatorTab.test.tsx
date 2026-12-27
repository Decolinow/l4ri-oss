import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { WhatsAppSimulatorTab } from '../../../../dist/features/admin-whatsapp/simulator/index.js';
import {
  buttonAction,
  isRepeat,
  maskNumbers,
  resultLabel,
} from '../../../../dist/features/admin-whatsapp/simulator/simulatorModel.js';

vi.setConfig({ testTimeout: 30_000 });

const API = '/api/admin/channels/whatsapp/simulator';

function jsonResponse(body: unknown, status = 200) {
  return { ok: status < 400, status, json: async () => body, headers: new Headers() } as Response;
}

const phone = { id: 'p1', name: 'Ana', number: '+55 00 •••• 0001', bsuid: null, onlyBsuid: false };
const state = { phones: [phone], templates: [], spend: { delivered: {}, freeServiceUsed: 0, totalBrl: 0 } };
const question = {
  id: 'wamid.1',
  inbound: false,
  type: 'interactive',
  text: 'Criar lembrete?',
  buttons: [{ id: 'apr:1:n', title: 'Aprovar' }],
  status: 'read',
  at: '2026-12-24T12:00:00Z',
  replyToId: null,
};

type Call = { method: string; url: string; body?: unknown };

function mockFetch(calls: Call[], stateAnswer: () => Response = () => jsonResponse(state)) {
  return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false });
    const method = init?.method || 'GET';
    calls.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : undefined });
    if (url.endsWith(`${API}/state`)) return stateAnswer();
    if (url.endsWith(`${API}/phones/p1/messages`)) return jsonResponse([question]);
    return jsonResponse({ webhookStatus: 200 });
  });
}

const open = () => render(<AuthProvider><WhatsAppSimulatorTab /></AuthProvider>);

describe('WhatsAppSimulatorTab', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('shows the conversation and sends a tap on a button as a reply to that message', async () => {
    const calls: Call[] = [];
    global.fetch = mockFetch(calls) as typeof fetch;
    open();

    fireEvent.click(await screen.findByRole('button', { name: 'Aprovar' }));

    await waitFor(() => expect(calls.find((call) => call.url.endsWith(`${API}/inbound`))?.body).toEqual({
      phoneId: 'p1', kind: 'button_reply', text: 'Aprovar', buttonId: 'apr:1:n', replyToId: 'wamid.1',
    }));
  });

  it('sends what is written as the selected phone', async () => {
    const calls: Call[] = [];
    global.fetch = mockFetch(calls) as typeof fetch;
    open();

    fireEvent.change(await screen.findByRole('textbox', { name: 'Message' }), { target: { value: ' VINCULAR 123456 ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));

    await waitFor(() => expect(calls.find((call) => call.url.endsWith(`${API}/inbound`))?.body)
      .toEqual({ phoneId: 'p1', kind: 'text', text: 'VINCULAR 123456' }));
  });

  it('says so when the simulator is off', async () => {
    global.fetch = mockFetch([], () => jsonResponse({}, 404)) as typeof fetch;
    open();
    expect(await screen.findByText('The simulator is off')).toBeTruthy();
  });

  it('shows why it could not load, for example without permission', async () => {
    global.fetch = mockFetch([], () => jsonResponse({ message: 'Forbidden for this user' }, 403)) as typeof fetch;
    open();
    expect((await screen.findAllByText(/the WhatsApp simulator|Forbidden/)).length).toBeGreaterThan(0);
  });

  it('asks for a first phone when there is none', async () => {
    global.fetch = mockFetch([], () => jsonResponse({ ...state, phones: [] })) as typeof fetch;
    open();
    expect(await screen.findByText('No test phone yet')).toBeTruthy();
  });
});

describe('simulator model', () => {
  it('masks whole numbers and leaves other digits alone', () => {
    expect(maskNumbers('to 5500900000001 at 1766577600, id 100000000000001'))
      .toBe('to +55 00 •••• 0001 at 1766577600, id 100000000000001');
  });

  it('opens a link button and picks a list reply for more than three choices', () => {
    const rows = [1, 2, 3, 4].map((row) => ({ id: `r${row}`, title: `Row ${row}` }));
    expect(buttonAction({ ...question, buttons: rows }, rows[0], 'p1')).toMatchObject({ inbound: { kind: 'list_reply' } });
    expect(buttonAction(question, { id: 'https://lari.test/approvals', title: 'Ver' }, 'p1'))
      .toEqual({ href: 'https://lari.test/approvals' });
  });

  it('names the result of a step and recognises a repeated webhook', () => {
    expect(resultLabel('rejected_signature')).toBe('refused: wrong signature');
    expect(resultLabel('refused:131047')).toBe('refused by Meta (code 131047)');
    const step = { at: question.at, direction: 'in', payload: '{}', result: 'accepted' };
    expect(isRepeat([step, step], 1)).toBe(true);
    expect(isRepeat([step, step], 0)).toBe(false);
  });
});
