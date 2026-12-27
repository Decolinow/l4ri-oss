import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, it, afterEach, expect, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import { AgentHierarchyTree } from '../../../../dist/features/admin-agents/AgentHierarchyTree.js';
import { describeAgentModel } from '../../../../dist/features/admin-agents/agentLabels.js';
import { permissionLabel } from '../../../../dist/features/admin/accessControl.js';
import { resetConfirmTitle } from '../../../../dist/features/admin-agents/agentOverrides.js';
import { readAppStyles } from '../../../appStyles.mjs';

// AgentsTab is a large form: mounting it exceeds the default per-test and per-wait budgets.
vi.setConfig({ testTimeout: 90000 });
configure({ asyncUtilTimeout: 10000 });

const read = (file: string) => fs.readFileSync(path.resolve(process.cwd(), file), 'utf8');

function jsonResponse(body: unknown, ok = true, status = 200) {
  return { ok, status, json: async () => body } as Response;
}

const base = {
  versionId: 'v1',
  systemPrompt: 'You help.',
  isEnabled: true,
  isShared: false,
  toolNames: [] as string[],
  knowledgeBases: [],
  tags: [],
  delegationTargetIds: [] as string[],
  requiredRoles: [],
  requiredProfiles: [],
  risk: 'ReadOnly',
  requiresApproval: false,
};

const defaultAgent = {
  ...base,
  id: 'agent-default',
  name: 'DefaultAgent',
  description: 'The orchestrator that routes every request.',
  chatClientName: '',
  modelId: '',
  isShared: true,
  origin: 'host',
  kind: 'BuiltInDefaultOrchestrator',
  hierarchyRole: 'RootOrchestrator',
  isCustomized: true,
  customizedFields: ['systemPrompt'],
  hostDefault: { systemPrompt: 'The server prompt.' },
  childAgentIds: ['agent-writer'],
  parentAgentIds: [] as string[],
  delegationTargetIds: ['agent-writer'],
};

const writer = {
  ...base,
  id: 'agent-writer',
  name: 'Writer',
  description: 'Writes things',
  chatClientName: 'openrouter',
  modelId: 'openai/gpt-4o-mini',
  hierarchyRole: 'FirstLevel',
  childAgentIds: [] as string[],
  parentAgentIds: ['agent-default'],
};

const tools = [
  {
    name: 'search_documents',
    displayName: 'Search documents',
    description: 'Search',
    ownerModule: 'rag',
    risk: 'ReadOnly',
    requiresApproval: false,
    requiredRoles: [],
    requiredPermissions: ['lari.tools.execute', 'lari.rag.search'],
  },
];

describe('agent labels', () => {
  it('joins only the parts that exist, so no agent shows a stray dot or "no model"', () => {
    expect(describeAgentModel({ chatClientName: '', modelId: '' } as never)).toBe('Automatic (set per organization)');
    expect(describeAgentModel({ chatClientName: 'openrouter', modelId: '' } as never)).toBe('openrouter');
    expect(describeAgentModel({ chatClientName: '', modelId: 'gpt-4o' } as never)).toBe('gpt-4o');
    expect(describeAgentModel({ chatClientName: 'openrouter', modelId: 'gpt-4o' } as never)).toBe('openrouter · gpt-4o');
    expect(
      describeAgentModel({ executionKind: 'codex', providerConnectionId: null, modelId: '' } as never)
    ).toBe('Codex · no connection · no model');
  });

  it('turns a permission id into words and keeps the id for the tooltip', () => {
    expect(permissionLabel('lari.tools.execute')).toBe('Use tools');
    expect(permissionLabel('lari.rag.search')).toBe('RAG search');
    expect(permissionLabel('custom')).toBe('Custom');
  });

  it('names what a reset erases in the confirmation title', () => {
    expect(resetConfirmTitle({ name: 'DefaultAgent' } as never)).toBe('Erase your changes to DefaultAgent?');
  });
});

