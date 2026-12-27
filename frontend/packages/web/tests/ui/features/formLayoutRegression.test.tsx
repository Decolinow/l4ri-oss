import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { AuthProvider } from '../../../dist/app/AuthContext.js';
import IntegrationsAdminPanel from '../../../dist/features/admin-integrations/IntegrationsAdminPanel.js';
import { AgentsTab } from '../../../dist/features/admin-agents/AgentsTab.js';
import { BudgetsTab } from '../../../dist/features/admin-budgets/BudgetsTab.js';

/**
 * Layout regressions of the worst forms: an options row that mixed checkboxes, a select, a number input and two
 * multi-selects with different label heights, control widths and baselines. jsdom has no layout, so these tests pin the
 * structure that makes the layout correct (one grid, one field structure, one control class) and the accessibility of
 * every field (label, hint through aria-describedby, required marker). The stylesheet rules are pinned by
 * tests/ui/design-system/formLayoutCss.test.ts.
 */

vi.setConfig({ testTimeout: 60_000 });

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const authStatus = {
  requiresBootstrap: false,
  registrationEnabled: false,
  passwordRegistrationEnabled: true,
  googleAuthenticationEnabled: false,
  gitHubAuthenticationEnabled: false,
  googleConfigured: false,
  gitHubConfigured: false,
};

const originalFetch = global.fetch;

afterEach(() => {
  global.fetch = originalFetch;
  sessionStorage.clear();
  vi.restoreAllMocks();
});

/** Every field of a grid shares one structure: a label row above a control. */
function expectAlignedFields(grid: HTMLElement, expectedLabels: string[]) {
  const fields = Array.from(grid.querySelectorAll(':scope > .lari-form-field')) as HTMLElement[];
  const labels = fields.map((field) => field.querySelector('.ant-form-item-label')?.textContent?.replace(/\s+/g, ' ').trim());
  expect(labels).toEqual(expectedLabels);
  for (const field of fields) {
    expect(field.querySelector('.ant-form-item-label')).not.toBeNull();
    expect(field.querySelector('.ant-form-item-control')).not.toBeNull();
    expect(field).not.toHaveAttribute('style');
  }
}

function integrationsFetch(extra: { mcpServers?: unknown[] } = {}) {
  return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const method = init?.method || 'GET';
    if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
    if (method === 'GET' && url.endsWith('/api/admin/integrations/api-tools')) return jsonResponse([]);
    if (method === 'GET' && url.endsWith('/api/admin/integrations/mcp-servers')) return jsonResponse(extra.mcpServers ?? []);
    if (method === 'GET' && url.endsWith('/api/admin/secrets')) return jsonResponse(['orders-token']);
    throw new Error(`Unexpected fetch call: ${method} ${url}`);
  });
}

