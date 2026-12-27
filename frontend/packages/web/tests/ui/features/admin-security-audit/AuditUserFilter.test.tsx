import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import SecurityAuditAdminPanel from '../../../../dist/features/admin-security-audit/SecurityAuditAdminPanel.js';
import MemoryPolicyAdminPanel from '../../../../dist/features/admin-memory-policy/MemoryPolicyAdminPanel.js';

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

const users = [
  { userId: 'u-1', tenantId: 'default', userName: 'ana', email: 'ana@example.test', displayName: 'Ana Admin', roles: [], permissions: [], authenticationProviders: [], isActive: true },
  { userId: 'u-2', tenantId: 'default', userName: 'ben', email: 'ben@example.test', displayName: 'Ben Builder', roles: [], permissions: [], authenticationProviders: [], isActive: true },
];

describe('audit user filter', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function securityFetch(auditCalls: string[], usersResponse: 'ok' | 'fail' = 'ok') {
    return vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      if (url.includes('/api/admin/users')) {
        if (usersResponse === 'fail') throw new Error('Unexpected fetch call: users');
        return jsonResponse(users);
      }
      if (url.includes('/api/admin/security-audit')) {
        auditCalls.push(url);
        return jsonResponse([]);
      }
      throw new Error(`Unexpected fetch call: ${url}`);
    });
  }

  function renderSecurity() {
    render(
      <AuthProvider>
        <SecurityAuditAdminPanel onError={() => undefined} />
      </AuthProvider>
    );
  }

  it('security audit: picking a user reloads the trail at once, without blur or Enter', async () => {
    const calls: string[] = [];
    global.fetch = securityFetch(calls) as unknown as typeof fetch;
    renderSecurity();

    await screen.findByText('Security audit trail');
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).not.toMatch(/userId=/);

    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Filter by user (optional)' }));
    fireEvent.click(await screen.findByRole('option', { name: /Ben Builder/ }));

    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatch(/userId=u-2/);
  });

  it('security audit: the user list is searchable by name, user name and e-mail', async () => {
    global.fetch = securityFetch([]) as unknown as typeof fetch;
    renderSecurity();

    const combobox = await screen.findByRole('combobox', { name: 'Filter by user (optional)' });
    fireEvent.mouseDown(combobox);
    fireEvent.change(combobox, { target: { value: 'ana@example' } });
    expect(await screen.findByRole('option', { name: /Ana Admin/ })).toBeInTheDocument();
    expect(screen.queryByRole('option', { name: /Ben Builder/ })).toBeNull();
  });

  it('security audit: an id that is not in the list can still be used', async () => {
    const calls: string[] = [];
    global.fetch = securityFetch(calls) as unknown as typeof fetch;
    renderSecurity();

    const combobox = await screen.findByRole('combobox', { name: 'Filter by user (optional)' });
    await waitFor(() => expect(calls).toHaveLength(1));
    fireEvent.mouseDown(combobox);
    fireEvent.change(combobox, { target: { value: 'deleted-user-9' } });
    fireEvent.click(await screen.findByRole('option', { name: 'Use the id "deleted-user-9"' }));

    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatch(/userId=deleted-user-9/);
  });

  it('security audit: Enter on a partial search picks the matching user', async () => {
    const calls: string[] = [];
    global.fetch = securityFetch(calls) as unknown as typeof fetch;
    renderSecurity();

    const combobox = await screen.findByRole('combobox', { name: 'Filter by user (optional)' });
    await waitFor(() => expect(calls).toHaveLength(1));

    fireEvent.mouseDown(combobox);
    fireEvent.change(combobox, { target: { value: 'ana' } });
    await screen.findByRole('option', { name: /Ana Admin/ });
    fireEvent.keyDown(combobox, { key: 'Enter', keyCode: 13, code: 'Enter' });
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatch(/userId=u-1/);
  });

  it('security audit: Enter on an id that is not in the list uses that id', async () => {
    const calls: string[] = [];
    global.fetch = securityFetch(calls) as unknown as typeof fetch;
    renderSecurity();

    const combobox = await screen.findByRole('combobox', { name: 'Filter by user (optional)' });
    await waitFor(() => expect(calls).toHaveLength(1));

    fireEvent.mouseDown(combobox);
    fireEvent.change(combobox, { target: { value: 'zed-77' } });
    await screen.findByRole('option', { name: 'Use the id "zed-77"' });
    fireEvent.keyDown(combobox, { key: 'Enter', keyCode: 13, code: 'Enter' });
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatch(/userId=zed-77/);
  });

  it('security audit: clearing the selection reloads for every user', async () => {
    const calls: string[] = [];
    global.fetch = securityFetch(calls) as unknown as typeof fetch;
    const { container } = render(
      <AuthProvider>
        <SecurityAuditAdminPanel onError={() => undefined} />
      </AuthProvider>
    );

    await waitFor(() => expect(calls).toHaveLength(1));
    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Filter by user (optional)' }));
    fireEvent.click(await screen.findByRole('option', { name: /Ana Admin/ }));
    await waitFor(() => expect(calls).toHaveLength(2));

    const clear = container.querySelector('.ant-select-clear') as HTMLElement;
    await act(async () => {
      fireEvent.mouseDown(clear);
      fireEvent.click(clear);
    });
    await waitFor(() => expect(calls).toHaveLength(3));
    expect(calls[2]).not.toMatch(/userId=/);
  });

  it('security audit: without a user list the id is typed and applies on Enter and on blur', async () => {
    const calls: string[] = [];
    global.fetch = securityFetch(calls, 'fail') as unknown as typeof fetch;
    renderSecurity();

    const input = await screen.findByPlaceholderText('User ID');
    await waitFor(() => expect(calls).toHaveLength(1));

    fireEvent.change(input, { target: { value: 'typed-1' } });
    expect(calls).toHaveLength(1);
    await act(async () => {
      fireEvent.keyDown(input, { key: 'Enter' });
    });
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatch(/userId=typed-1/);

    fireEvent.change(input, { target: { value: 'typed-2' } });
    await act(async () => {
      fireEvent.blur(input);
    });
    await waitFor(() => expect(calls).toHaveLength(3));
    expect(calls[2]).toMatch(/userId=typed-2/);
  });

  it('memory audit: picking a user reloads the trail at once', async () => {
    const auditCalls: string[] = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      if (url.includes('/api/auth/status')) return jsonResponse(authStatus);
      if (url.includes('/api/admin/users')) return jsonResponse(users);
      if (method === 'GET' && url.endsWith('/api/admin/memory-policy')) {
        return jsonResponse({ tenantId: 'default', agentId: null, isEnabled: true, retentionDays: 30, updatedAt: '2026-01-01T00:00:00Z', updatedBy: 'admin' });
      }
      if (method === 'GET' && url.endsWith('/api/admin/memory/ranking-policy')) {
        return jsonResponse({ tenantId: 'default', agentId: null, strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5, minScore: null, recencyHalfLifeHours: 0, importanceWeight: 0, enableCrossEncoderRerank: false, rerankModelId: null, autoInjectIntoContext: false, autoInjectTokenBudget: null, updatedAt: '2026-01-01T00:00:00Z', updatedBy: 'system' });
      }
      if (url.includes('/api/admin/memory-policy/audit')) {
        auditCalls.push(url);
        return jsonResponse([]);
      }
      if (url.includes('/api/admin/agents')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    }) as unknown as typeof fetch;

    render(
      <AuthProvider>
        <MemoryPolicyAdminPanel modules={[]} onNotice={() => undefined} onError={() => undefined} />
      </AuthProvider>
    );

    await screen.findByText('Organization memory policy');
    fireEvent.click(screen.getByRole('tab', { name: /Audit trail/i }));
    await waitFor(() => expect(auditCalls.length).toBeGreaterThanOrEqual(1));
    const before = auditCalls.length;

    fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Filter by user (optional)' }));
    fireEvent.click(await screen.findByRole('option', { name: /Ana Admin/ }));

    await waitFor(() => expect(auditCalls.length).toBe(before + 1));
    expect(auditCalls[auditCalls.length - 1]).toMatch(/userId=u-1/);
  });
});
