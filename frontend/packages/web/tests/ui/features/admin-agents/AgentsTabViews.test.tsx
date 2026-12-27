import React from 'react';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import { AgentHierarchyTree } from '../../../../dist/features/admin-agents/AgentHierarchyTree.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { agentsViewPath, readAgentsView } from '../../../../dist/pages/AdminPage/adminNavigation.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const baseAgent = {
  description: 'Does things',
  systemPrompt: 'You help.',
  chatClientName: 'openrouter',
  modelId: 'openai/gpt-4o-mini',
  isEnabled: true,
  isShared: false,
  toolNames: [],
  knowledgeBases: [],
  tags: [],
  skillBindings: [],
};

const agents = [
  { ...baseAgent, id: 'writer', name: 'Writer', hierarchyRole: 'FirstLevel', childAgentIds: ['editor'], parentAgentIds: ['root'], delegationTargetIds: ['editor'] },
  { ...baseAgent, id: 'root', name: 'DefaultAgent', hierarchyRole: 'RootOrchestrator', childAgentIds: ['writer'], parentAgentIds: [], delegationTargetIds: ['writer'] },
  { ...baseAgent, id: 'editor', name: 'Editor', hierarchyRole: 'DelegationOnly', childAgentIds: [], parentAgentIds: ['writer'], delegationTargetIds: [] },
];

// The search box of the list appears from ten rows on.
const manyAgents = [...agents, ...Array.from({ length: 7 }, (_, i) => ({ ...baseAgent, id: `filler-${i}`, name: `Filler ${i}`, hierarchyRole: 'DelegationOnly', childAgentIds: [], parentAgentIds: [], delegationTargetIds: [] }))];

function installFetch() {
  global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString();
    const method = init?.method || 'GET';
    if (url.includes('/api/auth/status')) {
      return jsonResponse({
        requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true,
        googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false,
      });
    }
    if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) {
      return jsonResponse([{ name: 'openrouter', models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', supportedParameters: [] }] }]);
    }
    if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
    throw new Error(`Unexpected fetch call: ${method} ${url}`);
  }) as unknown as typeof fetch;
}

function renderTab(props: Partial<React.ComponentProps<typeof AgentsTab>> = {}, list: unknown[] = agents) {
  return render(
    <LariThemeProvider>
      <AuthProvider>
        <AgentsTab
          agents={list as never}
          onAgentsChange={() => undefined}
          users={[]}
          tools={[]}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
          {...props}
        />
      </AuthProvider>
    </LariThemeProvider>
  );
}