describe('API tool dialog layout', () => {
  async function openDialog() {
    global.fetch = integrationsFetch() as unknown as typeof fetch;
    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>,
    );
    fireEvent.click(await screen.findByRole('button', { name: /New API tool/i }));
    return screen.findByRole('dialog', { name: /New API tool/i });
  }

  it('puts the options row in one auto grid inside a framed Policy section', async () => {
    const dialog = await openDialog();

    const policy = within(dialog).getByRole('region', { name: 'Policy' });
    expect(policy).toHaveClass('lari-form-section--card');
    expect(dialog.querySelector('.integration-policy')).toBeNull();
    const grid = policy.querySelector('.lari-form-grid') as HTMLElement;
    expect(grid).toHaveClass('lari-form-grid--columns-auto');
    expectAlignedFields(grid, ['Status', 'Approval', 'Risk', 'Timeout (1 to 120 seconds)', 'Roles', 'Permissions']);
  });

  it('gives every control of the row the same control classes, including the multi-selects', async () => {
    const dialog = await openDialog();

    const risk = within(dialog).getByRole('combobox', { name: 'Tool risk' }).closest('.ant-select') as HTMLElement;
    const timeout = within(dialog).getByRole('spinbutton', { name: 'Timeout (1 to 120 seconds)' }).closest('.ant-input-number') as HTMLElement;
    const roles = within(dialog).getByRole('combobox', { name: 'Allowed roles' }).closest('.ant-select') as HTMLElement;
    const permissions = within(dialog).getByRole('combobox', { name: 'Permissions' }).closest('.ant-select') as HTMLElement;
    for (const control of [risk, timeout, roles, permissions]) {
      expect(control).toHaveClass('lari-form-control', 'lari-form-control--full-width');
    }
    expect(roles).toHaveClass('lari-multi-select');
    expect(permissions).toHaveClass('lari-multi-select');
    // The default permission is selected; jsdom has no layout, so it is read from the open list, not from a tag.
    fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: 'Permissions' }));
    expect(await screen.findByRole('option', { name: 'Use tools' })).toHaveAttribute('aria-selected', 'true');
  });

  it('associates labels, announces the hint and marks required fields', async () => {
    const dialog = await openDialog();

    const timeout = within(dialog).getByLabelText('Timeout (1 to 120 seconds)');
    expect(timeout).toHaveAttribute('aria-valuemin', '1');
    expect(timeout).toHaveAttribute('aria-valuemax', '120');

    const active = within(dialog).getByRole('switch', { name: 'Active' });
    expect(within(dialog).getByRole('group', { name: 'Status' })).toContainElement(active);
    expect(within(dialog).getByRole('switch', { name: 'Require approval' })).toBeChecked();

    const name = within(dialog).getByLabelText('Friendly name');
    expect(name).toHaveAttribute('aria-required', 'true');
    expect(name.closest('.lari-form-field')?.querySelector('.ant-form-item-required')).not.toBeNull();
  });

  it('keeps the actions in their own right-aligned group below the stated reason', async () => {
    const dialog = await openDialog();

    const footer = dialog.querySelector('.lari-form-footer') as HTMLElement;
    const reason = within(footer).getByText(/^Required: Friendly name/);
    expect(reason).toHaveClass('lari-form-footer__reason');
    const actions = footer.querySelector('.lari-form-footer__actions') as HTMLElement;
    expect(actions).toContainElement(within(footer).getByRole('button', { name: 'Cancel' }));
    expect(actions).toContainElement(within(footer).getByRole('button', { name: /Save API tool$/ }));
    expect(within(footer).getByRole('button', { name: /Save API tool$/ })).toBeDisabled();
    expect(actions).not.toContainElement(reason);
  });
});

describe('MCP server form layout', () => {
  const mcpServer = {
    id: 'mcp-1',
    tenantId: 'default',
    name: 'Filesystem MCP',
    command: 'npx',
    arguments: '-y @modelcontextprotocol/server-filesystem',
    workingDirectory: null,
    isEnabled: true,
    tools: [{
      sourceName: 'read_file',
      exposedName: 'read_file',
      description: 'Reads a file.',
      inputSchema: '{}',
      parameters: [],
      isEnabled: true,
      risk: 'ReadOnly',
      requiresApproval: false,
      requiredRoles: [],
      requiredPermissions: [],
    }],
    status: 'Ready',
    lastError: null,
    lastDiscoveredAt: null,
    createdAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z',
  };

  async function openMcpDialog(mcpServers: unknown[]) {
    global.fetch = integrationsFetch({ mcpServers }) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>,
    );
    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    return mcpServers.length === 0
      ? (fireEvent.click(await screen.findByRole('button', { name: /New MCP/i })), screen.findByRole('dialog'))
      : (fireEvent.click(await screen.findByText('Filesystem MCP')), screen.findByRole('dialog'));
  }

  it('lays out the new server form as labelled, required fields in one grid', async () => {
    const dialog = await openMcpDialog([]);

    const grid = dialog.querySelector('.lari-form-grid') as HTMLElement;
    expectAlignedFields(grid, ['Transport', 'Name', 'Command', 'Working directory (optional)', 'Arguments']);
    const name = within(dialog).getByLabelText('Name');
    expect(name).toHaveAttribute('aria-required', 'true');
    expect(within(dialog).getByLabelText('Command')).toHaveAttribute('aria-required', 'true');
    expect(within(dialog).getByLabelText('Working directory (optional)')).toBeInTheDocument();
    expect(within(dialog).getByRole('combobox', { name: 'Transport' }).closest('.ant-select'))
      .toHaveClass('lari-form-control');
  });

  it('shows the access controls of a discovered tool in the same auto grid, with usable multi-selects', async () => {
    const dialog = await openMcpDialog([mcpServer]);

    const card = dialog.querySelector('.lari-tool-card') as HTMLElement;
    expect(card.querySelector('.mcp-tool-card__access')).toBeNull();
    const grids = Array.from(card.querySelectorAll('.lari-form-grid')) as HTMLElement[];
    expect(grids[0]).toHaveClass('lari-form-grid--columns-auto');
    expectAlignedFields(grids[0], ['Status', 'Approval', 'Risk']);
    expectAlignedFields(grids[1], ['Execution', 'Activity label']);
    expectAlignedFields(grids[2], ['Roles', 'Permissions']);
    for (const name of ['Roles for read_file', 'Permissions for read_file']) {
      expect(within(card).getByRole('combobox', { name }).closest('.ant-select')).toHaveClass('lari-multi-select');
    }
    expect(within(card).getByRole('switch', { name: /approval/i })).not.toBeChecked();
  });
});

