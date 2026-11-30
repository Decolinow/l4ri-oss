import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import IntegrationsAdminPanel from '../../../../dist/features/admin-integrations/IntegrationsAdminPanel.js';
import { plainToolDescription } from '../../../../dist/features/admin-integrations/ToolDescription.js';

vi.setConfig({ testTimeout: 60_000 });

function jsonResponse(body: unknown) {
  return { ok: true, json: async () => body } as Response;
}

const longDescription = [
  '## Usage',
  'Reads a file from the workspace and returns its text. '.repeat(6),
  '## Notes',
  'Paths are relative to the workspace root.',
].join('\n');

const readyServer = {
  id: 'mcp-1',
  tenantId: 'default',
  name: 'Filesystem MCP',
  command: 'npx',
  arguments: '',
  workingDirectory: null,
  isEnabled: true,
  tools: [{
    sourceName: 'read_file',
    exposedName: 'fs__read_file',
    description: longDescription,
    inputSchema: '{}',
    parameters: [{ name: 'path', description: '', type: 'string', isRequired: true, defaultValue: null }],
    isEnabled: true,
    risk: 'ReadOnly',
    requiresApproval: false,
    requiredRoles: [],
    requiredPermissions: [],
    annotation: null,
  }],
  status: 'Ready',
  lastError: null,
  lastDiscoveredAt: null,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

const apiTool = {
  id: 'tool-1',
  tenantId: 'default',
  name: 'Look up order',
  description: 'Looks up an order.',
  httpMethod: 'POST',
  endpointTemplate: 'https://api.example.com/orders/{{orderId}}',
  bodyTemplate: '{ "id": "{{orderId}}" }',
  contentType: 'application/json',
  headers: {},
  exposedName: 'look_up_order',
  authentication: { type: 'None' },
  parameters: [{ name: 'orderId', description: '', type: 'string', isRequired: true, defaultValue: null }],
  isEnabled: true,
  risk: 'ReadOnly',
  requiresApproval: false,
  requiredRoles: [],
  requiredPermissions: [],
  timeoutSeconds: 30,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
};

describe('integration dialogs', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function renderPanel() {
    global.fetch = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false, registrationEnabled: false });
      if (url.endsWith('/api/admin/integrations/api-tools')) return jsonResponse([apiTool]);
      if (url.endsWith('/api/admin/integrations/mcp-servers')) return jsonResponse([readyServer]);
      if (url.endsWith('/api/admin/secrets')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${url}`);
    }) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <IntegrationsAdminPanel onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>,
    );
  }

  it('strips Markdown heading markers from a vendor description for display', () => {
    expect(plainToolDescription('## Usage\n\n\n\nRead **a** file')).toBe('Usage\n\nRead a file');
    expect(plainToolDescription(null)).toBe('');
  });

  it('shows a discovered tool with its id as a copy chip, a clamped description, switches and one status style', async () => {
    renderPanel();
    fireEvent.click(await screen.findByRole('tab', { name: /MCP Servers/i }));
    fireEvent.click(await screen.findByText('Filesystem MCP'));
    await screen.findByText('read_file', { selector: 'strong' });

    // The id sits in the tool's header as a chip with a copy control.
    expect(screen.getByRole('button', { name: 'Copy tool id' })).toBeInTheDocument();
    expect(screen.getByText('fs__read_file', { selector: 'code' })).toBeInTheDocument();

    // Vendor Markdown never shows as symbols; a long text is clamped behind "Show more".
    expect(screen.queryByText(/##/)).not.toBeInTheDocument();
    const more = screen.getByRole('button', { name: 'Show more' });
    expect(more).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(more);
    expect(screen.getByRole('button', { name: 'Show less' })).toHaveAttribute('aria-expanded', 'true');

    // On/off settings are switches, labelled in words; the raw enum is not shown.
    expect(screen.getByRole('switch', { name: 'Require approval' })).toBeInTheDocument();
    expect(screen.getByRole('switch', { name: 'Enabled' })).toBeChecked();
    expect(screen.getByRole('switch', { name: 'Server active' })).toBeChecked();
    expect(screen.queryByText('ReadOnly')).not.toBeInTheDocument();

    // The synced state is a status tag like every other status, and the discovery action sits with the tools.
    expect(screen.getByText('Synced')).toHaveClass('lari-status-tag');
    expect(screen.queryByText('synced')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Discover tools/i })).toBeInTheDocument();
  });

  it('puts the tool id of an API tool in the dialog header and keeps the footer for the actions', async () => {
    renderPanel();
    fireEvent.click(await screen.findByText('Look up order'));

    expect(await screen.findByRole('button', { name: 'Copy tool id' })).toBeInTheDocument();
    expect(screen.getByText('look_up_order', { selector: 'code' })).toBeInTheDocument();
    expect(screen.getByRole('switch', { name: 'Active' })).toBeChecked();
    expect(screen.getByRole('switch', { name: 'Require approval' })).not.toBeChecked();
    expect(screen.getByRole('button', { name: /Run test/ })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Save API tool$/i })).toBeInTheDocument();
  });
});
