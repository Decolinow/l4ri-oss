import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const provider = {
  name: 'acme',
  models: [{ id: 'acme-1', name: 'Acme One', supportedParameters: [] }],
};

const tool = {
  name: 'search_orders',
  displayName: 'Search orders',
  ownerModule: 'orders',
  source: 'Module',
  requiredPermissions: ['lari.tools.execute'],
};

const writer = {
  id: 'a-writer',
  name: 'Writer',
  description: 'Writes product copy',
  systemPrompt: 'You write product copy.',
  executionKind: 'lari',
  chatClientName: 'acme',
  modelId: 'acme-1',
  temperature: null,
  topP: null,
  topK: null,
  maxOutputTokens: null,
  isEnabled: false,
  toolNames: ['search_orders'],
  tags: ['copy'],
  knowledgeBases: ['catalog'],
  risk: 'Write',
  requiresApproval: true,
};

describe('New agent dialog', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(saves: any[]) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      if (url.includes('/api/auth/status')) {
        return jsonResponse({ requiresBootstrap: false });
      }
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) return jsonResponse([provider]);
      if (method === 'GET' && url.endsWith('/api/admin/tools')) return jsonResponse([tool]);
      if (method === 'POST' && url.endsWith('/api/admin/agents')) {
        saves.push(JSON.parse(String(init?.body)));
        return jsonResponse({ id: 'agent-new', name: 'Copy writer' });
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab(agents: unknown[], saves: any[] = []) {
    global.fetch = mockFetch(saves) as unknown as typeof fetch;
    render(
      <AuthProvider>
        <AgentsTab
          agents={agents as never}
          onAgentsChange={() => undefined}
          tools={[tool] as never}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  async function openNewAgent() {
    fireEvent.click(await screen.findByRole('button', { name: /New agent/ }));
    return screen.findByRole('dialog');
  }

  const steps = (dialog: HTMLElement) => within(within(dialog).getByRole('navigation', { name: 'Steps' }));
  const visible = (dialog: HTMLElement, id: string) => {
    const group = dialog.querySelector(`#agent-editor-${id}`) as HTMLElement | null;
    return Boolean(group && !group.closest('[hidden]'));
  };

  /** The basics must be filled before the next step: copying an agent fills them, the name is typed. */
  async function fillBasics(dialog: HTMLElement) {
    fireEvent.change(within(dialog).getByLabelText('Name'), { target: { value: 'Copy writer' } });
    fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: 'Start from an existing agent' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Writer' }));
    await waitFor(() => expect(within(dialog).getByLabelText('Description')).toHaveValue('Writes product copy'));
  }

  it('goes through basics, tools and skills, then the advanced settings', async () => {
    renderTab([writer]);
    const dialog = await openNewAgent();

    expect(steps(dialog).getAllByRole('button').map((button) => button.textContent)).toEqual([
      '1. Basics', '2. Tools and skills', '3. Advanced',
    ]);
    expect(steps(dialog).getByRole('button', { name: '1. Basics' })).toHaveAttribute('aria-current', 'step');
    expect(visible(dialog, 'identity')).toBe(true);
    expect(visible(dialog, 'instructions')).toBe(true);
    for (const id of ['tools', 'model', 'hooks', 'knowledge', 'delegation', 'governance']) {
      expect(visible(dialog, id), id).toBe(false);
    }
    expect(within(dialog).queryByRole('button', { name: 'Back' })).toBeNull();

    // Nothing is typed yet: the step does not change.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    expect(steps(dialog).getByRole('button', { name: '1. Basics' })).toHaveAttribute('aria-current', 'step');
    await fillBasics(dialog);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    expect(steps(dialog).getByRole('button', { name: '2. Tools and skills' })).toHaveAttribute('aria-current', 'step');
    expect(visible(dialog, 'tools')).toBe(true);
    expect(visible(dialog, 'identity')).toBe(false);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Next' }));
    for (const id of ['model', 'hooks', 'knowledge', 'delegation', 'governance']) {
      expect(visible(dialog, id), id).toBe(true);
    }
    expect(visible(dialog, 'tools')).toBe(false);
    expect(within(dialog).queryByRole('button', { name: 'Next' })).toBeNull();

    fireEvent.click(within(dialog).getByRole('button', { name: 'Back' }));
    expect(visible(dialog, 'tools')).toBe(true);
  });

  it('starts from an existing agent: its settings are copied, the name stays with the person', async () => {
    const saves: any[] = [];
    renderTab([writer], saves);
    const dialog = await openNewAgent();

    fireEvent.change(within(dialog).getByLabelText('Name'), { target: { value: 'Copy writer' } });
    fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: 'Start from an existing agent' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Writer' }));

    expect(within(dialog).getByLabelText('Name')).toHaveValue('Copy writer');
    expect(within(dialog).getByLabelText('Description')).toHaveValue('Writes product copy');
    expect(within(dialog).getByLabelText('System prompt')).toHaveValue('You write product copy.');

    const save = within(dialog).getByRole('button', { name: /Save agent/ });
    await waitFor(() => expect(save).toBeEnabled());
    fireEvent.click(save);
    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0]).toMatchObject({
      name: 'Copy writer',
      chatClientName: 'acme',
      modelId: 'acme-1',
      toolNames: ['search_orders'],
      knowledgeBases: ['catalog'],
      tags: ['copy'],
      risk: 'Write',
      requiresApproval: true,
      // A new agent is active even when the one it copies was turned off.
      isEnabled: true,
    });
  });

  it('asks before a second choice replaces what the person typed', async () => {
    renderTab([writer]);
    const dialog = await openNewAgent();

    fireEvent.change(within(dialog).getByLabelText('Description'), { target: { value: 'My own words' } });
    fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: 'Start from an existing agent' }));
    fireEvent.click(await screen.findByRole('option', { name: 'Writer' }));

    const confirmDialog = await waitFor(() => {
      const found = document.querySelector('.ant-modal-confirm') as HTMLElement | null;
      if (!found) throw new Error('confirm not open yet');
      return found;
    });
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Keep what I typed' }));
    await waitFor(() => expect(within(dialog).getByLabelText('Description')).toHaveValue('My own words'));
  });

  it('names the permissions a tool group needs in words', async () => {
    renderTab([writer]);
    const dialog = await openNewAgent();
    await fillBasics(dialog);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Next' }));

    const group = await within(dialog).findByRole('group', { name: 'Orders' });
    expect(within(group).getByText('Use tools')).toBeInTheDocument();
    expect(group.textContent).not.toContain('lari.tools.execute');
  });

  it('keeps one page with a section list when an agent is edited', async () => {
    renderTab([writer]);
    // Writer is disabled: the list opens on the enabled agents.
    expect(screen.queryByText('Writer')).toBeNull();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Which agents' }));
    fireEvent.click(await screen.findByTitle('All agents'));
    fireEvent.click(await screen.findByRole('button', { name: 'Edit Writer' }));
    const dialog = await screen.findByRole('dialog');

    expect(within(dialog).queryByRole('navigation', { name: 'Steps' })).toBeNull();
    expect(within(dialog).getByRole('navigation', { name: 'Editor sections' })).toBeInTheDocument();
    expect(within(dialog).queryByRole('combobox', { name: 'Start from an existing agent' })).toBeNull();
    expect(visible(dialog, 'governance')).toBe(true);
  });
});
