import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SkillsAdminPanel from '../../../../dist/features/admin-skills/SkillsAdminPanel.js';
import PlaceholdersAdminPanel from '../../../../dist/features/admin-placeholders/PlaceholdersAdminPanel.js';
import SecretsAdminPanel from '../../../../dist/features/admin-secrets/SecretsAdminPanel.js';
import PricingPanel from '../../../../dist/features/admin-pricing/PricingPanel.js';
import RagPoliciesPanel from '../../../../dist/features/admin-rag/RagPoliciesPanel.js';
import RagAdminPanel from '../../../../dist/features/admin-rag/RagAdminPanel.js';
import MemoryPoliciesPanel from '../../../../dist/features/admin-memory-policy/MemoryPoliciesPanel.js';
import IntegrationsAdminPanel from '../../../../dist/features/admin-integrations/IntegrationsAdminPanel.js';
import StoragePreferencesPanel from '../../../../dist/features/admin-storage/StoragePreferencesPanel.js';
import SecurityAuditAdminPanel from '../../../../dist/features/admin-security-audit/SecurityAuditAdminPanel.js';
import UsageAnalyticsAdminPanel from '../../../../dist/features/admin-usage-analytics/UsageAnalyticsAdminPanel.js';
import BudgetProgressPanel from '../../../../dist/features/admin-budgets/BudgetProgressPanel.js';
import SystemStatusPanel from '../../../../dist/features/admin-status/SystemStatusPanel.js';
import { withheldStatusReport } from '../admin-status/statusReportFixture.js';
import { ContextSettingsTab } from '../../../../dist/features/admin-context/ContextSettingsTab.js';

vi.setConfig({ testTimeout: 15000 });

const noop = () => undefined;

interface PanelCase {
  name: string;
  endpoint: string;
  /** Body returned once the retry succeeds; an empty list by default. */
  success?: unknown;
  /** Bodies of other endpoints (matched by suffix) that a panel needs to render once its first load works. */
  others?: Record<string, unknown>;
  element: (onError: (message: string | null) => void) => React.ReactElement;
}

const usageReport = {
  since: '2026-01-01T00:00:00Z',
  until: '2026-01-08T00:00:00Z',
  sessionCount: 0,
  totalTokens: 0,
  totalCost: 0,
  currency: 'USD',
  byAgent: [],
  byUser: [],
  byModel: [],
  dailyBuckets: [],
  embeddingByPurpose: [],
};

const panels: PanelCase[] = [
  { name: 'skills', endpoint: '/api/admin/skills', element: (onError) => <SkillsAdminPanel onNotice={noop} onError={onError} /> },
  { name: 'placeholders', endpoint: '/api/admin/placeholders/catalog', success: { registered: [], system: [], runtime: [] }, element: (onError) => <PlaceholdersAdminPanel onNotice={noop} onError={onError} /> },
  { name: 'secrets', endpoint: '/api/admin/secrets', element: (onError) => <SecretsAdminPanel onNotice={noop} onError={onError} /> },
  { name: 'pricing', endpoint: '/api/admin/pricing/overview', success: { overridesScope: 'host', catalog: { asOf: '2026-11-24', oldestAsOf: '2026-11-24', oldestAgeDays: 1, staleAfterDays: 120, isStale: false }, units: [], kinds: [], items: [] }, element: (onError) => <PricingPanel onNotice={noop} onError={onError} /> },
  { name: 'RAG policies', endpoint: '/api/admin/rag/policies', element: (onError) => <RagPoliciesPanel onNotice={noop} onError={onError} /> },
  { name: 'RAG collections', endpoint: '/api/admin/rag/collections', element: (onError) => <RagAdminPanel onNotice={noop} onError={onError} /> },
  { name: 'memory policies', endpoint: '/api/admin/memory/policies', element: (onError) => <MemoryPoliciesPanel onNotice={noop} onError={onError} /> },
  { name: 'integrations', endpoint: '/api/admin/integrations/api-tools', element: (onError) => <IntegrationsAdminPanel onNotice={noop} onError={onError} /> },
  { name: 'storage preferences', endpoint: '/api/admin/storage/preferences', element: (onError) => <StoragePreferencesPanel modules={[]} onNotice={noop} onError={onError} /> },
  { name: 'security audit', endpoint: '/api/admin/security-audit', element: (onError) => <SecurityAuditAdminPanel onError={onError} /> },
  { name: 'usage analytics', endpoint: '/api/admin/analytics/usage', success: usageReport, element: (onError) => <UsageAnalyticsAdminPanel onError={onError} /> },
  { name: 'budget progress', endpoint: '/api/admin/budgets/progress', success: { generatedAtUtc: '2026-01-01T00:00:00Z', budgets: [] }, element: (onError) => <BudgetProgressPanel agents={[]} refreshSignal={0} onError={onError} /> },
  { name: 'context settings', endpoint: '/api/admin/context-settings', success: {}, element: (onError) => <ContextSettingsTab onNotice={noop} onError={onError} /> },
  {
    name: 'system status',
    endpoint: '/api/admin/integrations/api-tools',
    others: { '/api/admin/system/status': withheldStatusReport },
    element: (onError) => (
      <SystemStatusPanel agents={[]} budgets={[]} modules={[]} ragCollections={[]} users={[]} onModulesChange={noop} onError={onError} />
    ),
  },
];

