import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SkillsAdminPanel from '../../../../dist/features/admin-skills/SkillsAdminPanel.js';

interface CapturedColumn { header: string; minWidth?: number }
const capturedTable = vi.hoisted(() => ({ columns: [] as CapturedColumn[] }));
vi.mock('../../../../dist/design-system/components/LariDataTable.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../../../dist/design-system/components/LariDataTable.js')>();
  return {
    ...actual,
    LariDataTable: (props: { columns?: CapturedColumn[] }) => {
      capturedTable.columns = props.columns ?? [];
      return React.createElement(actual.LariDataTable, props as never);
    },
  };
});

// This admin-panel integration test performs the same auth, catalog and reload
// cycle as the real screen. Give it headroom when the complete suite is run.
vi.setConfig({ testTimeout: 60000 });

function jsonResponse(body: unknown, ok = true) {
  return {
    ok,
    json: async () => body,
  } as Response;
}

const reconcileSkill = {
  key: 'finance.reconcile',
  displayName: 'Reconcile Bank Statement',
  description: 'Use when the user asks to reconcile a bank statement.',
  instructions: 'Call read_bank_statement then match invoices.',
  allowedTools: ['search_invoices'],
  ownerModule: 'skills',
  tags: ['finance'],
  isEnabled: true,
  version: 1,
  tenantId: 'default',
  sourceFormat: 'Native',
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: null,
  isShared: false,
};

