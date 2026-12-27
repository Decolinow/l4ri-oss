import React from 'react';
import { render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, test, vi } from 'vitest';
import MemoryAdminSection from '../../../../dist/features/admin-memory-policy/MemoryAdminSection.js';
import UsageAnalyticsAdminPanel from '../../../../dist/features/admin-usage-analytics/UsageAnalyticsAdminPanel.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn(), permissions: [] as string[] }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, profile: { roles: [], permissions: mocks.permissions } }),
}));

const calledUrls = () => mocks.apiFetch.mock.calls.map((call) => String(call[0]));

beforeEach(() => {
  mocks.apiFetch.mockReset();
  mocks.apiFetch.mockImplementation(async () => ({ ok: false, status: 404, json: async () => ({}) }));
});

test('saved memories of every user are not offered without the manage-all permission', async () => {
  mocks.permissions = ['lari.knowledge.manage'];
  render(<MemoryAdminSection modules={[]} onNotice={() => undefined} onError={() => undefined} />);

  expect(screen.queryByText('Saved memories')).toBeNull();
  await waitFor(() => expect(mocks.apiFetch).toHaveBeenCalled());
  expect(calledUrls().some((url) => url.includes('/memories/browse'))).toBe(false);
});

test('usage analytics without billing does not call the billing endpoints', async () => {
  mocks.permissions = ['lari.usage.read'];
  render(<UsageAnalyticsAdminPanel onError={() => undefined} />);

  await waitFor(() => expect(calledUrls().some((url) => url.includes('/analytics/usage?'))).toBe(true));
  expect(calledUrls().some((url) => /\/usage\/(rollups|export)/.test(url))).toBe(false);
  expect(screen.queryByText('Maintenance')).toBeNull();
});