describe('AgentsTab design consistency', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    document.body.innerHTML = '';
    vi.restoreAllMocks();
  });

  function mockFetch(providers: unknown[] = [{ name: 'openrouter', models: [{ id: 'openai/gpt-4o-mini', name: 'GPT-4o mini', supportedParameters: [] }] }]) {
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
      if (method === 'GET' && url.endsWith('/api/admin/agent-providers')) return jsonResponse(providers);
      if (method === 'GET' && url.endsWith('/api/admin/access-profiles')) {
        return jsonResponse({
          items: [
            { id: 'viewer', name: 'Viewer', builtIn: true, permissions: [], version: 0 },
            { id: 'apf_support', name: 'Support', builtIn: false, permissions: [], version: 1 },
          ],
          limits: { maxProfiles: 100, maxPerUser: 10 },
        });
      }
      if (method === 'GET' && url.includes('/api/admin/')) return jsonResponse([]);
      throw new Error(`Unexpected fetch call: ${method} ${url}`);
    });
  }

  function renderTab(agents: unknown[]) {
    return render(
      <AuthProvider>
        <AgentsTab
          agents={agents as never}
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

  it('lists the DefaultAgent without a stray dot, with one neutral hierarchy tag and colour only for the status', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([defaultAgent, writer]);

    const row = (await screen.findByText('Assistant', { selector: 'strong' })).closest('li') as HTMLElement;
    expect(within(row).getByText('Automatic (set per organization)')).toBeInTheDocument();
    expect(row.textContent).not.toMatch(/no model/);
    expect(row.textContent).not.toMatch(/·\s*$/);

    const hierarchy = within(row).getByText('Root orchestrator');
    expect(hierarchy.className).not.toMatch(/ant-tag-(purple|blue|gold|green|orange|processing|success|warning)/);
    expect(hierarchy).toHaveClass('ant-tag');
    expect(within(row).getByText('Enabled').closest('.lari-status-tag')).not.toBeNull();
    // No tag but the status carries a colour.
    const coloured = Array.from(row.querySelectorAll('.ant-tag')).filter((tag) => /ant-tag-(purple|blue|gold|green|orange|success|warning|processing|error)/.test(tag.className));
    expect(coloured.map((tag) => tag.textContent)).toEqual(expect.arrayContaining(['Enabled']));
    expect(coloured.every((tag) => ['Enabled', 'Customized'].includes(tag.textContent ?? ''))).toBe(true);
  });

  it('gives a host agent one inline Edit and puts Reset and the disabled Delete in the menu', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([defaultAgent, writer]);

    const row = (await screen.findByText('Assistant', { selector: 'strong' })).closest('li') as HTMLElement;
    expect(within(row).getByRole('button', { name: 'Edit DefaultAgent' })).toBeInTheDocument();
    expect(within(row).queryByRole('button', { name: /^Delete/ })).toBeNull();
    expect(within(row).getByRole('button', { name: 'More actions for DefaultAgent' })).toBeInTheDocument();

    const writerRow = screen.getByText('Writer', { selector: 'strong' }).closest('li') as HTMLElement;
    expect(within(writerRow).queryByRole('button', { name: /^Delete/ })).toBeNull();
    expect(within(writerRow).getByRole('button', { name: 'More actions for Writer' })).toBeInTheDocument();
  });

  it('opens the editor with one sectioned layout: one note, the active switch in the body, Delete in the footer danger slot', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([defaultAgent, writer]);

    fireEvent.click(await screen.findByRole('button', { name: 'Edit Writer' }));
    const dialog = await screen.findByRole('dialog');

    // Every group is a shared section: no accordion panels and no bare fieldsets.
    expect(dialog.querySelector('.ant-collapse')).toBeNull();
    expect(dialog.querySelector('fieldset')).toBeNull();
    const titles = Array.from(dialog.querySelectorAll('.lari-form-section__title')).map((node) => node.textContent);
    expect(titles).toEqual(expect.arrayContaining([
      'Identity and model', 'Model parameters', 'Governance and security', 'Delegation', 'Tools', 'Skills',
      'Knowledge collections', 'Response schema', 'Hooks', 'Knowledge search and memory rules',
    ]));

    // One summary at the top, not a stack of banners.
    expect(dialog.querySelectorAll('.agent-editor__summary')).toHaveLength(1);

    // "Agent active" is a setting in the body (a switch next to its label), no longer a footer checkbox.
    const active = within(dialog).getByRole('switch', { name: 'Agent active' });
    expect(dialog.querySelector('.ant-modal-body')).toContainElement(active);
    expect(dialog.querySelector('.ant-modal-footer')).not.toContainElement(active);
    expect(dialog.querySelector('.lari-form-footer__start')).toContainElement(within(dialog).getByRole('button', { name: 'Delete agent' }));
    expect(within(dialog).queryByRole('checkbox')).toBeNull();

    // The approval setting is a switch too: one boolean kind for on/off settings.
    expect(within(dialog).getByRole('switch', { name: 'A person must approve its actions' })).toBeInTheDocument();

    // Description grows with its text.
    const description = within(dialog).getByLabelText('Description') as HTMLTextAreaElement;
    expect(description.tagName).toBe('TEXTAREA');
  });

  it('shows the tool permissions as tags with the id in a tooltip, not as monospace text', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([writer]);

    fireEvent.click(await screen.findByRole('button', { name: 'Edit Writer' }));
    const dialog = await screen.findByRole('dialog');
    const group = within(dialog).getByRole('group', { name: 'Rag' });

    expect(within(group).getByText('Use tools').closest('.ant-tag')).not.toBeNull();
    expect(within(group).getByText('RAG search')).toBeInTheDocument();
    expect(group.querySelector('code')).toBeNull();
    expect(group.textContent).not.toContain('lari.tools.execute');
  });

  it('makes the model field wait for a provider and says why', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([]);

    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));
    const dialog = await screen.findByRole('dialog');
    const model = within(dialog).getByLabelText('Model') as HTMLInputElement;

    expect(model).toBeDisabled();
    expect(model.placeholder).toBe('Model id');
    expect(within(dialog).queryByPlaceholderText('Select a provider first')).toBeNull();
    expect(within(dialog).getByText(/Choose a provider first: a model belongs to its provider/)).toBeInTheDocument();
  });

  it('offers access profiles by name, built-ins marked, and no longer asks for roles', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([]);

    fireEvent.click(await screen.findByRole('button', { name: /New agent/i }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: '3. Advanced' }));
    const control = await within(dialog).findByRole('combobox', { name: 'Access profiles' });

    await waitFor(() => expect(control.closest('.ant-select')).not.toHaveClass('ant-select-disabled'));
    fireEvent.mouseDown(control);
    expect(await screen.findByRole('option', { name: 'Viewer (built-in)' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'Support' })).toBeInTheDocument();
    expect(within(dialog).queryByRole('combobox', { name: 'Roles required to execute' })).toBeNull();
  });

  it('merges the hierarchy and host notes into one callout and asks for a danger confirmation naming what is lost', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([defaultAgent, writer]);

    fireEvent.click(await screen.findByRole('button', { name: 'Edit DefaultAgent' }));
    const dialog = await screen.findByRole('dialog');
    const notes = dialog.querySelectorAll('.agent-editor__summary');
    expect(notes).toHaveLength(1);
    expect(notes[0].textContent).toContain('Defined by the server, customized for this organization');
    // The count is in the line; the names open on demand.
    expect(notes[0].textContent).toContain('can delegate to 1 agent');

    // Reset sits in the footer's destructive slot, next to where Delete would be.
    const reset = within(dialog).getByRole('button', { name: /Reset to default/ });
    expect(dialog.querySelector('.lari-form-footer__start')).toContainElement(reset);
    fireEvent.click(reset);

    const confirmDialog = await waitFor(() => {
      const found = document.querySelector('.ant-modal-confirm') as HTMLElement | null;
      if (!found) throw new Error('confirm not open yet');
      return found;
    });
    expect(within(confirmDialog).getAllByText('Erase your changes to DefaultAgent?').length).toBeGreaterThan(0);
    expect(within(confirmDialog).getByRole('button', { name: 'Reset to default' }).className).toMatch(/ant-btn-dangerous/);
  });

  it('puts "Automatic" in the model field of an automatic host agent instead of asking for a provider first', async () => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    renderTab([defaultAgent]);

    fireEvent.click(await screen.findByRole('button', { name: 'Edit DefaultAgent' }));
    const dialog = await screen.findByRole('dialog');
    expect((within(dialog).getByLabelText('Model') as HTMLInputElement).placeholder).toBe('Automatic');
  });
});

