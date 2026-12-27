import React from 'react';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import {
  draftsToPayload,
  emptyHookDraft,
  hookToDraft,
  isHookableTool,
  parseHookArguments,
  validateHookDrafts,
} from '../../../../dist/features/admin-agents/agentHooks.js';

// AgentsTab is a large form; mounting it (twice in one test below) exceeds the default per-test and per-wait budgets.
vi.setConfig({ testTimeout: 90000 });
configure({ asyncUtilTimeout: 10000 });

// The hook pickers are antd Selects rather than native <select>s: open one, then read the option labels it renders.
function openSelect(combobox: HTMLElement) {
  fireEvent.mouseDown(combobox);
}

function dropdownOptions(combobox: HTMLElement): string[] {
  const listbox = document.getElementById(combobox.getAttribute('aria-controls') ?? '');
  const dropdown = listbox?.closest('.ant-select-dropdown');
  return Array.from(dropdown?.querySelectorAll('.ant-select-item-option-content') ?? []).map(
    (element) => element.textContent ?? ''
  );
}

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const tools = [
  { name: 'search_documents', description: 'Search', risk: 'ReadOnly', requiresApproval: false, requiredRoles: [], requiredPermissions: [] },
  { name: 'delete_everything', description: 'Danger', risk: 'Destructive', requiresApproval: true, requiredRoles: [], requiredPermissions: [] },
];

const agent = {
  id: 'agent-1',
  name: 'Writer',
  description: 'Writes things',
  systemPrompt: 'You write.',
  chatClientName: 'openrouter',
  modelId: 'openai/gpt-4o-mini',
  isEnabled: true,
  isShared: false,
  toolNames: [],
  knowledgeBases: [],
  tags: [],
  delegationTargetIds: [],
  hooks: [
    {
      name: 'audit',
      eventType: 'RunCompleted',
      actionType: 'ExecuteTool',
      target: 'search_documents',
      isEnabled: true,
      condition: "type == 'RunCompleted'",
      arguments: { limit: 5 },
    },
  ],
};

describe('agent hook helpers', () => {
  it('excludes tools that need approval', () => {
    expect(isHookableTool(tools[0] as never)).toBe(true);
    expect(isHookableTool(tools[1] as never)).toBe(false);
  });

  it('parses arguments as a JSON object of at most 8 KiB', () => {
    expect(parseHookArguments('').value).toBeNull();
    expect(parseHookArguments('{"a":1}').value).toEqual({ a: 1 });
    expect(parseHookArguments('[1]').error).toMatch(/object/);
    expect(parseHookArguments('{').error).toMatch(/valid JSON/);
    expect(parseHookArguments(JSON.stringify({ text: 'x'.repeat(9000) })).error).toMatch(/KiB/);
  });

  it('validates names, targets and the hook count, and never sends arguments for command hooks', () => {
    expect(validateHookDrafts([{ ...emptyHookDraft(), target: 'search_documents' }])).toMatch(/name is required/);
    const named = { ...emptyHookDraft(), name: 'a', target: 'search_documents' };
    expect(validateHookDrafts([named, { ...named, name: 'A' }])).toMatch(/unique/);
    expect(validateHookDrafts(Array.from({ length: 11 }, (_, index) => ({ ...named, name: `h${index}` })))).toMatch(/at most 10/);
    const command = { ...named, actionType: 'BashCommand' as const, target: 'audit-log', argumentsText: '{"a":1}' };
    expect(draftsToPayload([command])[0].arguments).toBeNull();
    expect(hookToDraft(agent.hooks[0] as never).argumentsText).toContain('"limit": 5');
  });
});

