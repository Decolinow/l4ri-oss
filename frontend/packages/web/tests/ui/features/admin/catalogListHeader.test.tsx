import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { AgentsTab } from '../../../../dist/features/admin-agents/AgentsTab.js';
import SkillsAdminPanel from '../../../../dist/features/admin-skills/SkillsAdminPanel.js';
import PromptsAdminPanel from '../../../../dist/features/admin-prompts/PromptsAdminPanel.js';

function jsonResponse(body: unknown, ok = true) {
  return { ok, json: async () => body } as Response;
}

const longText = 'Looks up an order, its payment and its delivery, then explains the state of each one to the customer in plain words.';

const skills = [
  { key: 'shop.zeta', displayName: 'Zeta returns', description: longText, instructions: 'x', allowedTools: [], ownerModule: 'skills', tags: [], isEnabled: true, isShared: false, version: 1 },
  { key: 'shop.alpha', displayName: 'Alpha orders', description: 'Orders', instructions: 'x', allowedTools: [], ownerModule: 'skills', tags: [], isEnabled: false, isShared: false, version: 2 },
];
const prompts = [
  { key: 'support.zeta', displayName: 'Zeta tone', description: longText, content: 'x', tags: [], isEnabled: true, isShared: false, version: 1 },
  { key: 'support.alpha', displayName: 'Alpha tone', description: 'Tone', content: 'x', tags: [], isEnabled: false, isShared: false, version: 1 },
];
const agents = [
  { id: 'agent-zeta-id', name: 'Zeta', description: longText, chatClientName: 'acme', modelId: 'acme-1', isEnabled: true },
  { id: 'agent-alpha-id', name: 'Alpha', description: 'First', chatClientName: 'acme', modelId: 'acme-1', isEnabled: false },
];

describe('the header and rows shared by the Agents, Skills and Prompts lists', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    vi.restoreAllMocks();
  });

  function mockFetch() {
    return vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.includes('/api/auth/status')) return jsonResponse({ requiresBootstrap: false });
      if (url.endsWith('/api/admin/skills')) return jsonResponse(skills);
      if (url.endsWith('/api/admin/prompts')) return jsonResponse(prompts);
      return jsonResponse([]);
    });
  }

  const cases = [
    {
      noun: 'skills',
      element: <SkillsAdminPanel onNotice={() => undefined} onError={() => undefined} />,
      first: 'Alpha orders',
      second: 'Zeta returns',
      idLabel: 'Key',
      id: 'shop.alpha',
    },
    {
      noun: 'prompts',
      element: <PromptsAdminPanel onNotice={() => undefined} onError={() => undefined} />,
      first: 'Alpha tone',
      second: 'Zeta tone',
      idLabel: 'Key',
      id: 'support.alpha',
    },
    {
      noun: 'agents',
      element: (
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
      ),
      first: 'Alpha',
      second: 'Zeta',
      idLabel: 'Agent id',
      id: 'agent-alpha-id',
    },
  ];

  it.each(cases)('$noun: search, a status filter, sorted by name, clamped text and the id behind details', async (list) => {
    global.fetch = mockFetch() as unknown as typeof fetch;
    render(<AuthProvider>{list.element}</AuthProvider>);

    await screen.findByText(list.second);
    // A list this short has no search box (it appears from ten rows on).
    expect(screen.queryByRole('searchbox', { name: `Search ${list.noun}…` })).toBeNull();
    // Agents choose the situation from a list; the other catalog lists keep the status chips.
    const agentsList = list.noun === 'agents';
    const status = agentsList ? null : screen.getByRole('group', { name: 'Status' });
    if (status) expect(within(status).getAllByRole('button').map((button) => button.textContent?.trim())).toEqual(['All 2', 'Enabled 1', 'Disabled 1']);
    const show = async (which: 'All' | 'Disabled') => {
      if (status) {
        fireEvent.click(within(status).getByRole('button', { name: new RegExp(which) }));
        return;
      }
      fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Which agents' }));
      fireEvent.click(await screen.findByText(which === 'All' ? 'All agents' : which, { selector: '.ant-select-item-option-content' }));
    };

    const rows = () => Array.from(document.querySelectorAll('.lari-dt-row'));
    // The list opens on the enabled entries; "All" shows the disabled one too.
    expect(rows()).toHaveLength(1);
    await show('All');
    expect(rows().map((row) => row.querySelector('.lari-dt-row__title')?.textContent)).toEqual([
      expect.stringContaining(list.first),
      expect.stringContaining(list.second),
    ]);

    // Long free text is cut after one or two lines, with the whole of it in a tooltip.
    const long = screen.getByText(longText);
    expect(long).toHaveClass('lari-clamped');
    expect(long.className).toMatch(/lari-clamped--lines-[1-3]/);

    // The identifier is not on the scan line.
    expect(screen.queryByText(list.id)).toBeNull();
    fireEvent.click(within(rows()[0] as HTMLElement).getByRole('button', { name: /Show details/ }));
    if (list.noun === 'agents') {
      // The agent id is never printed: a chip names it and copies it.
      expect(within(rows()[0] as HTMLElement).getByRole('button', { name: `Copy ${list.idLabel}` })).toBeInTheDocument();
    } else {
      expect(within(rows()[0] as HTMLElement).getByText(list.idLabel)).toBeInTheDocument();
      expect(within(rows()[0] as HTMLElement).getByText(list.id)).toBeInTheDocument();
    }

    await show('Disabled');
    expect(rows()).toHaveLength(1);
    expect(rows()[0].textContent).toContain(list.first);
  });
});
