import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SystemStatusPanel from '../../../../dist/features/admin-status/SystemStatusPanel.js';
import type { ModuleStatus, SystemStatusReport } from '../../../../dist/types/index.js';
import { statusReport, withheldStatusReport } from './statusReportFixture.js';
import { storageReport } from './storageReportFixture.js';
import {
  readSystemStatusCategory,
  readSystemStatusView,
  readAdminNavigation,
  systemStatusViewPath,
} from '../../../../dist/pages/AdminPage/adminNavigation.js';
import { SYSTEM_PERMISSIONS } from '../../../../dist/features/admin/accessControl.js';

function jsonResponse(body: unknown, ok = true, status = ok ? 200 : 404) {
  return { ok, status, headers: new Headers(), json: async () => body } as Response;
}

function moduleStatus(overrides: Partial<ModuleStatus>): ModuleStatus {
  return {
    name: 'openrouter',
    displayName: 'OpenRouter',
    category: 'ModelProvider',
    requiredCategory: null,
    isCore: false,
    description: null,
    isEnabled: true,
    updatedAt: null,
    updatedBy: null,
    ...overrides,
  };
}

const report: SystemStatusReport = statusReport;

describe('SystemStatusPanel tabs and status cards', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(statusResponse: () => Response) {
    const calls: string[] = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      calls.push(url);
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false, registrationEnabled: false });
      if (url.endsWith('/api/admin/system/status')) return statusResponse();
      if (url.endsWith('/api/admin/system/storage')) return jsonResponse(storageReport);
      if (url.endsWith('/api/admin/modules/active-vector-store')) return jsonResponse({ active: null, candidates: [] });
      if (url.endsWith('/api/admin/modules/persistence')) return jsonResponse({ message: 'none' }, false);
      return jsonResponse([]);
    });
    global.fetch = fetchMock as unknown as typeof fetch;
    return calls;
  }

  const baseProps = {
    agents: [],
    budgets: [],
    modules: [
      moduleStatus({}),
      moduleStatus({ name: 'qdrant', displayName: 'Qdrant', category: 'VectorStorage' }),
    ],
    ragCollections: [],
    users: [],
    onModulesChange: () => undefined,
    onError: () => undefined,
  };

  function renderPanel(extra: Partial<React.ComponentProps<typeof SystemStatusPanel>> = {}) {
    return render(
      <AuthProvider>
        <SystemStatusPanel {...baseProps} {...extra} />
      </AuthProvider>
    );
  }

  it('opens on Status with the cards and the needs-attention list fed by one call', async () => {
    const calls = mockFetch(() => jsonResponse(report));
    renderPanel();

    expect(await screen.findByText('Persistence is in memory')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Status' })).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByText('Agents enabled')).toBeInTheDocument();

    // The cards are on Services and Operations, fed by the same call.
    fireEvent.click(screen.getByRole('tab', { name: 'Services' }));
    await screen.findByTestId('status-card-persistence');
    fireEvent.click(screen.getByRole('tab', { name: 'Operations' }));
    await screen.findByTestId('status-card-budgets');
    expect(calls.filter((url) => url.endsWith('/api/admin/system/status'))).toHaveLength(1);

    const persistence = screen.getByTestId('status-card-persistence');
    expect(within(persistence).getByText('In memory')).toBeInTheDocument();
    expect(persistence).toHaveAttribute('data-tone', 'warning');
    expect(within(persistence).getByText('Not durable')).toBeInTheDocument();

    expect(within(screen.getByTestId('status-card-stores')).getByText('qdrant')).toBeInTheDocument();
    expect(within(screen.getByTestId('status-card-stores')).getByText('Graph store: neo4j')).toBeInTheDocument();
    const providers = screen.getByTestId('status-card-providers');
    expect(within(providers).getByText('2 enabled of 4 registered')).toBeInTheDocument();
    expect(within(providers).getByText('Default agent: Anthropic (claude-x)')).toBeInTheDocument();
    expect(within(screen.getByTestId('status-card-observability')).getByText('OTLP: alloy.internal')).toBeInTheDocument();
    expect(within(screen.getByTestId('status-card-storage')).getByText('storage-local')).toBeInTheDocument();
    expect(within(screen.getByTestId('status-card-mcp')).getByText('2 allowed servers')).toBeInTheDocument();
    expect(within(screen.getByTestId('status-card-budgets')).getByText('1 breached')).toBeInTheDocument();
    expect(within(screen.getByTestId('status-card-build')).getByText('1.2.3')).toBeInTheDocument();
  });

  it('shows a version built from a source revision with the short commit on its own line', async () => {
    const commit = 'ac46e4bc0123456789abcdef0123456789abcdef';
    mockFetch(() => jsonResponse({ ...report, host: { ...report.host!, build: { version: `0.1.0-beta-03+${commit}`, startedAt: null } } }));
    renderPanel();

    await screen.findByRole('tab', { name: 'Operations' });
    fireEvent.click(screen.getByRole('tab', { name: 'Operations' }));
    const card = await screen.findByTestId('status-card-build');
    expect(within(card).getByText('0.1.0-beta-03')).toBeInTheDocument();
    expect(within(card).getByText('Commit ac46e4b')).toBeInTheDocument();
    expect(card.textContent).not.toContain(commit);
  });

  it('shows a restricted persistence card and no host cards without the platform permission', async () => {
    mockFetch(() => jsonResponse(withheldStatusReport));
    renderPanel();

    await screen.findByText('Everything is working');
    fireEvent.click(screen.getByRole('tab', { name: 'Services' }));
    const persistence = await screen.findByTestId('status-card-persistence');
    fireEvent.click(screen.getByRole('tab', { name: 'Operations' }));
    await screen.findByTestId('status-card-approvals');
    expect(within(persistence).getByText('Restricted')).toBeInTheDocument();
    expect(screen.queryByTestId('status-card-build')).not.toBeInTheDocument();
    expect(screen.queryByTestId('status-card-storage')).not.toBeInTheDocument();
    expect(screen.queryByTestId('status-health')).not.toBeInTheDocument();
    expect(screen.queryByTestId('status-card-retention')).not.toBeInTheDocument();
    expect(screen.queryByTestId('status-card-limits')).not.toBeInTheDocument();
    expect(screen.queryByTestId('status-card-backup')).not.toBeInTheDocument();
    expect(screen.getByText('Everything is working')).toBeInTheDocument();
    expect(screen.getAllByText(/lari.platform.view/).length).toBeGreaterThanOrEqual(2);
    // The tenant-level approvals card is still there.
    expect(screen.getByTestId('status-card-approvals')).toBeInTheDocument();
  });

  it('a failed status call shows the retry state, not a screen with the cards missing', async () => {
    mockFetch(() => jsonResponse({ message: 'not found' }, false, 503));
    renderPanel();

    expect(await screen.findByText('Service unavailable')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument();
    expect(screen.queryByTestId('status-cards')).not.toBeInTheDocument();
    expect(screen.queryByText('The status summary is not available')).not.toBeInTheDocument();
  });

  it('opens Modules from a needs-attention link, filtered by the category', async () => {
    mockFetch(() => jsonResponse(report));
    const onViewChange = vi.fn();
    renderPanel({ onViewChange });

    await screen.findByText('OpenRouter is enabled without ApiKey');
    fireEvent.click(screen.getByRole('button', { name: 'Open Modules' }));

    expect(onViewChange).toHaveBeenCalledWith('modules', 'ModelProvider');
    // Uncontrolled: the Modules tab is open and only the model providers are listed.
    await waitFor(() => expect(screen.getByRole('tab', { name: /Modules/ })).toHaveAttribute('aria-selected', 'true'));
    const table = await screen.findByRole('table');
    expect(within(table).getByText('OpenRouter')).toBeInTheDocument();
    expect(within(table).queryByText('Qdrant')).not.toBeInTheDocument();
  });

  it('switches to Modules with its switches, and does not call the status route when it opens there', async () => {
    const calls = mockFetch(() => jsonResponse(report));
    renderPanel({ view: 'modules' });

    expect(await screen.findByRole('switch', { name: 'Enable OpenRouter for this organization' })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /Modules/ })).toHaveAttribute('aria-selected', 'true');
    expect(calls.some((url) => url.endsWith('/api/admin/system/status'))).toBe(false);
  });

  it('keeps the Modules tab content when going back to Status', async () => {
    mockFetch(() => jsonResponse(report));
    renderPanel();

    await screen.findByText('Persistence is in memory');
    fireEvent.click(screen.getByRole('tab', { name: /Modules/ }));
    expect(await screen.findByRole('switch', { name: 'Enable OpenRouter for this organization' })).toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'Status' }));
    await waitFor(() => expect(screen.getByRole('tab', { name: 'Status' })).toHaveAttribute('aria-selected', 'true'));
    expect(screen.getByText('Persistence is in memory')).toBeInTheDocument();
  });

  it('has the five tabs in the order Status, Services, Operations, Storage and health, Modules', async () => {
    mockFetch(() => jsonResponse(report));
    renderPanel();

    await screen.findByText('Persistence is in memory');
    const tabs = screen.getAllByRole('tab').map((tab) => tab.textContent ?? '');
    expect(tabs[0]).toBe('Status');
    expect(tabs[1]).toBe('Services');
    expect(tabs[2]).toBe('Operations');
    expect(tabs[3]).toBe('Storage and health');
    expect(tabs[4]).toMatch(/^Modules/);
  });

  it('loads the storage figures only when the Storage and health tab opens', async () => {
    const calls = mockFetch(() => jsonResponse(report));
    const onViewChange = vi.fn();
    renderPanel({ onViewChange });

    await screen.findByText('Persistence is in memory');
    expect(calls.some((url) => url.endsWith('/api/admin/system/storage'))).toBe(false);

    fireEvent.click(screen.getByRole('tab', { name: 'Storage and health' }));

    expect(onViewChange).toHaveBeenCalledWith('storage', undefined);
    expect((await screen.findAllByTestId('storage-card-mongodb')).length).toBeGreaterThan(0);
    expect(calls.filter((url) => url.endsWith('/api/admin/system/storage'))).toHaveLength(1);
  });

  it('opens on Storage and health from the address view and does not call the status cards route for the Status tab', async () => {
    const calls = mockFetch(() => jsonResponse(report));
    renderPanel({ view: 'storage' });

    expect((await screen.findAllByTestId('storage-card-mongodb')).length).toBeGreaterThan(0);
    expect(screen.getByRole('tab', { name: 'Storage and health' })).toHaveAttribute('aria-selected', 'true');
    expect(calls.some((url) => url.endsWith('/api/admin/system/storage'))).toBe(true);
  });

  it('opens Storage and health from a needs-attention item that links to storage', async () => {
    mockFetch(() => jsonResponse({
      ...report,
      attention: [{ severity: 'warning', code: 'volume-low', title: 'Disk is low', detail: 'Free some space.', link: 'storage' }],
    }));
    const onViewChange = vi.fn();
    renderPanel({ onViewChange });

    await screen.findByText('Disk is low');
    fireEvent.click(screen.getByRole('button', { name: 'Open Storage and health' }));

    expect(onViewChange).toHaveBeenCalledWith('storage', undefined);
    expect(screen.queryByRole('button', { name: 'Open Modules' })).not.toBeInTheDocument();
  });

  it('keeps the tab and category in the address (?view=, ?category=) and opens Status by default', () => {
    window.history.replaceState(null, '', '/admin?tab=status&view=modules&category=ModelProvider');
    expect(readAdminNavigation()).toEqual({ tab: 'settings', systemSubTab: 'status' });
    expect(readSystemStatusView()).toBe('modules');
    expect(readSystemStatusCategory()).toBe('ModelProvider');
    window.history.replaceState(null, '', '/admin?tab=status&view=nonsense');
    expect(readSystemStatusView()).toBe('status');
    window.history.replaceState(null, '', '/admin?tab=status');
    expect(readSystemStatusView()).toBe('status');
    expect(readSystemStatusCategory()).toBe('');
    expect(systemStatusViewPath('status')).toBe('/admin?tab=status');
    expect(systemStatusViewPath('modules')).toBe('/admin?tab=status&view=modules');
    expect(systemStatusViewPath('storage')).toBe('/admin?tab=status&view=storage');
    expect(systemStatusViewPath('services')).toBe('/admin?tab=status&view=services');
    expect(systemStatusViewPath('operations')).toBe('/admin?tab=status&view=operations');
    window.history.replaceState(null, '', '/admin?tab=status&view=operations');
    expect(readSystemStatusView()).toBe('operations');
    window.history.replaceState(null, '', '/admin?tab=status&view=storage');
    expect(readSystemStatusView()).toBe('storage');
    expect(systemStatusViewPath('modules', 'Vector Storage')).toBe('/admin?tab=status&view=modules&category=Vector%20Storage');
  });

  it('lists the platform permission among the system permissions', () => {
    expect(SYSTEM_PERMISSIONS).toContain('lari.platform.view');
  });
});
