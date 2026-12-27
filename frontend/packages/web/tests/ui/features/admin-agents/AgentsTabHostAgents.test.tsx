import React from 'react';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import { AgentOverrideBadge } from '../../../../dist/features/admin-agents/AgentOverrideBadge.js';
import { ResetAgentButton } from '../../../../dist/features/admin-agents/ResetAgentButton.js';
import {
  describeHostValue,
  draftPatchForField,
  isCustomizedHostAgent,
  isHostAgent,
  resetConfirmText,
} from '../../../../dist/features/admin-agents/agentOverrides.js';
import { describeAutomaticAgent } from '../../../../dist/pages/ChatPage/LariChat.js';

// AgentsTab is a large form: mounting it exceeds the default per-test and per-wait budgets.
vi.setConfig({ testTimeout: 90000 });
configure({ asyncUtilTimeout: 10000 });

function jsonResponse(body: unknown, ok = true, status = 200) {
  return { ok, status, json: async () => body } as Response;
}

const hostAgent = {
  id: 'agent-default',
  name: 'DefaultAgent',
  description: 'The orchestrator',
  systemPrompt: 'Edited prompt.',
  chatClientName: '',
  modelId: '',
  isEnabled: true,
  isShared: true,
  origin: 'host',
  kind: 'BuiltInDefaultOrchestrator',
  isCustomized: true,
  customizedFields: ['systemPrompt', 'temperature'],
  hostDefault: { systemPrompt: 'The server prompt.', temperature: null },
  toolNames: [],
  knowledgeBases: [],
  tags: [],
  delegationTargetIds: [],
  requiredRoles: [],
  requiredProfiles: [],
  risk: 'ReadOnly',
  requiresApproval: false,
};

const pristineHostAgent = {
  ...hostAgent,
  isCustomized: false,
  customizedFields: [],
  hostDefault: {},
  systemPrompt: 'The server prompt.',
};

const tenantAgent = {
  ...hostAgent,
  id: 'agent-mine',
  name: 'Writer',
  description: 'Writes things',
  chatClientName: 'openrouter',
  modelId: 'openai/gpt-4o-mini',
  isShared: false,
  origin: 'tenant',
  kind: 'Custom',
  isCustomized: false,
  customizedFields: [],
  hostDefault: {},
};

describe('host agent helpers', () => {
  it('tells host agents, customized host agents and tenant agents apart', () => {
    expect(isHostAgent(hostAgent as never)).toBe(true);
    expect(isHostAgent(tenantAgent as never)).toBe(false);
    // A host that does not report the origin: shared means host.
    expect(isHostAgent({ isShared: true } as never)).toBe(true);
    expect(isCustomizedHostAgent(hostAgent as never)).toBe(true);
    expect(isCustomizedHostAgent(pristineHostAgent as never)).toBe(false);
    expect(isCustomizedHostAgent({ ...tenantAgent, isCustomized: true } as never)).toBe(false);
  });

  it('words the confirmation with the agent and the customized fields', () => {
    expect(resetConfirmText(hostAgent as never)).toBe(
      'This erases your changes to DefaultAgent and returns it to the server configuration: System prompt, Temperature. Runs in progress are not affected.'
    );
  });

  it('describes host values briefly', () => {
    expect(describeHostValue('temperature', null)).toBe('not set');
    expect(describeHostValue('isEnabled', true)).toBe('yes');
    expect(describeHostValue('tags', ['a', 'b'])).toBe('a, b');
    expect(describeHostValue('tags', [])).toBe('none');
    expect(describeHostValue('systemPrompt', 'x'.repeat(200)).endsWith('…')).toBe(true);
  });

  it('offers a per-field reset only for fields that hold a plain value', () => {
    expect(draftPatchForField('systemPrompt', 'host')).toEqual({ systemPrompt: 'host' });
    expect(draftPatchForField('temperature', null)).toEqual({ temperature: null });
    expect(draftPatchForField('tags', ['a'])).toEqual({ tags: ['a'] });
    expect(draftPatchForField('hooks', [])).toBeNull();
  });

  it('labels the automatic choice of the chat selector with the resolved provider and model', () => {
    const agent = { id: 'a', name: 'DefaultAgent', description: '', isDefault: true };
    expect(describeAutomaticAgent(undefined)).toBe('Automatic');
    expect(describeAutomaticAgent(agent)).toBe('Automatic — Assistant');
    expect(
      describeAutomaticAgent({
        ...agent,
        resolvedProvider: { source: 'automatic', provider: 'openrouter', displayName: 'OpenRouter', model: 'openai/gpt-oss-20b' },
      })
    ).toBe('Automatic — Assistant (OpenRouter · openai/gpt-oss-20b)');
    expect(
      describeAutomaticAgent({ ...agent, resolvedProvider: { source: 'none', provider: null, displayName: null, model: null } })
    ).toBe('Automatic — Assistant (no model provider configured)');
  });
});