describe('Agent form layout', () => {
  async function openNewAgent() {
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) {
        return jsonResponse([{ name: 'local-echo', models: [{ id: 'echo', name: 'Echo', supportedParameters: [] }] }]);
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    }) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <AgentsTab
          agents={[] as never}
          onAgentsChange={() => undefined}
          users={[]}
          tools={[]}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>,
    );
    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));
    return screen.findByRole('dialog');
  }

  it('puts the approval switch on the label row of the risk select, in the same grid', async () => {
    const dialog = await openNewAgent();
    fireEvent.click(within(dialog).getByRole('button', { name: '3. Advanced' }));

    const risk = within(dialog).getByRole('combobox', { name: 'Risk level' });
    const approval = within(dialog).getByRole('switch', { name: 'A person must approve its actions' });
    const grid = risk.closest('.lari-form-grid') as HTMLElement;
    expect(grid).toContainElement(approval);
    expect(approval.closest('.lari-form-field--toggle')).not.toBeNull();
    expect(within(dialog).getByRole('group', { name: 'Approval' })).toContainElement(approval);
  });

  it('marks the required provider and name fields and keeps the multi-selects at a usable width', async () => {
    const dialog = await openNewAgent();

    for (const label of ['Name', 'Description', 'Provider']) {
      const control = within(dialog).getByLabelText(label);
      expect(control.closest('.lari-form-field')?.querySelector('.ant-form-item-required'), label).not.toBeNull();
    }
    const provider = within(dialog).getByLabelText('Provider').closest('.ant-select') as HTMLElement;
    expect(provider).toHaveClass('lari-form-control', 'lari-form-control--full-width');
    expect(within(dialog).getByText('Select a model provider')).toHaveClass('ant-select-placeholder');
    const multiSelect = (name: string) => expect(within(dialog).getByRole('combobox', { name }).closest('.ant-select'))
      .toHaveClass('lari-multi-select');
    multiSelect('Agent tags');
    fireEvent.click(within(dialog).getByRole('button', { name: '3. Advanced' }));
    multiSelect('Access profiles');
    const footer = dialog.querySelector('.lari-form-footer') as HTMLElement;
    expect(within(footer).getByText(/Required:.*Model provider/)).toHaveClass('lari-form-footer__reason');
  });
});

describe('Budget form layout', () => {
  it('lays the limit fields out in one grid with hints announced and required marks', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      throw new Error(`Unexpected fetch call: ${url}`);
    }) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <BudgetsTab
          budgets={[]}
          onBudgetsChange={() => undefined}
          users={[]}
          agents={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>,
    );
    fireEvent.click(await screen.findByRole('button', { name: /New budget/i }));
    const dialog = await screen.findByRole('dialog');

    const grid = dialog.querySelector('.lari-form-grid') as HTMLElement;
    const labels = Array.from(grid.querySelectorAll(':scope > .lari-form-field > .ant-form-item-row > .ant-form-item-label'))
      .map((label) => label.textContent?.replace(/\s+/g, ' ').trim());
    expect(labels).toEqual(expect.arrayContaining(['Metric', 'Period', 'Limit', 'Currency', 'Consumption alert', 'Status']));

    const limit = within(dialog).getByLabelText('Limit');
    expect(limit).toHaveAttribute('aria-required', 'true');
    expect(limit).toHaveAccessibleDescription(/Maximum/);
    const alert = within(dialog).getByLabelText('Consumption alert');
    expect(alert).toHaveAccessibleDescription('Warn at this share of the limit.');

    const footer = dialog.querySelector('.lari-form-footer') as HTMLElement;
    expect(footer.querySelector('.lari-form-footer__actions')).toContainElement(within(footer).getByRole('button', { name: /Save budget$/ }));
  });
});
