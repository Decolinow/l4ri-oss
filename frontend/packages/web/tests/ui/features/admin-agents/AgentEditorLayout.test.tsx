import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import { AgentNameList } from '../../../../dist/features/admin-agents/AgentNameList.js';
import { AgentEditorSummary } from '../../../../dist/features/admin-agents/AgentEditorSummary.js';
import { AgentChoiceField } from '../../../../dist/features/admin-agents/AgentChoiceField.js';
import { SharedAgentView } from '../../../../dist/features/admin-agents/SharedAgentView.js';
import {
  buildAgentEditorSummary,
  delegationSentence,
  summarizeNames,
  summaryLine,
} from '../../../../dist/features/admin-agents/agentEditorModel.js';
import { describeHostValue } from '../../../../dist/features/admin-agents/agentOverrides.js';

// AgentsTab is a large form: mounting it exceeds the default per-test and per-wait budgets.
vi.setConfig({ testTimeout: 90000 });
configure({ asyncUtilTimeout: 10000 });

const names = (count: number) => Array.from({ length: count }, (_, index) => `lari-sample-target-agent-${index + 1}`);

const hostModel = (targets: string[], parents: string[] = []) => ({
  origin: 'host' as const,
  heading: 'Defined by the server',
  customized: true,
  roleLabel: 'Root orchestrator',
  routeText: parents.length ? `delegated by ${parents.length} agents` : 'first-level route',
  parents,
  targets,
  help: ['The server sets this agent\u2019s defaults.', 'Reset to default erases your changes.'],
});

describe('summary model', () => {
  it('words the one-line summary with a count and never the names', () => {
    expect(summaryLine(hostModel(names(60)))).toBe(
      'Defined by the server, customized for this organization · Root orchestrator · first-level route · can delegate to 60 agents'
    );
    expect(summaryLine(hostModel(names(1)))).toContain('can delegate to 1 agent');
    expect(summaryLine(hostModel([]))).toContain('delegates to no agent');
    expect(delegationSentence(2)).toBe('can delegate to 2 agents');
  });

  it('shortens a long list inside a sentence', () => {
    expect(summarizeNames(['a', 'b'])).toBe('a, b');
    expect(summarizeNames(['a', 'b', 'c', 'd', 'e'], 3)).toBe('a, b, c and 2 more');
  });

  it('keeps a long host default readable in the field hint', () => {
    const tools = Array.from({ length: 40 }, (_, index) => `lari.demo.tool_number_${index}`);
    const text = describeHostValue('toolNames', tools);
    expect(text.length).toBeLessThan(120);
    expect(text).toMatch(/ and \d+ more$/);
    expect(describeHostValue('tags', ['a', 'b'])).toBe('a, b');
  });

  it('builds the summary of a host agent, a plain agent and a new agent', () => {
    const agents = [
      { id: 'root', name: 'DefaultAgent', kind: 'BuiltInDefaultOrchestrator', hierarchyRole: 'RootOrchestrator', origin: 'host', isShared: true, isCustomized: false, childAgentIds: ['a', 'b'], parentAgentIds: [] },
      { id: 'a', name: 'Alpha', parentAgentIds: ['root'], childAgentIds: [] },
      { id: 'b', name: 'Beta', parentAgentIds: ['root'], childAgentIds: [] },
    ] as never[];
    const host = buildAgentEditorSummary(agents[0], agents, true);
    expect(host).toMatchObject({ origin: 'host', heading: 'Defined by the server', targets: ['Alpha', 'Beta'], routeText: 'first-level route' });
    const plain = buildAgentEditorSummary(agents[1], agents, false);
    expect(plain).toMatchObject({ origin: 'tenant', parents: ['DefaultAgent'], routeText: 'delegated by 1 agent' });
    const fresh = buildAgentEditorSummary(null, agents, false);
    expect(fresh).toMatchObject({ origin: 'new', heading: 'New agent', targets: [] });
  });
});

