import React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { describe, expect, test, vi } from 'vitest';
import {
  AgentHierarchyTree,
  getAgentHierarchyLabel,
  getAgentHierarchyRole,
} from '../../../../dist/features/admin-agents/AgentHierarchyTree.js';
import { declarations } from '../../design-system/theme/cssRules';

const agent = (id: string, name: string, extra: Record<string, unknown> = {}) => ({
  id, name, description: '', isEnabled: true, childAgentIds: [], delegationTargetIds: [], parentAgentIds: [], ...extra,
});

const render3 = (agents: unknown[], onSelect: (a: { id: string }) => void = () => undefined) =>
  render(<AgentHierarchyTree agents={agents as never[]} onSelect={onSelect as never} />);

describe('tree semantics', () => {
  const agents = [
    agent('root', 'DefaultAgent', { hierarchyRole: 'RootOrchestrator', childAgentIds: ['a'] }),
    agent('a', 'Alpha', { hierarchyRole: 'FirstLevel', childAgentIds: ['b'], parentAgentIds: ['root'] }),
    agent('b', 'Beta', { hierarchyRole: 'DelegationOnly', parentAgentIds: ['a'] }),
  ];

  test('is a labelled tree whose items carry level, expansion and selection, with no nested button per node', () => {
    render3(agents);
    expect(screen.getByRole('tree', { name: 'Agent delegation hierarchy' })).toBeInTheDocument();
    const items = screen.getAllByRole('treeitem');
    expect(items.map((item) => item.getAttribute('aria-level'))).toEqual(['1', '2', '3']);
    expect(items[0]).toHaveAttribute('aria-expanded', 'true');
    expect(items[2]).not.toHaveAttribute('aria-expanded');
    for (const item of items) expect(item).toHaveAttribute('aria-selected');
    expect(within(screen.getByRole('tree')).queryAllByRole('button')).toHaveLength(0);
  });

  test('Enter and Space open the agent under the keyboard cursor instead of only toggling the node', () => {
    const onSelect = vi.fn();
    render3(agents, onSelect);
    const tree = screen.getByRole('tree');
    fireEvent.focus(tree);
    fireEvent.keyDown(tree, { key: 'ArrowDown' });
    fireEvent.keyDown(tree, { key: 'Enter' });
    expect(onSelect).toHaveBeenLastCalledWith(expect.objectContaining({ id: 'a' }));
    fireEvent.keyDown(tree, { key: 'ArrowDown' });
    fireEvent.keyDown(tree, { key: ' ' });
    expect(onSelect).toHaveBeenLastCalledWith(expect.objectContaining({ id: 'b' }));
    expect(onSelect).toHaveBeenCalledTimes(2);
    // The node with children was not collapsed by Enter.
    expect(screen.getAllByRole('treeitem')[1]).toHaveAttribute('aria-expanded', 'true');
  });

  test('a click opens the agent', () => {
    const onSelect = vi.fn();
    render3(agents, onSelect);
    fireEvent.click(screen.getByText('Beta'));
    expect(onSelect).toHaveBeenCalledWith(expect.objectContaining({ id: 'b' }));
  });

  test('the focused node gets a visible ring from the shared focus colour', () => {
    const ring = declarations('.agent-hierarchy-tree .ant-tree-list:focus-visible .ant-tree-treenode-active .ant-tree-node-content-wrapper');
    expect(ring.outline).toContain('var(--ant-color-primary');
  });
});

