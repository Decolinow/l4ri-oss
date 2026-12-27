import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import WhatsAppAdminPanel from '../../../../dist/features/admin-whatsapp/WhatsAppAdminPanel.js';

vi.mock('../../../../dist/features/admin/useCanUse.js', () => ({ useCanUse: () => () => true }));

const settings = {
  mode: 'simulator',
  phoneNumberId: '100000000000001',
  accessToken: { key: null, set: false },
  appSecret: { key: null, set: false },
  verifyToken: { key: null, set: false },
  fromHost: false,
  audience: 'team',
};

const rulesView = (notifyPublishFailures?: boolean) => ({
  rules: {
    monthlyCap: 50, warningPercent: 80, freeServiceMessages: 1000, messagesPerMinute: 20, messagesPerDay: 300, toolChoices: {},
    notifyPublishFailures,
  },
  tools: [],
  spend: { spent: 0, committed: 0, cap: 50, currency: 'BRL', freeServiceUsed: 0 },
});

const response = (body: unknown) => ({ ok: true, status: 200, headers: new Headers(), json: async () => body }) as Response;

/** Returns the bodies sent with PUT. */
function mockApi(publishFailures?: boolean) {
  const sent: Record<string, unknown>[] = [];
  global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = input.toString();
    if (init?.method === 'PUT') sent.push(JSON.parse(String(init.body)) as Record<string, unknown>);
    if (url.includes('/whatsapp/unknown-senders')) return response({ messages: 7, lastAt: '2026-12-24T10:00:00Z' });
    if (url.includes('/whatsapp/settings')) return response(settings);
    if (url.includes('/whatsapp/rules')) return response(rulesView(publishFailures));
    if (url.includes('/sender-links') || url.includes('/api/admin/users') || url.includes('/secrets')) return response([]);
    return response({});
  }) as typeof fetch;
  return sent;
}

const open = () => render(
  <AuthProvider>
    <WhatsAppAdminPanel onNotice={() => undefined} onError={() => undefined} />
  </AuthProvider>,
);

const tab = async (name: RegExp) => fireEvent.click(await screen.findByRole('tab', { name }));

describe('WhatsApp administration', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('says how many messages from unknown numbers were ignored', async () => {
    mockApi();
    open();
    expect(await screen.findByText(/7 messages from unknown numbers ignored/)).toBeInTheDocument();
  });

  it('asks before opening the number to the public', async () => {
    const sent = mockApi();
    open();
    await tab(/Connection/);
    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Who this number answers' }));
    fireEvent.click(await screen.findByTitle('Anyone who writes (public)'));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    const accept = await screen.findByRole('button', { name: 'Open to the public' });
    expect(sent).toHaveLength(0);
    fireEvent.click(accept);
    await waitFor(() => expect(sent[0]?.audience).toBe('public'));
  });

  it('has the publication failure notice on for rules saved without it, and saves it off', async () => {
    const sent = mockApi();
    open();
    await tab(/Notices/);
    const toggle = await screen.findByRole('switch', { name: /Publication failed/ });
    expect(toggle).toBeChecked();
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent[0]?.notifyPublishFailures).toBe(false));
  });

  it('reads back a publication failure notice saved off', async () => {
    mockApi(false);
    open();
    await tab(/Notices/);
    expect(await screen.findByRole('switch', { name: /Publication failed/ })).not.toBeChecked();
  });

  it('asks before an action becomes easier to approve', async () => {
    const sent = mockApi();
    const inner = global.fetch;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method || !input.toString().includes('/whatsapp/rules')) return inner(input, init);
      return response({ ...rulesView(), tools: [{ toolName: 'remind', label: 'Create a reminder', choice: 'medium', locked: false }] });
    }) as typeof fetch;
    open();
    await tab(/Approvals/);
    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Create a reminder' }));
    fireEvent.click(await screen.findByTitle('With a button'));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByText('This makes approving actions on WhatsApp easier than today. Save anyway?');
    expect(sent).toHaveLength(0);
  });

  it('says that linked numbers fall back to the default assistant when no agent is chosen', async () => {
    mockApi();
    const inner = global.fetch;
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => (input.toString().includes('/api/lari/agents')
      ? response([{ id: 'a1', name: 'DefaultAgent', isDefault: true }])
      : inner(input, init))) as typeof fetch;
    open();
    await tab(/Connection/);
    expect(await screen.findByText(/No agent is chosen\./)).toBeInTheDocument();
  });
});
