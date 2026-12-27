import React from 'react';
import { render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { UsageSourcesCard } from '../../../../dist/features/admin-usage-analytics/UsageSourcesCard.js';

describe('UsageSourcesCard', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
  });

  it('asks for the shown days and lists the sources with their total', async () => {
    const urls: string[] = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      urls.push(url);
      const body = url.includes('reconciliation')
        ? { currencies: [{ currency: 'USD', runs: 3, noRun: { chat: 0, memory: 1, rag: 0, chunking: 0, other: 0 }, generation: 0.5, total: 4.5 }] }
        : {};
      return { ok: true, json: async () => body } as Response;
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <UsageSourcesCard since="2026-06-01" until="2026-06-30" />
      </AuthProvider>
    );

    const block = await screen.findByTestId('usage-sources-USD');
    expect(within(block).getByText('Total')).toBeInTheDocument();
    expect(within(block).getByText('US$\u00a04.50', { normalizer: (text) => text })).toBeInTheDocument();
    expect(within(block).queryByText('Outside runs: chat')).not.toBeInTheDocument();
    const asked = decodeURIComponent(urls.find((url) => url.includes('reconciliation'))!);
    expect(asked).toContain('from=2026-06-01T00:00:00Z&to=2026-06-30T23:59:59Z');
  });
});
