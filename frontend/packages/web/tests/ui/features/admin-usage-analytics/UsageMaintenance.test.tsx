import React from 'react';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import UsageAnalyticsAdminPanel from '../../../../dist/features/admin-usage-analytics/UsageAnalyticsAdminPanel.js';

function jsonResponse(body: unknown, ok = true, status = ok ? 200 : 400) {
  return { ok, status, json: async () => body, headers: new Headers() } as unknown as Response;
}

const report = {
  since: '2026-06-01T00:00:00Z',
  until: '2026-07-01T00:00:00Z',
  sessionCount: 12,
  totalTokens: 34567,
  totalCost: 4.5,
  currency: 'USD',
  rolledDays: 28,
  rawDays: 3,
  dailyBuckets: [],
  byAgent: [],
  byUser: [],
  byModel: [],
  embeddingByPurpose: [],
};

const rollups = {
  enabled: true,
  storeAvailable: true,
  lastPassAt: '2026-06-30T10:00:00Z',
  lastVerificationAt: '2026-06-30T06:00:00Z',
  rolledDays: 29,
  dirtyDays: 0,
  oldestRolledDay: '2026-06-01',
  newestRolledDay: '2026-06-29',
  rawPurgedBefore: null,
  retentionRawDays: 0,
  outboxPending: 0,
};

const exportStatus = {
  lastRunAt: '2026-06-30T02:31:00Z',
  lastSuccessAt: '2026-06-30T02:31:00Z',
  lastError: null,
  filesWritten: 12,
  rowsWritten: 3400,
  enabled: true,
  moduleEnabled: true,
  datasets: ['ledger', 'generation', 'rollup'],
  nextRunAt: '2026-07-01T02:30:00Z',
};

/** The two maintenance actions are in the Maintenance menu of the filter row. */
async function chooseMaintenance(name: string) {
  await userEvent.click(await screen.findByRole('button', { name: /Maintenance/ }));
  await userEvent.click(await screen.findByRole('menuitem', { name }));
}

interface Calls {
  reprice: unknown[];
  recompute: unknown[];
  exportRuns: unknown[];
  reports: number;
}

/** Routes the calls of the screen; each route can be replaced per test. */
function mockServer(overrides: {
  rollups?: unknown | 'fail';
  exportStatus?: unknown | 'missing';
  reprice?: (body: { dryRun: boolean }) => Response;
  exportRun?: () => Response;
} = {}) {
  const calls: Calls = { reprice: [], recompute: [], exportRuns: [], reports: 0 };
  global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined;
    if (url.includes('/api/auth/status')) {
      return jsonResponse({
        requiresBootstrap: false,
        registrationEnabled: false,
        passwordRegistrationEnabled: true,
        googleAuthenticationEnabled: false,
        gitHubAuthenticationEnabled: false,
        googleConfigured: false,
        gitHubConfigured: false,
      });
    }
    if (url.includes('/api/admin/analytics/usage/reprice')) {
      calls.reprice.push(body);
      return overrides.reprice
        ? overrides.reprice(body)
        : jsonResponse({ rows: 40, changed: 3, skipped: 5, unavailable: 2, daysMarked: 2, dryRun: body.dryRun });
    }
    if (url.includes('/api/admin/analytics/usage/rollups/recompute')) {
      calls.recompute.push(body);
      return jsonResponse({ markedDays: 31 });
    }
    if (url.includes('/api/admin/analytics/usage/rollups')) {
      return overrides.rollups === 'fail' ? jsonResponse({ message: 'boom' }, false, 500) : jsonResponse(overrides.rollups ?? rollups);
    }
    if (url.includes('/api/admin/analytics/usage/export/status')) {
      return overrides.exportStatus === 'missing'
        ? jsonResponse({ error: 'export_not_configured', message: 'not configured' }, false, 404)
        : jsonResponse(overrides.exportStatus ?? exportStatus);
    }
    if (url.includes('/api/admin/analytics/usage/export')) {
      calls.exportRuns.push(body);
      return overrides.exportRun ? overrides.exportRun() : jsonResponse({ daysExported: 2, filesWritten: 5, rowsWritten: 900, errors: [] });
    }
    if (url.includes('/api/admin/analytics/usage')) {
      calls.reports += 1;
      return jsonResponse(report);
    }
    throw new Error(`Unexpected fetch call: ${url}`);
  }) as unknown as typeof fetch;
  return calls;
}

function renderPanel(onError: (message: string | null) => void = () => undefined) {
  return render(
    <AuthProvider>
      <UsageAnalyticsAdminPanel onError={onError} />
    </AuthProvider>
  );
}