describe('cycles and shared children', () => {
  test('a back-edge becomes a muted leaf that names the agent it delegates back to', () => {
    render3([
      agent('a', 'Alpha', { childAgentIds: ['b'] }),
      agent('b', 'Beta', { childAgentIds: ['a'], parentAgentIds: ['a'] }),
    ]);
    expect(screen.getByText('Delegates back to Alpha')).toBeInTheDocument();
    // Beta is still listed once as an agent, under Alpha.
    expect(screen.getAllByText('Beta')).toHaveLength(1);
  });

  test('agents that are only reachable through a cycle are still listed', () => {
    render3([
      agent('r', 'Root', { hierarchyRole: 'RootOrchestrator' }),
      agent('a', 'Alpha', { childAgentIds: ['b'], parentAgentIds: ['b'] }),
      agent('b', 'Beta', { childAgentIds: ['a'], parentAgentIds: ['a'] }),
    ]);
    expect(screen.getAllByText('Alpha').length).toBeGreaterThan(0);
    expect(screen.getAllByText('Beta').length).toBeGreaterThan(0);
  });

  test('a second parent gets an "also under" leaf instead of a second copy of the subtree', () => {
    render3([
      agent('root', 'DefaultAgent', { hierarchyRole: 'RootOrchestrator', childAgentIds: ['a', 'b'] }),
      agent('a', 'Alpha', { childAgentIds: ['shared'], parentAgentIds: ['root'] }),
      agent('b', 'Beta', { childAgentIds: ['shared'], parentAgentIds: ['root'] }),
      agent('shared', 'Shared', { childAgentIds: ['leaf'], parentAgentIds: ['a', 'b'] }),
      agent('leaf', 'Leaf', { parentAgentIds: ['shared'] }),
    ]);
    expect(screen.getByText('Shared · also under Alpha')).toBeInTheDocument();
    expect(screen.getAllByText('Leaf')).toHaveLength(1);
    expect(screen.getAllByText('Shared')).toHaveLength(1);
  });

  test('a marker opens the agent it names', () => {
    const onSelect = vi.fn();
    render3([
      agent('a', 'Alpha', { childAgentIds: ['b'] }),
      agent('b', 'Beta', { childAgentIds: ['a'], parentAgentIds: ['a'] }),
    ], onSelect);
    fireEvent.click(screen.getByText('Delegates back to Alpha'));
    expect(onSelect).toHaveBeenCalledWith(expect.objectContaining({ id: 'a' }));
  });
});