describe('AgentNameList', () => {
  it('says "None" for no names', () => {
    render(<AgentNameList items={[]} noun="delegation targets" />);
    expect(screen.getByText('None')).toBeInTheDocument();
  });

  it('shows one name as a single chip with no search and no "more"', () => {
    render(<AgentNameList items={['Writer']} noun="delegation targets" />);
    expect(screen.getByText('Writer')).toBeInTheDocument();
    expect(screen.queryByRole('button')).toBeNull();
    expect(screen.queryByRole('textbox')).toBeNull();
  });

  it('shows the first few of sixty and "+N more", then a searchable list capped in height', () => {
    render(<AgentNameList items={names(60)} noun="delegation targets" />);
    expect(screen.getAllByRole('listitem').filter((item) => item.querySelector('.ant-tag'))).toHaveLength(8);
    fireEvent.click(screen.getByRole('button', { name: '+52 more' }));

    const search = screen.getByRole('textbox', { name: 'Search delegation targets' });
    expect(screen.getByText('60 delegation targets')).toBeInTheDocument();
    const scroller = document.querySelector('.agent-name-list__scroll') as HTMLElement;
    expect(scroller).not.toBeNull();
    expect(within(scroller).getAllByRole('listitem')).toHaveLength(60);

    fireEvent.change(search, { target: { value: 'agent-7' } });
    expect(screen.getByText('1 of 60')).toBeInTheDocument();
    expect(within(scroller).getAllByRole('listitem')).toHaveLength(1);

    fireEvent.change(search, { target: { value: 'no such agent' } });
    expect(screen.getByText(/No delegation targets match/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Show fewer' }));
    expect(screen.getByRole('button', { name: '+52 more' })).toBeInTheDocument();
  });

  it('caps the scrolling list in the stylesheet', () => {
    const css = fs.readFileSync(path.resolve(process.cwd(), 'src/features/admin-agents/agentEditor.css'), 'utf8');
    expect(css).toMatch(/\.agent-name-list__scroll\s*\{[^}]*max-height:/);
    expect(css).toMatch(/\.agent-name-list__scroll\s*\{[^}]*overflow-y:\s*auto/);
  });
});

describe('AgentEditorSummary', () => {
  it('with 0 targets has no delegation disclosure', () => {
    render(<AgentEditorSummary model={hostModel([])} />);
    expect(screen.getByText(/delegates to no agent/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Show delegation targets/ })).toBeNull();
    expect(screen.getByRole('button', { name: 'What does this mean?' })).toBeInTheDocument();
  });

  it('with 1 target keeps the name out of the line until it is asked for', () => {
    render(<AgentEditorSummary model={hostModel(['Writer'])} />);
    expect(screen.getByText(/can delegate to 1 agent/)).toBeInTheDocument();
    expect(screen.queryByText('Writer')).toBeNull();
    const toggle = screen.getByRole('button', { name: /Show delegation targets/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByText('Writer')).toBeInTheDocument();
  });

  it('with 60 targets shows a count, no names, and a searchable list on demand', () => {
    const { container } = render(<AgentEditorSummary model={hostModel(names(60))} />);
    const summary = container.querySelector('.agent-editor__summary') as HTMLElement;
    expect(summary.textContent).toContain('can delegate to 60 agents');
    expect(summary.textContent).not.toContain('lari-sample-target-agent-1');
    expect(within(summary).getByRole('button', { name: /Show delegation targets/ }).textContent).toContain('60');

    fireEvent.click(within(summary).getByRole('button', { name: /Show delegation targets/ }));
    const search = within(summary).getByRole('textbox', { name: 'Search delegation targets' });
    fireEvent.change(search, { target: { value: 'agent-60' } });
    expect(within(summary).getByText('1 of 60')).toBeInTheDocument();
  });

  it('keeps the explanation short and behind "What does this mean?"', () => {
    const { container } = render(<AgentEditorSummary model={hostModel(names(3))} />);
    expect(screen.queryByText('Reset to default erases your changes.')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'What does this mean?' }));
    expect(screen.getByText('Reset to default erases your changes.')).toBeInTheDocument();
    for (const line of Array.from(container.querySelectorAll('.agent-editor__summary-help li'))) {
      expect((line.textContent ?? '').length).toBeLessThanOrEqual(80);
    }
  });
});