function response(status: number, body: unknown): Response {
  return {
    ok: status >= 200 && status < 300,
    status,
    headers: new Headers(),
    json: async () => body,
  } as Response;
}

describe('admin panels when the first load fails', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(endpoint: string, failure: () => Response, success: unknown = [], others: Record<string, unknown> = {}) {
    const calls: string[] = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) {
        return response(200, { requiresBootstrap: false, registrationEnabled: false });
      }
      if (url.includes(endpoint)) {
        calls.push(url);
        if (calls.length === 1) return failure();
        return response(200, success);
      }
      const other = Object.keys(others).find((suffix) => url.endsWith(suffix));
      return response(200, other ? others[other] : []);
    });
    return { fetchMock, calls };
  }

  it.each(panels)('$name shows the error state with Retry and no empty table', async ({ endpoint, element, success, others }) => {
    const { fetchMock, calls } = mockFetch(endpoint, () => response(503, {}), success, others);
    global.fetch = fetchMock as unknown as typeof fetch;
    const onError = vi.fn();

    const { container } = render(<AuthProvider>{element(onError)}</AuthProvider>);

    const alert = (await screen.findByText('Service unavailable')).closest('[role="alert"]') as HTMLElement;
    expect(alert).toHaveTextContent('Service unavailable');
    expect(alert).toHaveTextContent('Check that the service is running and try again');
    expect(container.querySelector('.ant-empty')).toBeNull();
    expect(container.querySelector('table')).toBeNull();
    expect(onError).not.toHaveBeenCalledWith(expect.stringMatching(/./));

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(calls.length).toBeGreaterThanOrEqual(2));
    await waitFor(() => expect(screen.queryByText('Service unavailable')).toBeNull());
  });

  it('shows the permission state without Retry for a 403', async () => {
    const { fetchMock } = mockFetch('/api/admin/skills', () => response(403, { title: 'Forbidden' }));
    global.fetch = fetchMock as unknown as typeof fetch;

    render(<AuthProvider><SkillsAdminPanel onNotice={noop} onError={noop} /></AuthProvider>);

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('You do not have access');
    expect(alert).toHaveTextContent('Ask an administrator for access to Skills');
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });

  it('shows the module state for a disabled module', async () => {
    const { fetchMock } = mockFetch('/api/admin/rag/policies', () =>
      response(403, { title: 'Module Not Enabled', detail: "Module 'Qdrant' is not enabled.", moduleName: 'Qdrant' }));
    global.fetch = fetchMock as unknown as typeof fetch;

    render(<AuthProvider><RagPoliciesPanel onNotice={noop} onError={noop} /></AuthProvider>);

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('This module is turned off');
    expect(alert).toHaveTextContent('The Qdrant module is not enabled');
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });
});