describe('node meta line, markers and role labels', () => {
  test('shows how the agent finds its targets under the name', () => {
    render3([
      agent('root', 'DefaultAgent', { hierarchyRole: 'RootOrchestrator', childAgentIds: ['a', 'b'], delegationMode: 'Explicit' }),
      agent('a', 'Alpha', { parentAgentIds: ['root'], childAgentIds: ['c'], delegationMode: 'AllVisibleAgents' }),
      agent('b', 'Beta', { parentAgentIds: ['root'], delegationMode: 'Explicit' }),
      agent('c', 'Gamma', { parentAgentIds: ['a'] }),
    ]);
    expect(screen.getByText('Explicit · 2 targets')).toBeInTheDocument();
    expect(screen.getByText('All visible agents')).toBeInTheDocument();
    // An explicit agent with no targets has nothing to say.
    expect(screen.queryByText(/Explicit · 0/)).toBeNull();
  });

  test('marks a disabled agent and a CLI agent like the Agents list does', () => {
    render3([
      agent('root', 'DefaultAgent', { hierarchyRole: 'RootOrchestrator', childAgentIds: ['a', 'b'] }),
      agent('a', 'Alpha', { parentAgentIds: ['root'], isEnabled: false }),
      agent('b', 'Beta', { parentAgentIds: ['root'], executionKind: 'claude-code' }),
    ]);
    const alpha = screen.getByTitle('Open Alpha');
    expect(alpha).toHaveClass('agent-hierarchy-node--disabled');
    expect(within(alpha).getByText('Disabled')).toBeInTheDocument();
    expect(within(alpha).queryByText('CLI')).toBeNull();
    const beta = screen.getByTitle('Open Beta');
    expect(within(beta).getByText('CLI')).toHaveAttribute('title', 'Claude Code');
    expect(beta).not.toHaveClass('agent-hierarchy-node--disabled');
    expect(within(screen.getByTitle('Open DefaultAgent')).queryByText('CLI')).toBeNull();
  });

  test('an agent with targets and no parent is labelled by what it does, not as first-level', () => {
    const orphan = agent('o', 'Orphan', { childAgentIds: ['x', 'y'] });
    expect(getAgentHierarchyRole(orphan as never)).toBe('Delegator');
    expect(getAgentHierarchyLabel(orphan as never)).toBe('Delegates to 2');
    expect(getAgentHierarchyLabel(agent('p', 'Plain') as never)).toBe('First-level agent');
    expect(getAgentHierarchyLabel(agent('q', 'Flagged', { isFirstLevel: true, childAgentIds: ['x'] }) as never)).toBe('First-level agent');
    expect(getAgentHierarchyLabel(agent('r', 'Mid', { parentAgentIds: ['p'], childAgentIds: ['x'] }) as never)).toBe('Delegator + specialist');
  });

  test('the legend uses the node vocabulary and lists only the roles that are present', () => {
    render3([
      agent('root', 'DefaultAgent', { hierarchyRole: 'RootOrchestrator', childAgentIds: ['a'] }),
      agent('a', 'Alpha', { hierarchyRole: 'DelegationOnly', parentAgentIds: ['root'] }),
    ]);
    const legend = screen.getByRole('group', { name: 'Agent roles' });
    expect(within(legend).getByText('Root orchestrator')).toHaveClass('agent-hierarchy-role--RootOrchestrator');
    expect(within(legend).getByText('Delegation-only')).toHaveClass('agent-hierarchy-role--DelegationOnly');
    expect(within(legend).queryByText('First-level agent')).toBeNull();
    // The node tag says the same words and wears the same tint.
    expect(within(screen.getByTitle('Open Alpha')).getByText('Delegation-only')).toHaveClass('agent-hierarchy-role--DelegationOnly');
  });

  test('role tints are antd tokens, not colours', () => {
    for (const role of ['RootOrchestrator', 'FirstLevel', 'Intermediate', 'DelegationOnly']) {
      const rule = declarations(`.agent-hierarchy-role--${role}`);
      expect(rule.color).toMatch(/^var\(--ant-/);
      expect(rule.background).toMatch(/^var\(--ant-/);
    }
  });
});

describe('search, expand and collapse, size', () => {
  const agents = [
    agent('root', 'DefaultAgent', { hierarchyRole: 'RootOrchestrator', childAgentIds: ['a'] }),
    agent('a', 'Alpha', { parentAgentIds: ['root'], childAgentIds: ['b'] }),
    agent('b', 'Beta', { parentAgentIds: ['a'], description: 'Writes invoices' }),
    agent('c', 'Gamma'),
  ];

  test('search keeps the matches with their ancestors', () => {
    render3(agents);
    fireEvent.change(screen.getByRole('textbox', { name: 'Search agents' }), { target: { value: 'invoice' } });
    expect(screen.getByText('Beta')).toBeInTheDocument();
    expect(screen.getByText('Alpha')).toBeInTheDocument();
    expect(screen.getByText('DefaultAgent')).toBeInTheDocument();
    expect(screen.queryByText('Gamma')).toBeNull();
    fireEvent.change(screen.getByRole('textbox', { name: 'Search agents' }), { target: { value: 'zzz' } });
    expect(screen.getByText('No agent matches')).toBeInTheDocument();
    expect(screen.queryByRole('tree')).toBeNull();
  });

  test('collapse all closes every node with children and expand all opens them again', () => {
    render3(agents);
    fireEvent.click(screen.getByRole('button', { name: 'Collapse all' }));
    expect(screen.getAllByRole('treeitem').map((item) => item.textContent).join(' ')).not.toContain('Beta');
    fireEvent.click(screen.getByRole('button', { name: 'Expand all' }));
    expect(screen.getAllByRole('treeitem').map((item) => item.textContent).join(' ')).toContain('Beta');
  });

  test('the search and the legend appear only when there is a hierarchy to explore', () => {
    render3([agent('a', 'Alpha'), agent('b', 'Beta')]);
    expect(screen.queryByRole('textbox', { name: 'Search agents' })).toBeNull();
    expect(screen.queryByRole('group', { name: 'Agent roles' })).toBeNull();
    expect(screen.getByRole('tree')).toBeInTheDocument();
    expect(screen.getByText('Delegation hierarchy')).toBeInTheDocument();
  });

  test('a large hierarchy scrolls inside a fixed height', () => {
    const many = [
      agent('root', 'DefaultAgent', { hierarchyRole: 'RootOrchestrator', childAgentIds: Array.from({ length: 40 }, (_, i) => `n${i}`) }),
      ...Array.from({ length: 40 }, (_, i) => agent(`n${i}`, `Node ${String(i).padStart(2, '0')}`, { parentAgentIds: ['root'] })),
    ];
    const { container } = render3(many);
    expect(container.querySelector('.ant-tree-list-holder')).toHaveStyle({ maxHeight: '560px' });
    // A small tree is not boxed.
    const small = render3([agent('r', 'R', { childAgentIds: ['s'] }), agent('s', 'S', { parentAgentIds: ['r'] })]);
    expect(small.container.querySelector('.ant-tree-list-holder')?.getAttribute('style') ?? '').not.toContain('max-height');
  });
});

describe('narrow screens', () => {
  test('below 640px the role tag moves under the name, the name wraps and the description is hidden', () => {
    const css = declarations('.agent-hierarchy-node__description', '(max-width: 639px)');
    expect(css.display).toBe('none');
    const name = declarations('.agent-hierarchy-node__name', '(max-width: 639px)');
    expect(name['white-space']).toBe('normal');
    expect(declarations('.agent-hierarchy-node__tags', '(max-width: 639px)')['justify-content']).toBe('flex-start');
    expect(name['-webkit-line-clamp']).toBe('2');
  });
});