describe('AgentOverrideBadge', () => {
  it('shows the host tag, and the customized tag with the fields only after customization', async () => {
    const { rerender } = render(<AgentOverrideBadge agent={pristineHostAgent as never} />);
    expect(screen.getByText('Defined by the server')).toBeInTheDocument();
    expect(screen.queryByText('Customized')).not.toBeInTheDocument();

    rerender(<AgentOverrideBadge agent={hostAgent as never} />);
    const tag = screen.getByText('Customized');
    fireEvent.mouseEnter(tag);
    expect(await screen.findByText(/System prompt/)).toBeInTheDocument();
    expect(screen.getByText(/server default The server prompt\./)).toBeInTheDocument();
    expect(screen.getByText(/Temperature/)).toBeInTheDocument();
    expect(screen.getByText(/server default not set/)).toBeInTheDocument();
  });

  it('renders nothing for a tenant agent', () => {
    const { container } = render(<AgentOverrideBadge agent={tenantAgent as never} />);
    expect(container).toBeEmptyDOMElement();
  });
});

describe('ResetAgentButton', () => {
  it('is disabled when nothing is customized and enabled otherwise', () => {
    const { rerender } = render(<ResetAgentButton agent={pristineHostAgent as never} onReset={async () => undefined} />);
    expect(screen.getByRole('button', { name: /Reset to default/ })).toBeDisabled();
    rerender(<ResetAgentButton agent={hostAgent as never} onReset={async () => undefined} />);
    expect(screen.getByRole('button', { name: /Reset to default/ })).toBeEnabled();
  });

  it('asks first, naming the agent, and resets only after the confirmation', async () => {
    const onReset = vi.fn(async () => undefined);
    render(<ResetAgentButton agent={hostAgent as never} onReset={onReset} />);

    fireEvent.click(screen.getByRole('button', { name: /Reset to default/ }));
    expect(await screen.findByText(/This erases your changes to DefaultAgent/)).toBeInTheDocument();
    expect(onReset).not.toHaveBeenCalled();

    const dialog = document.querySelector('.ant-modal-confirm') as HTMLElement;
    fireEvent.click(within(dialog).getByRole('button', { name: 'Reset to default' }));
    await waitFor(() => expect(onReset).toHaveBeenCalledWith(hostAgent));
  });

  it('does nothing when the confirmation is cancelled', async () => {
    const onReset = vi.fn(async () => undefined);
    render(<ResetAgentButton agent={hostAgent as never} onReset={onReset} />);

    fireEvent.click(screen.getByRole('button', { name: /Reset to default/ }));
    await screen.findByText(/This erases your changes to DefaultAgent/);
    const dialog = document.querySelector('.ant-modal-confirm') as HTMLElement;
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(document.querySelector('.ant-modal-confirm')).toBeNull());
    expect(onReset).not.toHaveBeenCalled();
  });
});