describe('SkillsAdminPanel', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(
    skills: unknown[],
    record: (method: string, url: string, body?: unknown) => void
  ) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';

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

      if (method === 'GET' && url.endsWith('/api/admin/skills')) {
        return jsonResponse(skills);
      }

      if (method === 'GET' && url.endsWith('/api/admin/tools')) {
        return jsonResponse([{
          name: 'search_invoices',
          displayName: 'Search invoices',
          description: 'Search invoice records.',
        }]);
      }

      if ((method === 'POST' || method === 'PUT') && url.includes('/api/admin/skills') && !url.endsWith('/import')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...reconcileSkill, ...body });
      }

      if (method === 'DELETE' && url.includes('/api/admin/skills/')) {
        record(method, url);
        return jsonResponse({});
      }

      if (method === 'POST' && url.endsWith('/api/admin/skills/import')) {
        record(method, url, init?.body);
        return jsonResponse([{ fileName: 'reconcile.md', success: true, key: 'finance.reconcile', warnings: [] }]);
      }

      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('loads skills and lists their granted tools', async () => {
    global.fetch = mockFetch([reconcileSkill], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText('Reconcile Bank Statement')).toBeInTheDocument();
    // The row counts the tools; the count opens their display names (the id is in each entry's tooltip).
    fireEvent.click(screen.getByRole('button', { name: '1 tool' }));
    expect(await screen.findByText('Search invoices')).toBeInTheDocument();
    expect(screen.queryByText('search_invoices')).not.toBeInTheDocument();
    expect(within(document.querySelector('.lari-dt-row') as HTMLElement).getByText('Enabled')).toBeInTheDocument();
  });

  it('reserves at least 320 pixels for skill descriptions', async () => {
    global.fetch = mockFetch([reconcileSkill], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Reconcile Bank Statement');
    expect(capturedTable.columns.find((column) => column.header === 'Description')?.minWidth).toBe(320);
  });

  it('shows the empty state when there are no skills', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    expect(await screen.findByText(/No skills yet/)).toBeInTheDocument();
  });

  it('creates a new skill', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch([], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No skills yet/)).toBeInTheDocument());
    fireEvent.click(screen.getAllByRole('button', { name: /New skill/i })[0]);

    fireEvent.change(screen.getByPlaceholderText('finance.reconcile-bank-statement'), {
      target: { value: 'finance.reconcile' },
    });
    fireEvent.change(screen.getByPlaceholderText('Use when the user asks to reconcile a bank statement.'), {
      target: { value: 'Use when the user asks to reconcile a bank statement.' },
    });
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Allowed tools' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Search invoices' }));
    fireEvent.change(screen.getByRole('textbox', { name: /Instructions/i }), {
      target: { value: 'Call read_bank_statement then match invoices.' },
    });

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save skill$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('POST');
    expect(calls[0].body).toMatchObject({
      key: 'finance.reconcile',
      allowedTools: ['search_invoices'],
    });
    expect(onNotice).toHaveBeenCalledWith('Skill "finance.reconcile" saved.');
  });

  it('does not delete when the confirmation is declined', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch([reconcileSkill], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Reconcile Bank Statement'));
    fireEvent.click(screen.getByTitle('Delete skill'));

    const confirmText = await screen.findByText(/Delete the skill "Reconcile Bank Statement"/);
    const confirmDialog = confirmText.closest('.ant-modal-confirm') as HTMLElement;
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toHaveLength(0);
  });

  it('deletes the selected skill and reloads when confirmed', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch([reconcileSkill], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Reconcile Bank Statement'));
    fireEvent.click(screen.getByTitle('Delete skill'));

    const confirmDialog = (await screen.findByText(/Delete the skill "Reconcile Bank Statement"/))
      .closest('[role="dialog"]') as HTMLElement;

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Delete' }));
    });

    await waitFor(() => expect(calls.some((call) => call.method === 'DELETE')).toBe(true));
    expect(onNotice).toHaveBeenCalledWith('Skill deleted.');
  });

  it('imports a SKILL.md file and reports the result', async () => {
    const calls: Array<{ method: string; url: string }> = [];
    global.fetch = mockFetch([], (method, url) => calls.push({ method, url })) as unknown as typeof fetch;
    const onNotice = vi.fn();

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={onNotice} onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(screen.getByText(/No skills yet/)).toBeInTheDocument());

    const file = new File(['---\nname: finance.reconcile\n---\nBody'], 'reconcile.md', { type: 'text/markdown' });
    const input = document.querySelector('input[type="file"]') as HTMLInputElement;

    await act(async () => {
      fireEvent.change(input, { target: { files: [file] } });
    });

    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/import'))).toBe(true));
    expect(onNotice).toHaveBeenCalledWith('Imported 1 of 1 skill file.');
  });

  it('shows built-in skills with a Built-in tag and a disabled edit that explains why', async () => {
    global.fetch = mockFetch([{ ...reconcileSkill, key: 'core.summarize', displayName: 'Summarize', isShared: true }], () => undefined) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Summarize');
    expect(screen.getByText('Built-in')).toBeInTheDocument();
    const edit = screen.getByRole('button', { name: 'Edit Summarize' });
    expect(edit).toHaveAttribute('aria-disabled', 'true');
    expect(edit).toHaveAccessibleDescription('Built-in skills are shared and cannot be edited.');
    fireEvent.click(edit);
    expect(screen.queryByText('Create a new skill')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Import skill/ })).toBeInTheDocument();
  });

  it('counts the tools a skill grants and lists them on request', async () => {
    const many = { ...reconcileSkill, allowedTools: ['t1', 't2', 't3', 't4', 't5'] };
    global.fetch = mockFetch([many], () => undefined) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Reconcile Bank Statement');
    expect(screen.queryByText('t5')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: '5 tools' }));
    expect(await screen.findByText('t5')).toBeInTheDocument();
  });

  it('shows no unexplained icon in front of the skill name and tags built-in skills with their reason', async () => {
    global.fetch = mockFetch([{ ...reconcileSkill, isShared: true }], () => undefined) as unknown as typeof fetch;
    const { container } = render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Reconcile Bank Statement');
    expect(container.querySelector('.anticon-star')).toBeNull();
    expect(container.querySelector('.catalog-title-row')?.textContent).toContain('Built-in');
  });

  it('edits the enabled setting with a switch in the editor', async () => {
    global.fetch = mockFetch([reconcileSkill], () => undefined) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    fireEvent.click(await screen.findByText('Reconcile Bank Statement'));
    expect(await screen.findByRole('switch', { name: 'Enabled' })).toBeChecked();
    expect(screen.queryAllByRole('checkbox')).toHaveLength(0);
  });
});