describe('AgentChoiceField', () => {
  it('counts the selection and lists it under the control when asked to', () => {
    render(
      <AgentChoiceField
        label="Delegation targets"
        ariaLabel="Delegation targets"
        values={names(60)}
        selected={names(12)}
        onChange={() => undefined}
        showCount
        reviewSelected
      />
    );
    expect(screen.getByText('12 of 60 selected.')).toBeInTheDocument();
    expect(screen.getByRole('combobox', { name: 'Delegation targets' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '+4 more' })).toBeInTheDocument();
  });
});

describe('SharedAgentView', () => {
  it('lists long name sets as chips, not as one paragraph', () => {
    const targets = names(30).map((name, index) => ({ id: `t${index}`, name }));
    const agent = {
      id: 'shared', name: 'Shared', description: 'd', systemPrompt: 'p', isShared: true, isEnabled: true, risk: 'ReadOnly', requiresApproval: false,
      toolNames: [], knowledgeBases: [], tags: [], requiredRoles: [], delegationTargetIds: targets.map((target) => target.id), parentAgentIds: [],
    };
    const { container } = render(<SharedAgentView agent={agent as never} agents={targets as never[]} />);
    expect(container.textContent).not.toContain(`${targets[0].name}, ${targets[1].name}`);
    expect(screen.getByRole('button', { name: '+22 more' })).toBeInTheDocument();
  });
});

function jsonResponse(body: unknown, ok = true, status = 200) {
  return { ok, status, json: async () => body } as Response;
}