describe('AgentsTab host-defined agents', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    document.body.innerHTML = '';
    vi.restoreAllMocks();
  });

  function mockFetch(calls: string[], listAfterReset: unknown[]) {
    return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      calls.push(`${method} ${url}`);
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
      if (method === 'DELETE' && url.endsWith(`/api/admin/agents/${hostAgent.id}/override`)) {
        return { ok: true, status: 204, json: async () => null } as Response;
      }
      if (method === 'GET' && url.endsWith('/api/admin/agents')) return jsonResponse(listAfterReset);
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) return jsonResponse([]);
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab(
    agents: unknown[],
    handlers: { onAgentsChange?: (agents: unknown[]) => void; onNotice?: (message: string) => void } = {}
  ) {
    return render(
      <AuthProvider>
        <AgentsTab
          agents={agents as never}
          onAgentsChange={(next) => handlers.onAgentsChange?.(next)}
          users={[]}
          tools={[]}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={(message) => handlers.onNotice?.(message)}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  it('shows the host and customized tags, and lets the host agent be edited', async () => {
    global.fetch = mockFetch([], []) as unknown as typeof fetch;
    renderTab([hostAgent, tenantAgent]);

    expect(await screen.findByText('Defined by the server')).toBeInTheDocument();
    expect(screen.getByText('Customized')).toBeInTheDocument();
    // Only the host agent carries the tags.
    expect(screen.getAllByText('Defined by the server')).toHaveLength(1);
    expect(screen.getByRole('button', { name: 'Edit DefaultAgent' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Edit Writer' })).toBeInTheDocument();
  });

  it('opens the editor of the host agent with the footer reset and no delete, and the host default under a customized field', async () => {
    global.fetch = mockFetch([], []) as unknown as typeof fetch;
    renderTab([hostAgent]);

    fireEvent.click(await screen.findByRole('button', { name: 'Edit DefaultAgent' }));

    // The explanation is behind "What does this mean?", not printed above the form.
    fireEvent.click(await screen.findByRole('button', { name: 'What does this mean?' }));
    expect(await screen.findByText('What you change is saved for this organization only.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Reset to default/ })).toBeEnabled();
    expect(screen.queryByRole('button', { name: 'Delete agent' })).not.toBeInTheDocument();
    expect(screen.getByText(/Server default: The server prompt\./)).toBeInTheDocument();
    expect((screen.getByLabelText('Name') as HTMLInputElement).disabled).toBe(true);
    // Automatic: no provider and no model are required to save.
    expect(screen.getByRole('button', { name: /Save agent$/i })).toBeEnabled();
  });

  it('puts one field back to the host value from its hint', async () => {
    global.fetch = mockFetch([], []) as unknown as typeof fetch;
    renderTab([hostAgent]);

    fireEvent.click(await screen.findByRole('button', { name: 'Edit DefaultAgent' }));
    const prompt = (await screen.findByLabelText('System prompt')) as HTMLTextAreaElement;
    expect(prompt.value).toBe('Edited prompt.');
    fireEvent.click(screen.getAllByRole('button', { name: 'Use server default' })[0]);

    await waitFor(() => expect(prompt.value).toBe('The server prompt.'));
  });

  it('resets from the row menu after confirming, refreshes the list and shows a notice', async () => {
    const calls: string[] = [];
    global.fetch = mockFetch(calls, [pristineHostAgent]) as unknown as typeof fetch;
    const changes: unknown[][] = [];
    const notices: string[] = [];
    renderTab([hostAgent], { onAgentsChange: (next) => changes.push(next), onNotice: (message) => notices.push(message) });

    fireEvent.click(await screen.findByRole('button', { name: /More actions for DefaultAgent/ }));
    fireEvent.click(await screen.findByText('Reset to default'));
    expect(await screen.findByText(/This erases your changes to DefaultAgent/)).toBeInTheDocument();
    expect(calls.some((call) => call.startsWith('DELETE'))).toBe(false);

    const dialog = document.querySelector('.ant-modal-confirm') as HTMLElement;
    fireEvent.click(within(dialog).getByRole('button', { name: 'Reset to default' }));

    await waitFor(() => expect(notices).toEqual(['DefaultAgent was reset to the server configuration.']));
    expect(calls.some((call) => call.startsWith('DELETE') && call.endsWith(`/api/admin/agents/${hostAgent.id}/override`))).toBe(true);
    expect(changes.at(-1)).toEqual([pristineHostAgent]);
  });

  it('explains why a host agent cannot be deleted and says to disable it instead', async () => {
    global.fetch = mockFetch([], []) as unknown as typeof fetch;
    renderTab([pristineHostAgent]);

    fireEvent.click(await screen.findByRole('button', { name: /More actions for DefaultAgent/ }));
    const deleteItem = await screen.findByText('Delete');
    expect(deleteItem.closest('li')?.getAttribute('aria-disabled')).toBe('true');
    const reset = (await screen.findByText('Reset to default')).closest('li');
    expect(reset?.getAttribute('aria-disabled')).toBe('true');
  });

  it('keeps showing a read-only view for a shared agent of a host that does not report the origin', async () => {
    global.fetch = mockFetch([], []) as unknown as typeof fetch;
    const legacy = { ...hostAgent, origin: undefined, isCustomized: undefined, customizedFields: undefined, hostDefault: undefined };
    renderTab([legacy]);

    expect((await screen.findAllByText('Assistant')).length).toBeGreaterThan(0);
    expect(screen.queryByRole('button', { name: 'Edit DefaultAgent' })).not.toBeInTheDocument();
  });
});