describe('agent topology', () => {
  it('uses the registry icons: the topology glyph in the title only, no role glyphs, a role-tinted tag per role', () => {
    const agents = [
      { ...defaultAgent, childAgentIds: ['agent-writer'] },
      writer,
    ] as never[];
    const { container } = render(<AgentHierarchyTree agents={agents} onSelect={() => undefined} />);

    expect(container.querySelectorAll('.anticon-apartment')).toHaveLength(1);
    expect(container.querySelector('.ant-card-head .anticon-apartment')).not.toBeNull();
    expect(container.querySelector('.anticon-crown, .anticon-branches, .anticon-deployment-unit')).toBeNull();
    expect(container.querySelectorAll('.anticon-robot').length).toBeGreaterThan(0);
    // The glyphs are decorative: the text beside them names the node.
    expect(container.querySelectorAll('.agent-glyph[aria-hidden="true"]').length).toBeGreaterThan(1);
    // Role tags are tinted by our own role classes (antd tokens), never by an antd preset colour.
    for (const tag of Array.from(container.querySelectorAll('.ant-tag'))) {
      expect(tag.className).not.toMatch(/ant-tag-(purple|blue|gold|green|orange|success|warning|processing)/);
      expect(tag.className).toMatch(/agent-hierarchy-role--/);
    }
    expect(container.querySelector('.agent-topology__intro')).not.toBeNull();
  });

  it('bounds the topology text and the editor notes by the shared line length', () => {
    const all = readAppStyles('src');
    const start = all.indexOf('/* ---- round 2: agents ----');
    const end = all.indexOf('/* ---- round 2:', start + 10);
    const css = all.slice(start, end > start ? end : undefined);
    expect(start).toBeGreaterThan(-1);
    expect(css).toMatch(/\.agent-topology__intro\s*\{[^}]*max-width:\s*var\(--lari-measure\)/);
    const editorCss = read('src/features/admin-agents/agentEditor.css');
    expect(editorCss).toMatch(/\.agent-editor__summary-help\s*\{[^}]*max-width:\s*var\(--lari-measure\)/);
    expect(css).not.toMatch(/font-size:\s*(?:[0-9]|1[01])(?:\.\d+)?px/);
    expect(css).not.toMatch(/#[0-9a-fA-F]{3,8}\b/);
  });
});
