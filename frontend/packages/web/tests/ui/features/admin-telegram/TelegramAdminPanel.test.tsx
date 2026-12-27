import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import TelegramAdminPanel from '../../../../dist/features/admin-telegram/TelegramAdminPanel.js';

const response = (body: unknown, status = 200) => ({
  ok: status < 400,
  status,
  headers: new Headers(),
  json: async () => body,
}) as Response;

const link = {
  id: 'l1', channel: 'telegram', channelAccountId: '4242', senderId: '987654321', userId: 'u1',
  createdBy: 'u1', createdAt: '2026-12-24T10:00:00Z', revoked: false, state: 'Active',
};

function mockApi(links: unknown[] = [], linksStatus = 200) {
  global.fetch = vi.fn(async (input: RequestInfo | URL) => {
    const url = input.toString();
    if (url.includes('/sender-links')) {
      return response(linksStatus < 400 ? links : { message: 'Broken.' }, linksStatus);
    }
    return response([{ userId: 'u1', displayName: 'Ana Souza', email: 'ana@example.com', isActive: true }]);
  }) as typeof fetch;
}

const open = () => render(
  <AuthProvider>
    <TelegramAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
  </AuthProvider>,
);

describe('TelegramAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('says that no one is linked', async () => {
    mockApi([{ ...link, channel: 'whatsapp' }]);
    open();
    expect(await screen.findByText('No one is linked')).toBeInTheDocument();
  });

  it('shows the person and the masked id, never the whole one', async () => {
    mockApi([link]);
    const { container } = open();
    expect(await screen.findByText('Ana Souza')).toBeInTheDocument();
    expect(screen.getByText('Telegram id •••• 4321')).toBeInTheDocument();
    expect(container.textContent).not.toContain('987654321');
  });

  it('keeps only the bot number of a pasted token and reuses the one already linked', async () => {
    mockApi([link]);
    open();
    fireEvent.click(await screen.findByRole('button', { name: 'Link person' }));
    const bot = await screen.findByRole('textbox', { name: 'Bot number' });
    expect(bot).toHaveValue('4242');
    fireEvent.change(bot, { target: { value: '555:AAsecret123' } });
    await waitFor(() => expect(bot).toHaveValue('555'));
  });

  it('does not offer to link a person while there is no bot token', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = input.toString();
      if (url.includes('/telegram/bot')) return response({ configured: false, source: 'none', botId: null, canSave: true });
      return response([]);
    }) as typeof fetch;
    open();
    expect(await screen.findByText('Save the bot token above before linking a person.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Link person' })).toBeDisabled();
  });

  it('offers a retry when the links do not load', async () => {
    mockApi([], 500);
    open();
    expect(await screen.findByRole('button', { name: /again|retry/i })).toBeInTheDocument();
  });
});
