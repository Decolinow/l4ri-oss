import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import { EmbeddingPricesSection } from '../../../../dist/features/admin-pricing/EmbeddingPricesSection.js';
import { clickRowAction } from '../../rowActionHelper';

vi.setConfig({ testTimeout: 60000 });

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, profile: { roles: ['Administrator'], permissions: [] } }),
}));

const response = (body: unknown, status = 200) => ({ ok: status < 400, status, headers: new Headers(), json: async () => body });
const override = { id: 'o1', provider: 'openai', modelName: 'text-embedding-3-small', pricePer1M: 0.03, currency: 'USD' };
const models = [{ provider: 'openai', modelId: 'text-embedding-3-small' }];

function serve({ overrides = [] as unknown[], saveStatus = 200, listStatus = 200 } = {}) {
  mocks.apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
    if (init?.method) return response({ message: 'refused' }, saveStatus);
    if (url.endsWith('/embedding-pricing/overrides')) return response(overrides, listStatus);
    if (url.endsWith('/pricing/effective')) return response({ items: [{ ...models[0], source: overrides.length ? 'override' : 'catalog', currency: 'USD', inputPer1M: 0.02 }] });
    return response({ providers: [{ provider: 'openai', asOf: '2026-01-01', isStale: true }] });
  });
}

const sent = () => mocks.apiFetch.mock.calls.filter((call) => call[1]?.method).map((call) => [call[1].method, String(call[0])]);
const section = (canEdit = true) => render(<EmbeddingPricesSection models={models} canEdit={canEdit} onNotice={() => undefined} />);
const ROW = 'openai / text-embedding-3-small';

beforeEach(() => { mocks.apiFetch.mockReset(); });

test('shows the price in force, its source and the old list warning; creates an adjustment', async () => {
  serve();
  section();
  expect(await screen.findByText(/The list prices of openai are old/)).toBeTruthy();
  expect(screen.getByText('Catalog')).toBeTruthy();
  await clickRowAction('Adjust price', ROW);
  fireEvent.click(await screen.findByRole('button', { name: 'Save price' }));
  await waitFor(() => expect(sent()).toEqual([['POST', '/api/admin/embedding-pricing/overrides']]));
});

test('changes an adjustment and says when it conflicts', async () => {
  serve({ overrides: [override], saveStatus: 409 });
  section();
  await clickRowAction('Change price', ROW);
  fireEvent.click(await screen.findByRole('button', { name: 'Save price' }));
  expect(await screen.findByText(/already an adjustment/)).toBeTruthy();
  expect(sent()).toEqual([['PUT', '/api/admin/embedding-pricing/overrides/o1']]);
});

test('removes an adjustment after confirming', async () => {
  serve({ overrides: [override] });
  section();
  await clickRowAction('Remove adjustment', ROW);
  expect(sent()).toEqual([]);
  const confirm = await screen.findAllByRole('button', { name: 'Remove adjustment' });
  fireEvent.click(confirm[confirm.length - 1]);
  await waitFor(() => expect(sent()).toEqual([['DELETE', '/api/admin/embedding-pricing/overrides/o1']]));
});

test('offers no change without the permission', async () => {
  serve();
  section(false);
  await screen.findByText('Catalog');
  expect(screen.queryByRole('button', { name: /Adjust/ })).toBeNull();
});

test('is hidden on a server without the price store', async () => {
  serve({ listStatus: 503 });
  const { container } = section();
  await waitFor(() => expect(mocks.apiFetch).toHaveBeenCalled());
  expect(container.textContent).toBe('');
});
