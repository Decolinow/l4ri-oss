import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentTestDialog } from '../../../../dist/features/admin-agents/AgentTestDialog.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { canOpenAdminTab, firstOpenableAdminTab } from '../../../../dist/features/admin/adminPermissions.js';

const agent = { id: 'writer', name: 'Writer', isEnabled: true };

afterEach(() => { vi.restoreAllMocks(); });

describe('testing a draft', () => {
  it('keeps the draft on the server and runs that version, saving nothing', async () => {
    const calls: Array<{ url: string; method: string; body: unknown }> = [];
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      calls.push({ url, method: init?.method ?? 'GET', body: init?.body ? JSON.parse(String(init.body)) : undefined });
      const body = url.endsWith('/draft-test') ? { versionId: 'v-draft' } : url.endsWith('/api/lari/runs') ? { runId: 'r1' } : [];
      return { ok: true, json: async () => body } as Response;
    }) as unknown as typeof fetch;

    render(
      <LariThemeProvider>
        <AuthProvider>
          <AgentTestDialog inline agent={agent as never} draft={() => ({ systemPrompt: 'New.' })} onClose={() => undefined} />
        </AuthProvider>
      </LariThemeProvider>,
    );
    fireEvent.change(screen.getByLabelText('Test message'), { target: { value: 'hi' } });
    fireEvent.click(screen.getByRole('button', { name: /Send/ }));

    await waitFor(() => expect(calls.some((call) => call.url.endsWith('/api/lari/runs'))).toBe(true));
    expect(calls.find((call) => call.url.endsWith('/draft-test'))?.body).toEqual({ systemPrompt: 'New.' });
    expect(calls.find((call) => call.url.endsWith('/api/lari/runs'))?.body).toEqual({ agentId: 'writer', input: 'hi', draftVersionId: 'v-draft' });
    expect(calls.some((call) => call.method === 'PUT')).toBe(false);
  });
});

describe('who manages agents', () => {
  it('opens memory, collections and access profiles, and still lands on the agents', () => {
    const permissions = ['lari.agents.manage'];
    for (const tab of ['memory', 'rag', 'access-profiles']) expect(canOpenAdminTab(tab, [], permissions)).toBe(true);
    expect(canOpenAdminTab('users', [], permissions)).toBe(false);
    expect(firstOpenableAdminTab([], permissions)).toBe('agents');
  });
});