describe('Usage analytics: rollup status line, repricing and export card', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('shows the state of the rollups under the filters: newest rolled day, verification and rolled against raw days', async () => {
    mockServer();
    renderPanel();

    const line = await screen.findByTestId('usage-rollup-status');
    expect(line).toHaveTextContent('Newest rolled day:');
    expect(line).toHaveTextContent('28 days from rollups, 3 from raw rows');
    expect(line).not.toHaveTextContent('wait for a rebuild');
    expect(screen.queryByTestId('usage-outbox-pending')).toBeNull();
  });

  it('says so when the rollups are off, and warns about ledger rows parked by an outage, dirty days and the purge watermark', async () => {
    mockServer({
      rollups: { ...rollups, enabled: false, dirtyDays: 2, outboxPending: 4, rawPurgedBefore: '2026-03-01', retentionRawDays: 90 },
    });
    renderPanel();

    const line = await screen.findByTestId('usage-rollup-status');
    expect(line).toHaveTextContent('Daily rollups are switched off');
    // The setting key is behind the technical details, not in the sentence.
    expect(line.querySelector('p')?.textContent).not.toContain('Billing:Analytics');
    expect(line.querySelector('details.lari-technical-details')).toHaveTextContent('Billing:Analytics:Rollups:Enabled');
    expect(line).toHaveTextContent('Raw rows before');
    expect(screen.getByTestId('usage-outbox-pending')).toHaveTextContent('4 usage rows are parked');
  });

  it('leaves the status line out when its route fails, and still shows the report', async () => {
    mockServer({ rollups: 'fail' });
    renderPanel();

    expect(await screen.findByText('Aggregated usage and cost')).toBeInTheDocument();
    expect(screen.queryByTestId('usage-rollup-status')).toBeNull();
    expect(screen.queryByRole('button', { name: /Maintenance/ })).toBeNull();
  });

  it('reprices only after a dry run: the preview counts the rows, the real run follows and the report is reloaded', async () => {
    const calls = mockServer();
    renderPanel();

    await chooseMaintenance('Reprice interval');
    const dialog = await screen.findByRole('dialog');
    const apply = within(dialog).getByRole('button', { name: /^Reprice/ });
    expect(apply).toBeDisabled();
    // A disabled primary action says why, beside the buttons.
    expect(within(dialog).getByText(/Run the preview first/)).toBeInTheDocument();
    // The explanation is one sentence and a short list, not a five-line paragraph.
    expect(within(dialog).getAllByRole('listitem')).toHaveLength(3);

    await userEvent.click(within(dialog).getByRole('button', { name: /Preview/ }));
    const preview = await screen.findByTestId('reprice-preview');
    expect(preview).toHaveTextContent('40 rows were looked at');
    expect(preview).toHaveTextContent('3 would change');
    expect(calls.reprice).toEqual([{ since: '2026-06-01', until: '2026-07-01', dryRun: true }]);

    const reportsBefore = calls.reports;
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Reprice 3 rows' })).toBeEnabled());
    await userEvent.click(within(dialog).getByRole('button', { name: 'Reprice 3 rows' }));

    await waitFor(() => expect(calls.reprice).toHaveLength(2));
    expect(calls.reprice[1]).toEqual({ since: '2026-06-01', until: '2026-07-01', dryRun: false });
    expect(await screen.findByText(/Repriced 3 rows in 2 days/)).toBeInTheDocument();
    await waitFor(() => expect(calls.reports).toBeGreaterThan(reportsBefore));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('offers no real run when the dry run finds nothing to change', async () => {
    mockServer({ reprice: (body) => jsonResponse({ rows: 10, changed: 0, skipped: 10, unavailable: 0, daysMarked: 0, dryRun: body.dryRun }) });
    renderPanel();

    await chooseMaintenance('Reprice interval');
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Preview/ }));

    expect(await screen.findByTestId('reprice-preview')).toHaveTextContent('Nothing to reprice');
    expect(within(dialog).getByRole('button', { name: /^Reprice/ })).toBeDisabled();
    expect(within(dialog).getByText(/nothing to reprice/i, { selector: '.lari-form-footer__reason' })).toBeInTheDocument();
  });

  it('shows the answer of the server in the dialog when the interval starts before the purged rows', async () => {
    mockServer({
      reprice: () => jsonResponse({ message: 'The raw rows before 2026-03-01 were deleted by the retention.' }, false, 409),
    });
    renderPanel();

    await chooseMaintenance('Reprice interval');
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Preview/ }));

    expect(await within(dialog).findByText(/deleted by the retention/)).toBeInTheDocument();
  });

  it('recomputes the rolled days of an interval', async () => {
    const calls = mockServer();
    renderPanel();

    await chooseMaintenance('Recompute rollups');
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Mark 31 days for rebuild/ }));

    await waitFor(() => expect(calls.recompute).toEqual([{ since: '2026-06-01', until: '2026-07-01' }]));
    expect(await screen.findByText(/31 days will be rebuilt from the raw rows/)).toBeInTheDocument();
  });

  it('hides the export card on a host that has no export', async () => {
    mockServer({ exportStatus: 'missing' });
    renderPanel();

    expect(await screen.findByText('Aggregated usage and cost')).toBeInTheDocument();
    await screen.findByTestId('usage-rollup-status');
    expect(screen.queryByText('Parquet export')).toBeNull();
  });

  it('shows the export status and runs the export now, with force and no interval by default', async () => {
    const calls = mockServer();
    renderPanel();

    expect(await screen.findByText('Parquet export')).toBeInTheDocument();
    const status = await screen.findByTestId('usage-export-status');
    // The facts are label and value rows, not one run-on sentence.
    const rows = Array.from(status.querySelectorAll('.usage-export-facts__row')).map((row) => [row.querySelector('dt')?.textContent, row.querySelector('dd')?.textContent]);
    expect(rows.map(([label]) => label)).toEqual(['Last run', 'Last success', 'Next scheduled run', 'Datasets', 'Written so far']);
    expect(rows.find(([label]) => label === 'Datasets')?.[1]).toBe('ledger, generation, rollup');
    expect(rows.find(([label]) => label === 'Written so far')?.[1]).toBe('12 files, 3,400 rows');
    // Force is one word; what it does is the line under the controls.
    expect(screen.getByRole('checkbox', { name: 'Force' })).toBeInTheDocument();
    expect(screen.getByText(/Force writes the days again even when nothing changed/)).toBeInTheDocument();
    // The host switch is on and the module too: nothing blocks the button.
    expect(screen.getByRole('button', { name: 'Run now' })).toBeEnabled();
    expect(screen.queryByText(/switched off on this server/)).toBeNull();

    await userEvent.click(screen.getByRole('checkbox', { name: /Force/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Run now' }));

    expect(await screen.findByTestId('usage-export-result')).toHaveTextContent('2 days exported, 5 files and 900 rows written');
    expect(calls.exportRuns).toEqual([{ force: true }]);
  });

  it('explains why nothing is exported when the tenant has not enabled the module, and disables Run now', async () => {
    mockServer({ exportStatus: { ...exportStatus, moduleEnabled: false } });
    renderPanel();

    expect(await screen.findByText(/has not enabled the Usage export \(Parquet\) module/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Run now' })).toBeDisabled();
    // The reason stands beside the disabled button.
    expect(screen.getByText('The Usage export module is off for this organization.')).toBeInTheDocument();
  });

  it('says what to do when the host export is off and keeps the setting key in the technical details', async () => {
    mockServer({ exportStatus: { ...exportStatus, enabled: false } });
    renderPanel();

    const alert = await screen.findByText(/Ask the server operator to switch it on/);
    const container = alert.closest('.lari-alert') as HTMLElement;
    expect(container).toHaveClass('lari-alert--note');
    const details = container.querySelector('details.lari-technical-details') as HTMLElement;
    expect(details).not.toBeNull();
    expect(details).toHaveTextContent('Billing:Export:Enabled');
    expect(details).not.toHaveAttribute('open');
    // The sentence outside the disclosure never prints the key.
    const sentence = Array.from(alert.childNodes).filter((node) => node.nodeType === Node.TEXT_NODE).map((node) => node.textContent).join('');
    expect(sentence).toContain('Ask the server operator');
    expect(sentence).not.toContain('Billing:Export:Enabled');
    expect(screen.getByRole('button', { name: 'Run now' })).toBeDisabled();
    expect(screen.getByText('The export is switched off on this server.')).toBeInTheDocument();
  });

  it('shows the last error of the export and reports a failed manual run through onError', async () => {
    const errors: Array<string | null> = [];
    mockServer({
      exportStatus: { ...exportStatus, lastError: 'The storage provider refused the write.' },
      exportRun: () => jsonResponse({ error: 'export_in_progress', message: 'An export of this organization is already running.' }, false, 409),
    });
    renderPanel((message) => errors.push(message));

    expect(await screen.findByTestId('usage-export-error')).toHaveTextContent('The storage provider refused the write.');
    await userEvent.click(screen.getByRole('button', { name: 'Run now' }));

    await waitFor(() => expect(errors).toContain('An export of this organization is already running.'));
  });
});