describe('AgentsTab views', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
    window.history.replaceState(null, '', '/');
  });

  it('opens on the agent list, with the number of agents on the tab, and keeps the tree on its own tab', async () => {
    installFetch();
    renderTab();

    const tablist = await screen.findByRole('tablist', { name: 'Agent views' });
    const tabs = within(tablist).getAllByRole('tab');
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Agents (3)', 'Delegation hierarchy', 'Reported problems']);
    expect(tabs[0]).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByRole('tabpanel', { name: /^Agents/ })).toBeVisible();
    expect(screen.getByRole('button', { name: /New agent/ })).toBeVisible();
    // The tree belongs to the other tab: it is not on the page until that tab is opened.
    expect(screen.queryByText('Delegation hierarchy', { selector: '.ant-card-head-title *' })).toBeNull();
  });

  it('switches to the hierarchy with the keyboard and reports the view for the address', async () => {
    installFetch();
    const onViewChange = vi.fn();
    renderTab({ onViewChange }, manyAgents);

    // The tabs are a roving tablist: the arrow keys move the focus, Enter or Space opens the focused tab.
    const agentsTab = await screen.findByRole('tab', { name: /^Agents/ });
    expect(agentsTab).toHaveAttribute('tabindex', '0');
    expect(screen.getByRole('tab', { name: /Delegation hierarchy/ })).toHaveAttribute('tabindex', '-1');
    agentsTab.focus();
    fireEvent.keyDown(agentsTab, { key: 'ArrowRight', code: 'ArrowRight' });
    fireEvent.keyDown(agentsTab, { key: 'Enter', code: 'Enter' });
    await waitFor(() => expect(onViewChange).toHaveBeenCalledWith('hierarchy'));

    expect(await screen.findByRole('tabpanel', { name: /Delegation hierarchy/ })).toBeVisible();
    expect(screen.getByRole('tab', { name: /Delegation hierarchy/ })).toHaveAttribute('aria-selected', 'true');
    // The agent list stays mounted behind it, hidden, with its state.
    const hiddenPanels = screen.getAllByRole('tabpanel', { hidden: true }).filter((panel) => panel.getAttribute('aria-hidden') === 'true');
    expect(hiddenPanels).toHaveLength(1);
    expect(hiddenPanels[0]).not.toBeVisible();
    expect(within(hiddenPanels[0]).getByLabelText('Search agents…')).toBeInTheDocument();
  });

  it('honours the view of the address', async () => {
    installFetch();
    renderTab({ view: 'hierarchy' });

    expect(await screen.findByRole('tabpanel', { name: /Delegation hierarchy/ })).toBeVisible();
    expect(screen.getByRole('tab', { name: /Delegation hierarchy/ })).toHaveAttribute('aria-selected', 'true');
    expect(await screen.findByTitle('Open Assistant')).toBeVisible();
  });

  it('keeps the search of the agent list when the hierarchy is visited and back', async () => {
    installFetch();
    renderTab({}, manyAgents);

    const search = await screen.findByLabelText('Search agents…');
    fireEvent.change(search, { target: { value: 'editor' } });
    fireEvent.click(screen.getByRole('tab', { name: /Delegation hierarchy/ }));
    await screen.findByRole('tabpanel', { name: /Delegation hierarchy/ });
    fireEvent.click(screen.getByRole('tab', { name: /^Agents/ }));

    expect(await screen.findByLabelText('Search agents…')).toHaveValue('editor');
  });

  it('a node of the tree opens that agent in the editor on the agent list', async () => {
    installFetch();
    const onViewChange = vi.fn();
    renderTab({ view: 'hierarchy', onViewChange });

    fireEvent.click(await screen.findByTitle('Open Editor'));

    expect(await screen.findByText('Edit agent')).toBeInTheDocument();
    expect(onViewChange).toHaveBeenCalledWith('agents');
  });
});

describe('AgentHierarchyTree', () => {
  const noop = () => undefined;

  it('lists the root first and every agent once', () => {
    render(<AgentHierarchyTree agents={agents as never} onSelect={noop} />);

    const titles = [...document.querySelectorAll('.agent-hierarchy-node__line')]
      .map((node) => node.textContent)
      .filter((text) => ['Assistant', 'Writer', 'Editor'].includes(text ?? ''));
    expect(titles).toEqual(['Assistant', 'Writer', 'Editor']);
    expect(screen.queryByText('No delegations yet')).toBeNull();
  });

  it('explains the empty tree when no agent delegates, and still lists the agents', () => {
    const flat = agents.map((agent) => ({ ...agent, childAgentIds: [], delegationTargetIds: [], parentAgentIds: [] }));
    const open = vi.fn();
    render(<AgentHierarchyTree agents={flat as never} onSelect={noop} onOpenAgents={open} />);

    expect(screen.getByText('No delegations yet')).toBeInTheDocument();
    expect(screen.getByText(/Choose delegation targets in an agent's editor/)).toBeInTheDocument();
    expect(screen.getByTitle('Open Writer')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Go to Agents' }));
    expect(open).toHaveBeenCalled();
  });

  it('says so when there are no agents at all', () => {
    render(<AgentHierarchyTree agents={[]} onSelect={noop} />);
    expect(screen.getByText('No agents yet')).toBeInTheDocument();
  });
});

describe('Agents view address', () => {
  afterEach(() => window.history.replaceState(null, '', '/'));

  it('reads ?view= and falls back to the agent list', () => {
    window.history.replaceState(null, '', '/admin/agents?view=hierarchy');
    expect(readAgentsView()).toBe('hierarchy');
    window.history.replaceState(null, '', '/admin/agents?view=nonsense');
    expect(readAgentsView()).toBe('agents');
    window.history.replaceState(null, '', '/admin/agents');
    expect(readAgentsView()).toBe('agents');
  });

  it('writes the plain address for the default view', () => {
    expect(agentsViewPath('agents')).toBe('/admin/agents');
    expect(agentsViewPath('hierarchy')).toBe('/admin/agents?view=hierarchy');
  });
});