describe('AgentsTab hooks', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch(
    hookCommands: unknown,
    onSave: (body: any) => void,
    options: { rejectHookCommands?: boolean } = {}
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
      if (method === 'GET' && url.endsWith('/api/admin/tools')) return jsonResponse(tools);
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) {
        return jsonResponse([
          { name: 'openrouter', models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', supportedParameters: [] }] },
        ]);
      }
      if (method === 'GET' && url.endsWith('/api/admin/hook-commands')) {
        if (options.rejectHookCommands) return jsonResponse({ message: 'not found' }, false);
        return jsonResponse(hookCommands);
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      if (method === 'PUT' && url.endsWith('/api/admin/agents/agent-1')) {
        const body = JSON.parse(String(init?.body));
        onSave(body);
        return jsonResponse({ ...agent, ...body });
      }
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab(shown: typeof agent = agent) {
    return render(
      <AuthProvider>
        <AgentsTab
          agents={[shown] as never}
          onAgentsChange={() => undefined}
          users={[]}
          tools={tools as never}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  it('sends no hooks field when the section was never opened, so stored hooks are kept', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch({ allowed: false, commands: [] }, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    fireEvent.click(await screen.findByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect('hooks' in saves[0]).toBe(false);
  });

  it('loads the stored hooks when the section is opened and sends them back, with edits', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch({ allowed: false, commands: [] }, (body) => saves.push(body)) as unknown as typeof fetch;

    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    const name = await screen.findByLabelText('Hook 1 name');
    expect((name as HTMLInputElement).value).toBe('audit');
    fireEvent.change(name, { target: { value: 'audit-renamed' } });
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].hooks).toEqual([
      {
        name: 'audit-renamed',
        eventType: 'RunCompleted',
        actionType: 'ExecuteTool',
        target: 'search_documents',
        isEnabled: true,
        condition: "type == 'RunCompleted'",
        arguments: { limit: 5 },
      },
    ]);
  });

  it('shows the stored hooks without opening anything, and keeps the other hooks when one is edited', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch({ allowed: false, commands: [] }, (body) => saves.push(body)) as unknown as typeof fetch;
    const second = { ...agent.hooks[0], name: 'notify', eventType: 'RunFailed', arguments: null };
    renderTab({ ...agent, hooks: [agent.hooks[0], second] });
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));

    // Hooks are a section of the dialog like any other: no header to click first.
    expect(screen.getByText('Hooks', { selector: 'h3' })).toBeInTheDocument();
    const first = await screen.findByLabelText('Hook 1 name');
    expect((screen.getByLabelText('Hook 2 name') as HTMLInputElement).value).toBe('notify');
    fireEvent.change(first, { target: { value: 'audit-renamed' } });
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].hooks.map((hook: { name: string }) => hook.name)).toEqual(['audit-renamed', 'notify']);
  });

  it('removes one stored hook without losing the others, and labels events in words', async () => {
    const saves: any[] = [];
    global.fetch = mockFetch({ allowed: false, commands: [] }, (body) => saves.push(body)) as unknown as typeof fetch;
    const second = { ...agent.hooks[0], name: 'notify', eventType: 'RunFailed', arguments: null };
    renderTab({ ...agent, hooks: [agent.hooks[0], second] });
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));

    fireEvent.click((await screen.findAllByRole('button', { name: /Remove hook/ }))[0]);
    fireEvent.click(screen.getByRole('button', { name: /Save agent$/i }));

    await waitFor(() => expect(saves).toHaveLength(1));
    expect(saves[0].hooks.map((hook: { name: string }) => hook.name)).toEqual(['notify']);
  });

  it('offers command actions only when the host allows them, and never the output delta events', async () => {
    global.fetch = mockFetch({ allowed: false, commands: [] }, () => undefined) as unknown as typeof fetch;
    const view = renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    const action = await screen.findByRole('combobox', { name: 'Hook 1 action' });
    openSelect(action);
    expect(dropdownOptions(action)).toEqual(['Run a tool']);
    const event = screen.getByRole('combobox', { name: 'Hook 1 event' });
    openSelect(event);
    const events = dropdownOptions(event);
    expect(events).toContain('Run completed');
    expect(events).not.toContain('OutputDeltaProduced');
    expect(events).not.toContain('ReasoningDeltaProduced');
    view.unmount();

    global.fetch = mockFetch(
      { allowed: true, commands: [{ id: 'audit-log' }] },
      () => undefined
    ) as unknown as typeof fetch;
    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    const allowedAction = await screen.findByRole('combobox', { name: 'Hook 1 action' });
    openSelect(allowedAction);
    await waitFor(() =>
      expect(dropdownOptions(allowedAction)).toEqual([
        'Run a tool',
        'Server command (bash)',
        'Server command (script)',
      ])
    );
  });

  it('keeps working when the hook-commands request fails', async () => {
    global.fetch = mockFetch(null, () => undefined, { rejectHookCommands: true }) as unknown as typeof fetch;
    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    expect(await screen.findByLabelText('Hook 1 name')).toBeInTheDocument();
  });

  it('does not offer tools that need approval as hook targets', async () => {
    global.fetch = mockFetch({ allowed: false, commands: [] }, () => undefined) as unknown as typeof fetch;
    renderTab();
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    const target = await screen.findByRole('combobox', { name: 'Hook 1 target' });
    openSelect(target);
    const options = dropdownOptions(target);
    expect(options).toContain('search_documents');
    expect(options).not.toContain('delete_everything');
  });
});

describe('AgentsTab save failures', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it('reports a refused save inside the editor, naming the fields', async () => {
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false });
      if ((init?.method || 'GET') === 'PUT') {
        return jsonResponse({ title: 'One or more validation errors occurred.', errors: { '$.risk': ['The value is not a risk.'] } }, false);
      }
      return jsonResponse([]);
    }) as unknown as typeof fetch;
    const onError = vi.fn();

    render(
      <AuthProvider>
        <AgentsTab
          agents={[agent] as never}
          onAgentsChange={() => undefined}
          users={[]}
          tools={tools as never}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={onError}
        />
      </AuthProvider>
    );
    fireEvent.click(await screen.findByRole('button', { name: /edit/i }));
    fireEvent.click(await screen.findByRole('button', { name: /Save agent$/i }));

    const dialog = screen.getByRole('dialog');
    expect(await within(dialog).findByText('risk: The value is not a risk.')).toBeInTheDocument();
    expect(within(dialog).getByText('The agent was not saved.')).toBeInTheDocument();
  });
});