describe('agent editor dialog', () => {
  const originalFetch = global.fetch;
  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    document.body.innerHTML = '';
    vi.restoreAllMocks();
  });

  const base = {
    versionId: 'v1', systemPrompt: 'You help.', isEnabled: true, isShared: false, toolNames: [] as string[], knowledgeBases: [], tags: [],
    delegationTargetIds: [] as string[], requiredRoles: [], requiredProfiles: [], risk: 'ReadOnly', requiresApproval: false,
  };
  const targets = names(60).map((name, index) => ({
    ...base, id: `t${index}`, name, description: 'Fake target.', chatClientName: 'openrouter', modelId: 'openai/gpt-4o-mini',
    origin: 'tenant', kind: 'Custom', parentAgentIds: ['root'], childAgentIds: [],
  }));
  const root = {
    ...base, id: 'root', name: 'DefaultAgent', description: 'Routes every request.', chatClientName: '', modelId: '', isShared: true,
    origin: 'host', kind: 'BuiltInDefaultOrchestrator', hierarchyRole: 'RootOrchestrator', isCustomized: false, customizedFields: [], hostDefault: {},
    delegationTargetIds: targets.map((target) => target.id), childAgentIds: targets.map((target) => target.id), parentAgentIds: [],
  };
  const writer = {
    ...base, id: 'writer', name: 'Writer', description: 'Writes things', chatClientName: 'openrouter', modelId: 'openai/gpt-4o-mini',
    origin: 'tenant', kind: 'Custom', parentAgentIds: [], childAgentIds: [],
  };

  // The list is sorted by name, so among sixty agents Writer is past the first page: search for it.
  async function openWriter() {
    fireEvent.change(await screen.findByRole('searchbox', { name: 'Search agents…' }), { target: { value: 'Writer' } });
    fireEvent.click(await screen.findByRole('button', { name: 'Edit Writer' }));
  }

  function renderTab(agents: unknown[]) {
    global.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method || 'GET';
      if (url.includes('/api/auth/status')) {
        return jsonResponse({ requiresBootstrap: false, registrationEnabled: false, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, googleConfigured: false, gitHubConfigured: false });
      }
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) {
        return jsonResponse([{ name: 'openrouter', models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', supportedParameters: [] }] }]);
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    }) as unknown as typeof fetch;
    return render(
      <AuthProvider>
        <AgentsTab
          agents={agents as never}
          onAgentsChange={() => undefined}
          tools={[]}
          onToolsChange={() => undefined}
          modules={[]}
          ragCollections={[]}
          onNotice={() => undefined}
          onError={() => undefined}
        />
      </AuthProvider>
    );
  }

  it('summarizes a host agent with 60 targets in one line and keeps the form on screen', async () => {
    renderTab([root, writer, ...targets]);
    fireEvent.click(await screen.findByRole('button', { name: 'Edit DefaultAgent' }));
    const dialog = await screen.findByRole('dialog');

    const summary = dialog.querySelector('.agent-editor__summary') as HTMLElement;
    expect(summary.textContent).toContain('Defined by the server');
    expect(summary.textContent).toContain('can delegate to 60 agents');
    // None of the sixty names is printed until the disclosure opens.
    expect(summary.textContent).not.toContain('lari-sample-target-agent-1');
    expect(summary.textContent!.length).toBeLessThan(260);

    // The name is read-only and says why: lock and "from server", not only a grey box.
    const name = within(dialog).getByLabelText('Name') as HTMLInputElement;
    expect(name.disabled).toBe(true);
    expect(within(dialog).getByText('from server')).toBeInTheDocument();
    expect(dialog.querySelector('.agent-editor__field--host .anticon-lock')).not.toBeNull();

    // The delegation field counts its selection and lists it as chips under the control.
    expect(within(dialog).getByText('60 of 61 selected.')).toBeInTheDocument();
    expect(dialog.querySelector('.agent-choice__selected .agent-name-list')).not.toBeNull();
  });

  it('keeps the footer outside the scrolling body, with the sections as groups and a section navigation', async () => {
    renderTab([root, writer, ...targets]);
    await openWriter();
    const dialog = await screen.findByRole('dialog');

    const body = dialog.querySelector('.ant-modal-body') as HTMLElement;
    const footer = dialog.querySelector('.ant-modal-footer') as HTMLElement;
    expect(body).toHaveClass('agent-editor__body');
    expect(body).not.toContainElement(footer);
    expect(within(footer).getByRole('button', { name: /Save agent/ })).toBeInTheDocument();
    expect(within(footer).getByRole('button', { name: 'Cancel' })).toBeInTheDocument();
    expect(within(footer).getByRole('button', { name: 'Delete agent' })).toBeInTheDocument();

    const nav = within(dialog).getByRole('navigation', { name: 'Editor sections' });
    const labels = within(nav).getAllByRole('button').map((button) => button.textContent);
    expect(labels).toEqual([
      'Identity and model', 'Instructions', 'Model settings', 'Tools and skills', 'Knowledge and memory', 'Delegation', 'Governance and security',
    ]);
    for (const id of ['identity', 'instructions', 'model', 'tools', 'knowledge', 'delegation', 'governance']) {
      expect(dialog.querySelector(`#agent-editor-${id}`)).not.toBeNull();
    }
    expect(dialog.querySelector('#agent-editor-model .agent-editor__group-title')?.textContent).toBe('Model settings');
    expect(within(dialog).getByLabelText('System prompt')).toBeInTheDocument();
  });

  it('shows the unsaved-changes mark and asks before discarding, but closes a pristine form at once', async () => {
    renderTab([root, writer, ...targets]);
    await openWriter();
    let dialog = await screen.findByRole('dialog');
    expect(dialog.querySelector('.agent-editor__dirty')).toBeNull();

    // A pristine form closes without asking.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Edit agent' })).toBeNull());
    expect(document.querySelector('.ant-modal-confirm')).toBeNull();

    await openWriter();
    dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('Description'), { target: { value: 'Writes many things' } });
    expect(await within(dialog).findByText('Unsaved changes')).toBeInTheDocument();

    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    const confirmDialog = await waitFor(() => {
      const found = document.querySelector('.ant-modal-confirm') as HTMLElement | null;
      if (!found) throw new Error('confirm not open yet');
      return found;
    });
    expect(within(confirmDialog).getAllByText('Discard changes?').length).toBeGreaterThan(0);
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Keep editing' }));
    // Still open, still dirty.
    expect(document.querySelectorAll('.agent-editor__dirty').length).toBeGreaterThan(0);
    expect(within(dialog).getByLabelText('Description')).toHaveValue('Writes many things');
  });

  it('marks an empty required field once it was visited', async () => {
    renderTab([]);
    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));
    const dialog = await screen.findByRole('dialog');
    const name = within(dialog).getByLabelText('Name');
    expect(within(dialog).queryByText('Enter a name.')).toBeNull();
    fireEvent.blur(name);
    expect(await within(dialog).findByText('Enter a name.')).toBeInTheDocument();
    expect(name).toHaveAttribute('aria-invalid', 'true');
  });
});
