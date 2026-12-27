import React from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import PromptsAdminPanel from '../../../../dist/features/admin-prompts/PromptsAdminPanel.js';

vi.setConfig({ testTimeout: 60000 });

const jsonResponse = (body: unknown, ok = true) => ({ ok, json: async () => body }) as Response;

const returnsPrompt = {
  key: 'support.returns-reply',
  displayName: 'Returns reply',
  description: 'Tone for replies about returns.',
  content: 'Thank the customer, then explain the 30-day return window.',
  ownerModule: 'prompts',
  tags: ['support'],
  isEnabled: true,
  version: 2,
  tenantId: 'default',
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
  updatedBy: null,
  isShared: false,
};

describe('PromptsAdminPanel', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(prompts: unknown[], record: (method: string, url: string, body?: unknown) => void) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      if (url.includes('/api/auth/status')) {
        return jsonResponse({
          requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true,
          googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false,
        });
      }
      if (method === 'GET' && url.endsWith('/api/admin/prompts')) return jsonResponse(prompts);
      if ((method === 'POST' || method === 'PUT') && url.includes('/api/admin/prompts')) {
        const body = JSON.parse(String(init?.body));
        record(method, url, body);
        return jsonResponse({ ...returnsPrompt, ...body });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  it('lists the prompts of the catalog', async () => {
    global.fetch = mockFetch([returnsPrompt], () => undefined) as unknown as typeof fetch;
    render(<AuthProvider><PromptsAdminPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);

    expect(await screen.findByText('Returns reply')).toBeInTheDocument();
    expect(screen.getByText('v2')).toBeInTheDocument();
  });

  it('shows an empty state with a next step', async () => {
    global.fetch = mockFetch([], () => undefined) as unknown as typeof fetch;
    render(<AuthProvider><PromptsAdminPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);

    expect(await screen.findByText(/No prompts yet/)).toBeInTheDocument();
  });

  it('creates a prompt and names the missing fields while Save is off', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = [];
    global.fetch = mockFetch([], (method, url, body) => calls.push({ method, url, body })) as unknown as typeof fetch;
    const onNotice = vi.fn();
    render(<AuthProvider><PromptsAdminPanel onNotice={onNotice} onError={() => undefined} /></AuthProvider>);

    await waitFor(() => expect(screen.getByText(/No prompts yet/)).toBeInTheDocument());
    fireEvent.click(screen.getAllByRole('button', { name: /New prompt/i })[0]);
    expect(screen.getByText(/Required: Key, Content/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Save prompt$/i })).toBeDisabled();

    fireEvent.change(screen.getByPlaceholderText('support.returns-reply'), { target: { value: 'support.returns-reply' } });
    fireEvent.change(screen.getByRole('textbox', { name: /Content/i }), { target: { value: 'Explain the return window.' } });
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Save prompt$/i }));
    });

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].method).toBe('POST');
    expect(calls[0].body).toMatchObject({ key: 'support.returns-reply', content: 'Explain the return window.', isEnabled: true });
    expect(onNotice).toHaveBeenCalledWith('Prompt "support.returns-reply" saved.');
  });

  it('shows the status as a tag, keeps built-in prompts read only with a reason, and edits the enabled setting with a switch', async () => {
    const builtIn = { ...returnsPrompt, key: 'core.tone', displayName: 'House tone', isShared: true, isEnabled: false };
    global.fetch = mockFetch([returnsPrompt, builtIn], () => undefined) as unknown as typeof fetch;
    const { container } = render(<AuthProvider><PromptsAdminPanel onNotice={() => undefined} onError={() => undefined} /></AuthProvider>);

    // The list opens on the enabled entries; a disabled one is under "All".
    fireEvent.click(await screen.findByRole('button', { name: /^All/ }));
    await screen.findByText('House tone');
    expect(container.querySelector('.catalog-title-row')).not.toBeNull();
    expect(screen.getByText('Built-in')).toBeInTheDocument();
    expect(within(document.querySelector('.lari-dt-rows') as HTMLElement).getByText('Enabled')).toBeInTheDocument();
    expect(within(document.querySelector('.lari-dt-rows') as HTMLElement).getByText('Disabled')).toBeInTheDocument();
    const edit = screen.getByRole('button', { name: 'Edit House tone' });
    expect(edit).toHaveAttribute('aria-disabled', 'true');
    expect(edit).toHaveAccessibleDescription('Built-in prompts are shared and cannot be edited.');

    fireEvent.click(screen.getByText('Returns reply'));
    expect(await screen.findByRole('switch', { name: 'Enabled' })).toBeChecked();
    expect(screen.queryAllByRole('checkbox')).toHaveLength(0);
  });
});
