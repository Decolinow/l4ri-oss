import React from 'react';
import { render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { UsageSourcesCard } from '../../../../dist/features/admin-usage-analytics/UsageSourcesCard.js';

describe('UsageSourcesCard WhatsApp', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('lists WhatsApp messages in reais, apart from the other currencies', async () => {
    const noRun = { chat: 0, memory: 0, rag: 0, chunking: 0, other: 0 };
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const body = String(input).includes('reconciliation')
        ? {
            currencies: [
              { currency: 'BRL', runs: 0, noRun, generation: 0, whatsApp: 0.35, total: 0.35 },
              { currency: 'USD', runs: 3, noRun, generation: 0, whatsApp: 0, total: 3 },
            ],
          }
        : {};
      return { ok: true, json: async () => body } as Response;
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <UsageSourcesCard since="2026-06-01" until="2026-06-30" />
      </AuthProvider>
    );

    const brl = await screen.findByTestId('usage-sources-BRL');
    expect(within(brl).getByText('WhatsApp messages')).toBeInTheDocument();
    expect(within(screen.getByTestId('usage-sources-USD')).queryByText('WhatsApp messages')).not.toBeInTheDocument();
    expect(screen.getByText('WhatsApp messages are counted by whole calendar month.')).toBeInTheDocument();
  });
});
